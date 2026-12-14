using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.Campaigns.Mutation;
using CMakeWorkflow.Campaigns.WeakMemory;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.History.Models;

namespace CMakeWorkflow.History.Storage;

/// <summary>Reads completed result formats into detached history import evidence without database mutation.</summary>
/// <remarks>
/// Workflow reports, campaign completion markers, fuzz reports and standalone captures have different
/// completion rules. Reading historical results is not durable Host recovery authorization. Paths stored
/// in reports are resolved as artifact metadata, not inherently workspace-authorized file handles; callers
/// apply their own path policy. Parse errors propagate so the store can reject a batch before writing it.
/// </remarks>
internal static partial class HistoryReports
{
    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement value) ? StringValue(value) : null;

    private static string? StringValue(JsonElement value) =>
        value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? null
            : value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : value.ToString();

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
                                                      && value.TryGetDouble(out double number) &&
                                                      double.IsFinite(number)
            ? number
            : null;

    private static JsonElement? Obj(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? Json(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value.GetRawText()
            : null;


    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));


    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    private static string? Time(JsonElement e, string name)
    {
        string? value = Str(e, name);
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out DateTimeOffset time)
            ? time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
            : null;
    }

    private static string Id(string directory) => Hash(Encoding.UTF8.GetBytes(directory));
    private static string Canonical(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private static string? RelativeArtifact(string directory, string? name)
    {
        return string.IsNullOrWhiteSpace(name)
            ? null
            : Path.GetFullPath(Path.IsPathFullyQualified(name) ? name : Path.Combine(directory, name));
    }

    private static void AddArtifact(ParsedRun run, string? node, string type, string? path,
        string? hash = null, string? metadata = null)
    {
        string? full = RelativeArtifact(run.Run.Directory, path);
        if (full is not null)
        {
            run.Artifacts.Add(new(run.Run.Id, node, type, full, hash, metadata));
        }
    }

    private static async Task<JsonDocument> ReadAsync(string path, CancellationToken ct) =>
        JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));

    private static void Version(JsonElement root, string path, int expected, bool required = true)
    {
        if (!root.TryGetProperty("schemaVersion", out JsonElement v))
        {
            if (required)
            {
                throw new InvalidDataException($"{path}: missing schemaVersion; expected {expected}.");
            }

            return;
        }

        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int n) || n != expected)
        {
            throw new InvalidDataException($"{path}: unsupported schemaVersion {v}; expected {expected}.");
        }
    }

    /// <summary>Selects one results format and enriches its completed evidence from files in the directory.</summary>
    /// <remarks>
    /// Native workflow and campaign namespaces take precedence over legacy JSON reports and markers.
    /// An incomplete selected format returns null where its parser permits; it does not fall through to another
    /// format. Unsupported/corrupt evidence can throw. No filesystem lease or stable multi-file snapshot is acquired.
    /// </remarks>
    /// <param name="directory">Directory normalized by full path and trailing-separator trimming; not symlink canonicalization.</param>
    /// <param name="ct">Cancellation for reading and parsing the result.</param>
    /// <param name="pathGuard">Optional caller policy for native evidence and referenced reports.</param>
    /// <returns>Detached import evidence, or null when there is no importable completed result.</returns>
    internal static async Task<ParsedRun?> ParseAsync(string directory, CancellationToken ct,
        Action<string>? pathGuard = null)
    {
        directory = Canonical(directory);
        if (HistoricalNumericalStore.IsHistoricalCandidate(directory) &&
            HistoricalNumericalStore.IsNativeRun(directory, pathGuard))
        {
            return await HistoricalHistoryReports.ParseNativeAsync(directory, pathGuard, ct);
        }

        string workflow = Path.Combine(directory, "run.json");
        string fuzz = Path.Combine(directory, "report.json");
        string completion = Path.Combine(directory, "campaign-completion.json");
        if (StandaloneWorkflowEvidence.Exists(directory))
        {
            WorkflowReportSnapshot snapshot = await WorkflowReportReader.ReportAsync(directory, ct, pathGuard);
            byte[] projection =
                JsonSerializer.SerializeToUtf8Bytes(snapshot.Report, WorkflowJson.Default.WorkflowReport);
            return await ParseWorkflowProjectionAsync(directory, workflow, projection, snapshot.Revision,
                null, includeSupplemental: true, authoritativeFile: false, ct);
        }

        if (CampaignEvidenceRoot(directory) is { } campaignRoot)
        {
            string authority = Path.Combine(campaignRoot, CampaignTerminalEvidence.FileName);
            pathGuard?.Invoke(authority);
            Core.Persistence.ArtifactStoreFiles.RequireUnredirected(campaignRoot);
            Core.Persistence.ArtifactStoreFiles.RequireUnredirected(authority);
            return await ParseCampaignAsync(directory, authority, pathGuard, native: true, ct);
        }

        if (File.Exists(workflow))
        {
            return await ParseWorkflowAsync(directory, workflow, null, null, ct);
        }

        if (File.Exists(completion))
        {
            return await ParseCampaignAsync(directory, completion, pathGuard, native: false, ct);
        }

        if (File.Exists(fuzz))
        {
            return await ParseFuzzAsync(directory, fuzz, ct);
        }

        if (File.Exists(Path.Combine(directory, "historical-completion.json")))
        {
            return await HistoricalHistoryReports.ParseAsync(directory, ct, pathGuard);
        }

        if (OrderedCommandJournal.Exists(directory) && HistoricalNumericalStore.IsNativeRun(directory, pathGuard))
        {
            return await HistoricalHistoryReports.ParseNativeAsync(directory, pathGuard, ct);
        }

        string[] captures = Directory.GetFiles(directory, "*.results.json", SearchOption.TopDirectoryOnly);
        return captures.Length > 0 ? await ParseCapturesAsync(directory, captures, ct) : null;
    }

    /// <summary>Imports terminal CMake workflow evidence and preserves measurement comparability metadata.</summary>
    /// <remarks>
    /// Running/missing-status or unfinished reports are skipped; unsupported statuses fail. Source bytes are
    /// hashed. If start/end Host identity or fingerprint disagrees, the comparison fingerprint is left null
    /// rather than asserting that measurements shared one environment. This does not verify a durable ledger row.
    /// </remarks>
    internal static async Task<ParsedRun?> ParseWorkflowAsync(string directory, string path, string? reportSha256,
        Action<string>? pathGuard, CancellationToken ct, bool includeSupplemental = true)
    {
        pathGuard?.Invoke(path);
        byte[] bytes = await File.ReadAllBytesAsync(path, ct);
        string sourceHash = Hash(bytes);
        return reportSha256 is not null && !string.Equals(sourceHash, reportSha256, StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidDataException("Workflow report differs from durable finalization.")
            : await ParseWorkflowProjectionAsync(directory, path, bytes, sourceHash, pathGuard, includeSupplemental,
                authoritativeFile: true, ct);
    }

    private static async Task<ParsedRun?> ParseWorkflowProjectionAsync(string directory, string path, byte[] bytes,
        string sourceHash, Action<string>? pathGuard, bool includeSupplemental, bool authoritativeFile,
        CancellationToken ct)
    {
        using JsonDocument doc = JsonDocument.Parse(bytes);
        JsonElement root = doc.RootElement;
        Version(root, path, 1);
        string? status = Str(root, "status");
        if (status is null or "running")
        {
            return null;
        }

        if (status is not ("succeeded" or "failed" or "canceled"))
        {
            throw new InvalidDataException($"{path}: unsupported workflow status '{status}'.");
        }

        string? identity = Str(root, "workflow");
        if (string.IsNullOrWhiteSpace(identity) || !root.TryGetProperty("nodes", out JsonElement nodes)
                                                || nodes.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"{path}: workflow and nodes are required.");
        }

        ParsedRun run = new()
        {
            Run = new HistoryRun(Id(directory), directory, "workflow", identity,
                Str(root, "manifestHash"), Time(root, "startedAt"), Time(root, "finishedAt"),
                status, null, sourceHash)
            {
                SourceSnapshotId = Str(root, "sourceSnapshotId")
            }
        };
        if (run.Run.FinishedAt is null)
        {
            return null;
        }

        JsonElement? environment = Obj(root, "environment");
        if (environment is { } host)
        {
            HistoryHostEnvironment? details =
                JsonSerializer.Deserialize(host, HistoryJson.Default.HistoryHostEnvironment);
            HistoryHostEnvironment? end = Obj(root, "environmentAtEnd") is { } endHost
                ? JsonSerializer.Deserialize(endHost, HistoryJson.Default.HistoryHostEnvironment)
                : null;
            run.Run = run.Run with
            {
                HostId = details?.HostId,
                EnvironmentFingerprint = end is not null &&
                                         (end.HostId != details?.HostId || end.Fingerprint != details?.Fingerprint)
                    ? null
                    : details?.Fingerprint,
                Environment = details
            };
        }

        Dictionary<string, string> builds = new(StringComparer.Ordinal);
        Dictionary<string, string> overrides = new(StringComparer.Ordinal);
        if (root.TryGetProperty("buildEnvironments", out JsonElement buildArray)
            && buildArray.ValueKind == JsonValueKind.Array)
        {
            run.Run = run.Run with
            {
                BuildEnvironments = JsonSerializer.Deserialize(buildArray,
                    HistoryJson.Default.ListHistoryBuildEnvironment)
            };
            foreach (JsonElement build in buildArray.EnumerateArray())
            {
                if (Str(build, "directory") is { } buildPath && Str(build, "fingerprint") is { } hash)
                {
                    builds[buildPath + "\u001f" + Str(build, "configuration")] = hash;
                }
            }
        }

        if (root.TryGetProperty("toolchains", out JsonElement toolchains) &&
            toolchains.ValueKind == JsonValueKind.Array)
        {
            string[]? buildKeys = null;
            foreach (JsonElement toolchain in toolchains.EnumerateArray())
            {
                if (Str(toolchain, "buildDirectory") is { } directoryKey && Obj(toolchain, "linux") is { } linux &&
                    Str(linux, "vcpkgPackageTreeSha256") is { } packageTree)
                {
                    buildKeys ??= [.. builds.Keys.Order(StringComparer.Ordinal)];
                    ApplyPackageTree(builds, buildKeys, directoryKey, packageTree);
                }
            }
        }

        if (authoritativeFile)
        {
            AddArtifact(run, null, "workflow-report", path, run.Run.SourceHash);
        }

        string eventJournal = Path.Combine(directory, "events.jsonl");
        if (File.Exists(eventJournal))
        {
            AddArtifact(run, null, "event-journal", eventJournal);
        }

        LegacyTimingSampleIndices timingIndices = new();
        foreach (JsonElement node in nodes.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (node.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(Str(node, "id"))
                                                       || string.IsNullOrWhiteSpace(Str(node, "status")))
            {
                throw new InvalidDataException($"{path}: invalid node entry.");
            }

            string id = Str(node, "id")!;
            if (Str(node, "environmentOverrideHash") is { } overrideHash)
            {
                overrides[id] = overrideHash;
            }

            if (Str(node, "kind") == "profile")
            {
                run.ProfileInputs[id] = (Json(node, "arguments"), Scenario(node));
            }

            run.Nodes.Add(new(run.Run.Id, id, Str(node, "kind") ?? "unknown",
                Str(node, "status")!, Num(node, "durationSeconds"), Json(node, "dependencies"),
                Str(node, "buildDirectory"), Str(node, "configuration"), Str(node, "target")));
            BenchmarkTrial? trial = node.TryGetProperty("benchmarkTrial", out JsonElement trialJson)
                ? trialJson.Deserialize(HistoryJson.Default.BenchmarkTrial)
                : null;
            if (Num(node, "processDurationSeconds") is { } seconds
                && Str(node, "kind") == "run" && Str(node, "status") == "succeeded")
            {
                string? variant = TimingVariant(id);
                run.Measurements.Add(new(run.Run.Id, id, "process_wall_time", "s", seconds,
                    variant, Scenario(node), "run.json", "uninstrumented process wall time",
                    (trial is null ? null : TimingSampleIndex(id)) ?? timingIndices.Count(run, variant),
                    Json(node, "arguments"), null)
                {
                    BenchmarkTrial = trial
                });
            }

            if (!includeSupplemental)
            {
                continue;
            }

            ImportProcessResources(run, node, id);
            ImportBenchmarkMeasurements(run, node, id, trial);
            ImportBuildMeasurements(run, node, id);
            await ImportDagFlowHarnessAsync(directory, run, node, id, pathGuard, ct);
            AddArtifact(run, id, "stdout", Str(node, "stdout"));
            AddArtifact(run, id, "stderr", Str(node, "stderr"));
            JsonElement? artifact = Obj(node, "artifact");
            if (artifact is { } a)
            {
                AddArtifact(run, id, "executable", Str(a, "executable"), Str(a, "sha256"));
            }
            else if (Str(node, "kind") is "run" or "profile"
                     && Str(node, "executable") is { } executable
                     && Path.IsPathFullyQualified(executable))
            {
                AddArtifact(run, id, "executable", executable, Str(node, "executableSha256"));
            }
        }

        foreach ((string? Build, string? Configuration, string? Kit, string? Toolchain) evidence in nodes
                     .EnumerateArray()
                     .Select(node => (Str(node, "buildDirectory"), Str(node, "configuration"),
                         Str(node, "kitLockSha256"), Str(node, "toolchainFingerprint")))
                     .Where(entry => entry.Item3 is not null && entry.Item4 is not null).Distinct())
        {
            string key = evidence.Build + "\u001f" + evidence.Configuration;
            builds[key] =
                Hash(Encoding.UTF8.GetBytes(builds.GetValueOrDefault(key) + "\n" + evidence.Kit + "\n" +
                                            evidence.Toolchain));
        }

        if (!includeSupplemental)
        {
            SetMeasurementEnvironments(run, builds, overrides);
            return run;
        }

        await ImportProfileAsync(directory, run, pathGuard, ct);
        CompleteWorkflowImport(run, directory, "run.json", builds, overrides, pathGuard);
        return run;
    }

    // Build keys remain in their original string format for historical hash
    // compatibility. Binary search restricts each toolchain update to its exact
    // ordinal prefix range, rather than scanning every build configuration.
    private static void ApplyPackageTree(Dictionary<string, string> builds, string[] keys, string directory,
        string packageTree)
    {
        string prefix = directory + "\u001f";
        int start = Array.BinarySearch(keys, prefix, StringComparer.Ordinal);
        if (start < 0)
        {
            start = ~start;
        }

        for (int i = start; i < keys.Length && keys[i].StartsWith(prefix, StringComparison.Ordinal); i++)
        {
            string key = keys[i];
            builds[key] = Hash(Encoding.UTF8.GetBytes(builds[key] + "\n" + packageTree));
        }
    }

    // Both import paths append measurements while reading nodes. Legacy indices
    // count every earlier process_wall_time row in the same variant, including
    // explicitly indexed rows and supplemental measurements. Advance a cursor
    // instead of rescanning the entire accumulated measurement list.
    private sealed class LegacyTimingSampleIndices
    {
        private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal);
        private int nullVariant;
        private int indexed;

        internal int Count(ParsedRun run, string? variant)
        {
            while (indexed < run.Measurements.Count)
            {
                HistoryMeasurement measurement = run.Measurements[indexed++];
                if (measurement.Metric != "process_wall_time")
                {
                    continue;
                }

                if (measurement.Variant is { } key)
                {
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
                else
                {
                    nullVariant++;
                }
            }

            return variant is null ? nullVariant : counts.GetValueOrDefault(variant);
        }
    }

    private static void CompleteWorkflowImport(ParsedRun run, string directory, string evidenceSource,
        Dictionary<string, string> builds, Dictionary<string, string> overrides, Action<string>? pathGuard)
    {
        long observedBytes = 0;
        bool observedFiles = false;
        StringComparer paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (string artifact in run.Artifacts.Where(a => a.Type != "workflow-report")
                     .Select(a => a.Path).Distinct(paths))
        {
            string relative = Path.GetRelativePath(directory, artifact);
            if (Path.IsPathRooted(relative) || relative == ".."
                                            || relative.StartsWith(".." + Path.DirectorySeparatorChar,
                                                StringComparison.Ordinal))
            {
                continue;
            }

            pathGuard?.Invoke(artifact);
            FileInfo file = new(artifact);
            if (file.Exists && file.LinkTarget is null)
            {
                observedFiles = true;
                observedBytes = checked(observedBytes + file.Length);
            }
        }

        if (observedFiles)
        {
            run.Measurements.Add(new(run.Run.Id, null, "artifact_result_bytes", "B", observedBytes,
                null, null, evidenceSource, "referenced result files at import, distinct paths", 0, null, null));
        }

        SetMeasurementEnvironments(run, builds, overrides);

        FinalizeHash(run);
        if (observedFiles)
        {
            run.Run = run.Run with
            {
                SourceHash = Hash(Encoding.UTF8.GetBytes(run.Run.SourceHash + "|result-bytes:" +
                                                         observedBytes.ToString(CultureInfo.InvariantCulture)))
            };
        }
    }

    private static void SetMeasurementEnvironments(ParsedRun run, Dictionary<string, string> builds,
        Dictionary<string, string> overrides)
    {
        if (run.Run.EnvironmentFingerprint is not { } fingerprint)
        {
            return;
        }

        // Preserve the first matching node in report order, including the
        // legacy counters_/capture_ fallback for measurements without a node ID.
        Dictionary<string, HistoryNode> nodes = new(StringComparer.Ordinal);
        Dictionary<string, HistoryNode> captures = new(StringComparer.Ordinal);
        foreach (HistoryNode node in run.Nodes)
        {
            _ = nodes.TryAdd(node.Id, node);
            if (node.Id.StartsWith("counters_", StringComparison.Ordinal))
            {
                _ = captures.TryAdd(node.Id["counters_".Length..], node);
            }
            else if (node.Id.StartsWith("capture_", StringComparison.Ordinal))
            {
                _ = captures.TryAdd(node.Id["capture_".Length..], node);
            }
        }

        Dictionary<string, string> environments = new(StringComparer.Ordinal);
        for (int i = 0; i < run.Measurements.Count; i++)
        {
            HistoryMeasurement measurement = run.Measurements[i];
            HistoryNode? node = measurement.NodeId is { } id
                ? nodes.GetValueOrDefault(id)
                : captures.GetValueOrDefault(measurement.Variant ?? "");
            if (node is null || node.BuildDirectory is null)
            {
                continue;
            }

            string key = node.BuildDirectory + "\u001f" + node.Configuration;
            if (!builds.TryGetValue(key, out string? buildHash))
            {
                continue;
            }

            if (!environments.TryGetValue(node.Id, out string? environment))
            {
                environment = Hash(Encoding.UTF8.GetBytes(fingerprint + "\n" + buildHash + "\n"
                                                          + overrides.GetValueOrDefault(node.Id)));
                environments.Add(node.Id, environment);
            }

            run.Measurements[i] = measurement with { Environment = environment };
        }
    }

    private static void ImportBenchmarkMeasurements(ParsedRun run, JsonElement node, string id,
        BenchmarkTrial? trial)
    {
        if (Str(node, "kind") != "run" || Str(node, "status") != "succeeded"
                                       || !node.TryGetProperty("metrics", out JsonElement metrics) ||
                                       metrics.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (metrics.ValueKind != JsonValueKind.Array || metrics.GetArrayLength() is < 1 or > 32)
        {
            throw new InvalidDataException($"run.json: {id} has an invalid benchmark metrics array.");
        }

        string? variant = TimingVariant(id);
        string? scenario = Scenario(node);
        if (variant is not null)
        {
            // Matrix IDs append the Cartesian combination to the variant before
            // the repetition. Keep distinct workloads in separate History series.
            int separator = variant.LastIndexOf('_');
            if (separator > 0 && variant.Length - separator == 5
                              && int.TryParse(variant.AsSpan(separator + 1), NumberStyles.None,
                                  CultureInfo.InvariantCulture, out _))
            {
                string combination = variant[(separator + 1)..];
                scenario = scenario is null ? "case_" + combination : $"{scenario} [{combination}]";
                variant = variant[..separator];
            }
        }

        int sampleIndex = TimingSampleIndex(id) ?? 0;
        string? workload = Json(node, "arguments");
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (JsonElement sample in metrics.EnumerateArray())
        {
            if (sample.ValueKind != JsonValueKind.Object
                || Str(sample, "name") is not { Length: > 0 } name || !names.Add(name)
                || Str(sample, "unit") is not { Length: > 0 } unit
                || Str(sample, "path") is not { Length: > 0 } field
                || Str(sample, "direction") is not ("lower-is-better" or "higher-is-better")
                || Num(sample, "value") is not { } value)
            {
                throw new InvalidDataException($"run.json: {id} has an invalid benchmark metric sample.");
            }

            run.Measurements.Add(new(run.Run.Id, id, name, unit, value, variant, scenario,
                "run.json", "benchmark stdout JSON: " + field, sampleIndex, workload, null)
            {
                Direction = Str(sample, "direction"),
                BenchmarkTrial = trial
            });
        }
    }

    private static void ImportProcessResources(ParsedRun run, JsonElement node, string id, string source = "run.json")
    {
        if (Obj(node, "processResources") is not { } resources
            || Num(resources, "schemaVersion") != 1 || Num(resources, "samples") is not > 0
            || Num(resources, "sampleIntervalMilliseconds") is not > 0
            || Str(resources, "scope") is not ("visible-process-tree" or "direct-process")
            || Str(resources, "method") is not { Length: > 0 } collector)
        {
            return;
        }

        string method = collector + "; scope=" + Str(resources, "scope")
                        + "; interval-ms=" +
                        Num(resources, "sampleIntervalMilliseconds")!.Value.ToString(CultureInfo.InvariantCulture);
        foreach ((string property, string metric, string unit) in new[]
                     { ("peakRssBytes", "peak_rss_bytes", "B"), ("cpuSeconds", "cpu_time", "s") })
        {
            if (Num(resources, property) is { } value && double.IsFinite(value) && value >= 0)
            {
                run.Measurements.Add(new(run.Run.Id, id, metric, unit, value, TimingVariant(id),
                    Scenario(node), source, method, 0, Json(node, "arguments"), null));
            }
        }
    }

    private static void ImportBuildMeasurements(ParsedRun run, JsonElement node, string id)
    {
        if (Str(node, "kind") is not ("build" or "invoke") || Str(node, "status") != "succeeded")
        {
            return;
        }

        string scenario = Str(node, "target") ?? "";

        void Add(string metric, string unit, double? value, string method)
        {
            if (value is double n && double.IsFinite(n) && n >= 0)
            {
                run.Measurements.Add(new(run.Run.Id, id, metric, unit, n, id, scenario,
                    "run.json", method, 0, null, null));
            }
        }

        if (Str(node, "kind") == "build" || Obj(node, "compilerCache") is not null)
        {
            Add("build_wall_time", "s", Num(node, "processDurationSeconds"), "native build process wall time");
        }

        if (Obj(node, "compilerCache") is not { } cache || Num(cache, "schemaVersion") != 1
                                                        || Str(cache, "provider") is not ("ccache" or "sccache"))
        {
            return;
        }

        string provider = Str(cache, "provider")!;
        string? scope = Str(cache, "scope");
        if (scope is "build-attempt" or "shared-server")
        {
            string method = $"{provider} {scope} counters";
            Add("compiler_cache_hits", "count", Num(cache, "hits"), method);
            Add("compiler_cache_misses", "count", Num(cache, "misses"), method);
            Add("compiler_cache_remote_read_hits", "count", Num(cache, "remoteReadHits"), method);
            Add("compiler_cache_remote_writes", "count", Num(cache, "remoteWrites"), method);
            Add("compiler_cache_reported_work_time", "s", Num(cache, "compilerWorkSeconds"), method);
        }

        Add("compiler_cache_bytes_read", "B", Num(cache, "bytesRead"), "per-attempt backend telemetry");
        Add("compiler_cache_bytes_written", "B", Num(cache, "bytesWritten"), "per-attempt backend telemetry");
        Add("compiler_time", "s", Num(cache, "compileSeconds"), "per-attempt backend telemetry");
    }

    // Only import snapshots explicitly recorded in run.json. No directory search,
    // and no reading mutable artifacts from the native build tree.
    internal static async Task ImportDagFlowHarnessAsync(string directory, ParsedRun run, JsonElement node, string id,
        Action<string>? pathGuard, CancellationToken ct)
    {
        if (Obj(node, "outputs") is not { } outputs ||
            (!outputs.TryGetProperty("dagflow-summary.json", out _) &&
             !outputs.TryGetProperty("dagflow-0-summary.json", out _)))
        {
            return;
        }

        Dictionary<string, JsonElement> properties = new(StringComparer.Ordinal);
        foreach (JsonProperty property in outputs.EnumerateObject())
        {
            properties[property.Name] = property.Value;
        }

        await ImportDagFlowHarnessAsync(directory, run, id, properties.ContainsKey,
            name => StringValue(properties.GetValueOrDefault(name)), pathGuard, ct);
    }

    private static async Task ImportDagFlowHarnessAsync(string directory, ParsedRun run, string id,
        Func<string, bool> has, Func<string, string?> value, Action<string>? pathGuard, CancellationToken ct)
    {
        if (has("dagflow-summary.json"))
        {
            await ImportDagFlowHarnessEntryAsync(directory, run, value, id, "dagflow-", null, pathGuard, ct);
        }

        // Multiple harness results can originate from one native invoke.
        for (int index = 0; has($"dagflow-{index}-summary.json"); index++)
        {
            await ImportDagFlowHarnessEntryAsync(directory, run, value, id, $"dagflow-{index}-", $"harness-{index}",
                pathGuard, ct);
        }
    }

    private static async Task ImportDagFlowHarnessEntryAsync(string directory, ParsedRun run,
        Func<string, string?> outputValue, string id, string prefix, string? variant, Action<string>? pathGuard,
        CancellationToken ct)
    {
        string Saved(string name)
        {
            string relative = outputValue(prefix + name)
                              ?? throw new InvalidDataException($"{id}: incomplete DagFlow harness snapshot.");
            if (Path.IsPathRooted(relative))
            {
                throw new InvalidDataException($"{id}: absolute harness snapshot path.");
            }

            string full = Path.GetFullPath(Path.Combine(directory, relative));
            string inside = Path.GetRelativePath(directory, full);
            return inside == ".." || inside.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                  || Path.IsPathRooted(inside) || !File.Exists(full)
                ? throw new InvalidDataException($"{id}: missing or escaping DagFlow snapshot {name}.")
                : full;
        }

        string manifestPath = Saved("manifest.json");
        string summaryPath = Saved("summary.json");
        string runsPath = Saved("runs.jsonl");
        foreach ((string? type, string? path) in new[]
                 {
                     ("dagflow-manifest", manifestPath),
                     ("dagflow-summary", summaryPath), ("dagflow-runs", runsPath)
                 })
        {
            pathGuard?.Invoke(path);
            AddArtifact(run, id, type, path, await HashFileAsync(path, ct));
        }

        if (outputValue(prefix + "replay-binary") is { } executable)
        {
            string original = Path.GetFullPath(Path.Combine(directory, executable));
            if (!original.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !File.Exists(original))
            {
                throw new InvalidDataException($"{id}: invalid snapshotted replay binary.");
            }

            pathGuard?.Invoke(original);
            AddArtifact(run, id, "dagflow-replay-binary", original, await HashFileAsync(original, ct));
        }

        using JsonDocument summary = await ReadAsync(summaryPath, ct);
        JsonElement root = summary.RootElement;
        if (Str(root, "status") != "passed" || Obj(root, "cases") is not { } cases)
        {
            throw new InvalidDataException($"{summaryPath}: harness did not pass or has no cases.");
        }

        // Older DagFlow generic harnesses omit manifest_sha256; the explicit
        // per-run copy is still immutable and independently hashed for history.
        byte[] manifestBytes = await File.ReadAllBytesAsync(manifestPath, ct);
        string? hash = Str(root, "manifest_sha256");
        if (hash is not null &&
            !string.Equals(hash, Hash(manifestBytes), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{summaryPath}: manifest SHA-256 does not match the snapshot.");
        }

        using JsonDocument manifest = JsonDocument.Parse(manifestBytes);
        JsonElement? manifestCases = Obj(manifest.RootElement, "cases");
        Dictionary<(string Case, string Metric), (double Scale, int Count)> expected = [];
        foreach (JsonProperty item in cases.EnumerateObject())
        {
            if (Obj(item.Value, "metrics") is not { } metrics)
            {
                continue;
            }

            foreach (JsonProperty metric in metrics.EnumerateObject())
            {
                if (Num(metric.Value, "scale") is not { } scale || scale <= 0
                                                                || Num(metric.Value, "count") is not { } n || n < 0 ||
                                                                n != Math.Truncate(n))
                {
                    throw new InvalidDataException($"{summaryPath}: invalid metric metadata.");
                }

                expected[(item.Name, metric.Name)] = (scale, checked((int)n));
            }
        }

        Dictionary<(string Case, string Metric), int> counts = [];
        await foreach (string line in File.ReadLinesAsync(runsPath, ct))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using JsonDocument parsed = JsonDocument.Parse(line);
            JsonElement row = parsed.RootElement;
            if (hash is not null && Str(row, "manifest_sha256") is { } rowHash && rowHash != hash)
            {
                throw new InvalidDataException($"{runsPath}: manifest hash mismatch.");
            }

            if (!row.TryGetProperty("warmup", out JsonElement warmup) ||
                warmup.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new InvalidDataException($"{runsPath}: invalid warmup flag.");
            }

            if (warmup.GetBoolean() || Str(row, "result") != "0")
            {
                continue;
            }

            if (Str(row, "case") is not { } caseName || Obj(row, "output") is not { } data)
            {
                throw new InvalidDataException($"{runsPath}: missing case or output.");
            }

            foreach (JsonProperty value in data.EnumerateObject())
            {
                (string Case, string Metric) key = (Case: caseName, Metric: value.Name);
                if (!expected.ContainsKey(key))
                {
                    continue;
                }

                if (value.Value.ValueKind != JsonValueKind.Number || !value.Value.TryGetDouble(out double number) ||
                    !double.IsFinite(number))
                {
                    throw new InvalidDataException($"{runsPath}: nonfinite metric {value.Name}.");
                }

                int index = counts.GetValueOrDefault(key);
                counts[key] = index + 1;
                // Compare workloads by explicit harness case recipe (never by
                // binary SHA-256, which naturally changes across revisions).
                string? recipe = manifestCases is { } mc && mc.TryGetProperty(caseName, out JsonElement caseRecipe)
                    ? caseRecipe.GetRawText()
                    : null;
                run.Measurements.Add(new(run.Run.Id, id, value.Name, "", number,
                    variant, caseName, "dagflow-runs.jsonl", "dagflow-harness", index,
                    recipe, null));
            }
        }

        foreach (((string Case, string Metric) key, (double Scale, int Count) spec) in expected)
        {
            if (counts.GetValueOrDefault(key) != spec.Count)
            {
                throw new InvalidDataException(
                    $"{runsPath}: sample count does not match summary for {key.Case}/{key.Metric}.");
            }
        }
    }

    private static string? TimingVariant(string id)
    {
        if (!id.StartsWith("timing_", StringComparison.Ordinal))
        {
            return null;
        }

        string tail = id["timing_".Length..];
        int split = tail.LastIndexOf('_');
        return split > 0 && int.TryParse(tail[(split + 1)..], out _) ? tail[..split] : null;
    }

    private static int? TimingSampleIndex(string id) =>
        id.StartsWith("timing_", StringComparison.Ordinal)
        && int.TryParse(id.AsSpan(id.LastIndexOf('_') + 1), NumberStyles.None,
            CultureInfo.InvariantCulture, out int repeat) && repeat > 0
            ? repeat - 1
            : null;

    private static string? Scenario(JsonElement node)
    {
        return node.TryGetProperty("arguments", out JsonElement args) && args.ValueKind == JsonValueKind.Array
            ? Scenario([
                .. args.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            ])
            : null;
    }

    private static string? Scenario(List<string> values)
    {
        for (int i = 0; i + 1 < values.Count; i++)
        {
            if (values[i] == "--scenario")
            {
                return values[i + 1];
            }
        }

        return null;
    }

    private static async Task<ParsedRun?> ParseFuzzAsync(string directory, string path, CancellationToken ct)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path, ct);
        return ParseFuzzProjection(directory, path, bytes, null);
    }

    private static ParsedRun? ParseFuzzProjection(string directory, string path, byte[] bytes,
        CampaignTerminalEvidence? evidence)
    {
        using JsonDocument doc = JsonDocument.Parse(bytes);
        JsonElement root = doc.RootElement;
        if (evidence is null && (Str(root, "NativeEvidenceVersion") is not null ||
                                 Str(root, "nativeEvidenceVersion") is not null ||
                                 Str(root, "FinalCorpusSha256") is not null ||
                                 Str(root, "finalCorpusSha256") is not null))
        {
            throw new InvalidDataException("Native fuzz evidence namespace is missing.");
        }

        if (!root.TryGetProperty("layer", out _) && !root.TryGetProperty("Layer", out _))
        {
            return null;
        }

        if (root.TryGetProperty("SchemaVersion", out _))
        {
            using MemoryStream normalized = new();
            using (Utf8JsonWriter writer = new(normalized))
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    writer.WritePropertyName(JsonNamingPolicy.CamelCase.ConvertName(property.Name));
                    property.Value.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            return ParseFuzzProjectionCore(directory, path, normalized.ToArray(), Hash(bytes), evidence);
        }

        return ParseFuzzProjectionCore(directory, path, bytes, Hash(bytes), evidence);
    }

    private static ParsedRun? ParseFuzzProjectionCore(string directory, string path, byte[] bytes, string reportHash,
        CampaignTerminalEvidence? evidence)
    {
        using JsonDocument doc = JsonDocument.Parse(bytes);
        JsonElement root = doc.RootElement;
        Version(root, path, 1);
        string? status = Str(root, "status");
        if (evidence is not null && (Num(root, "nativeEvidenceVersion") != (evidence.TrialJournal is null ? 1 : 2) ||
                                     status != evidence.Status ||
                                     Time(root, "startedAt") !=
                                     evidence.StartedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ||
                                     Time(root, "finishedAt") !=
                                     evidence.FinishedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ||
                                     (status == "succeeded" && Str(root, "finalCorpusSha256") is null)))
        {
            throw new InvalidDataException("Invalid native fuzz report.");
        }

        if (status is null || status == "running" || Time(root, "finishedAt") is null)
        {
            return null;
        }

        if (status is not ("succeeded" or "failed" or "canceled"))
        {
            throw new InvalidDataException($"{path}: unsupported fuzz status '{status}'.");
        }

        ParsedRun run = new()
        {
            Run = new(Id(directory), directory, "fuzz", Str(root, "layer"),
                null, Time(root, "startedAt"), Time(root, "finishedAt"), status, null, reportHash)
        };
        AddArtifact(run, null, "fuzz-report", path, reportHash);
        AddArtifact(run, null, "executable", Str(root, "executable"), Str(root, "executableSha256"));
        if (root.TryGetProperty("crashArtifacts", out JsonElement crashes) && crashes.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in crashes.EnumerateArray())
            {
                AddArtifact(run, null, "crash", item.GetString());
            }
        }

        return run;
    }

    /// <summary>Imports a terminal campaign only after matching its referenced report hash.</summary>
    /// <remarks>
    /// The marker must reference a leaf report name in the same directory. Missing/changed reports fail;
    /// a missing finish timestamp or nonterminal marker is skipped. Source identity combines marker and report
    /// hashes so changed completion evidence refreshes history rather than licensing campaign replay.
    /// </remarks>
    internal static string? CampaignEvidenceRoot(string directory)
    {
        string path = Path.Combine(directory, CampaignTerminalEvidence.DirectoryName);
        return Path.Exists(path) || new DirectoryInfo(path).LinkTarget is not null ? path : null;
    }

    private static async Task<ParsedRun?> ParseCampaignAsync(string directory, string marker, Action<string>? pathGuard,
        bool native, CancellationToken ct)
    {
        byte[] bytes = await File.ReadAllBytesAsync(marker, ct);
        string? name, campaign, claimedHash, status;
        string? started, finished;
        if (native)
        {
            CampaignTerminalEvidence evidence = CampaignTerminalEvidence.Decode(bytes);
            await CampaignTrialVerifier.VerifyAsync(directory, evidence, pathGuard, ct);
            if (evidence.Campaign is "mutation" or "weak-memory" && evidence.ResultDocumentId is not null)
            {
                return await ParseRetainedMutationAsync(directory, marker, bytes, evidence, pathGuard, ct);
            }

            if (evidence.Campaign == "fuzz")
            {
                if (evidence.ResultDocumentId is not null)
                {
                    return await ParseRetainedFuzzAsync(directory, marker, bytes, evidence, pathGuard, ct);
                }

                if (evidence.Report != "report.json")
                {
                    throw new InvalidDataException("Invalid native fuzz report name.");
                }

                string fuzzPath = Path.Combine(directory, evidence.Report);
                pathGuard?.Invoke(fuzzPath);
                Core.Persistence.ArtifactStoreFiles.RequireUnredirected(fuzzPath);
                byte[] fuzzBytes = await File.ReadAllBytesAsync(fuzzPath, ct);
                if (Hash(fuzzBytes) != evidence.ReportSha256)
                {
                    throw new InvalidDataException("Fuzz report differs from native terminal evidence.");
                }

                ParsedRun fuzzRun = ParseFuzzProjection(directory, fuzzPath, fuzzBytes, evidence)
                                    ?? throw new InvalidDataException("Native fuzz report is not terminal.");
                string nativeMarkerHash = Hash(bytes);
                fuzzRun.Run = fuzzRun.Run with
                {
                    SourceHash = Hash(Encoding.UTF8.GetBytes(nativeMarkerHash + evidence.ReportSha256))
                };
                AddArtifact(fuzzRun, null, "campaign-completion", marker, nativeMarkerHash);
                if (evidence.FinalCorpusInventorySha256 is { } corpusDigest)
                {
                    string corpus = Path.Combine(directory, CampaignTerminalEvidence.DirectoryName,
                        FuzzCorpusInventory.FinalFile);
                    pathGuard?.Invoke(corpus);
                    Core.Persistence.ArtifactStoreFiles.RequireUnredirected(corpus);
                    _ = await FuzzCorpusInventory.ReadAsync(corpus, corpusDigest, ct);
                    AddArtifact(fuzzRun, null, "fuzz-corpus-inventory", corpus, corpusDigest);
                }

                return fuzzRun;
            }

            (campaign, name, claimedHash, started, finished, status) = (evidence.Campaign, evidence.Report,
                evidence.ReportSha256, evidence.StartedAt.ToString("O", CultureInfo.InvariantCulture),
                evidence.FinishedAt.ToString("O", CultureInfo.InvariantCulture), evidence.Status);
        }
        else
        {
            using JsonDocument doc = JsonDocument.Parse(bytes);
            JsonElement root = doc.RootElement;
            Version(root, marker, 1);
            (campaign, name, claimedHash, started, finished, status) = (Str(root, "campaign"), Str(root, "report"),
                Str(root, "reportSha256"), Time(root, "startedAt"), Time(root, "finishedAt"), Str(root, "status"));
        }

        if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name))
        {
            throw new InvalidDataException($"{marker}: report must be a file name in the same directory.");
        }

        string reportPath = Path.Combine(directory, name);
        pathGuard?.Invoke(reportPath);
        if (!File.Exists(reportPath))
        {
            throw new FileNotFoundException($"Campaign report referenced by {marker} is missing.", reportPath);
        }

        string reportHash = await HashFileAsync(reportPath, ct);
        if (reportHash != claimedHash)
        {
            throw new InvalidDataException($"{marker}: report hash changed after completion; rerun the campaign.");
        }

        if (status is not ("succeeded" or "failed" or "canceled") || finished is null)
        {
            return null;
        }

        string markerHash = Hash(bytes);
        ParsedRun run = new()
        {
            Run = new(Id(directory), directory, "campaign",
                campaign, null, started, finished,
                status, null, Hash(Encoding.UTF8.GetBytes(markerHash + reportHash)))
        };
        AddArtifact(run, null, "campaign-completion", marker, markerHash);
        AddArtifact(run, null, "campaign-report", reportPath, reportHash);
        return run;
    }

    private static async Task<ParsedRun> ParseRetainedMutationAsync(string directory, string marker, byte[] markerBytes,
        CampaignTerminalEvidence terminal, Action<string>? pathGuard, CancellationToken ct)
    {
        if (terminal.Campaign == "weak-memory")
        {
            _ = await WeakMemoryNativeDocuments.ReadAsync(directory, terminal, pathGuard, ct);
        }
        else if (terminal.IsQueueMutation)
        {
            _ = await QueueMutationNativeDocuments.ReadAsync(directory, terminal, pathGuard, ct);
        }
        else
        {
            _ = await MutationNativeDocuments.ReadAsync(directory, terminal, pathGuard, ct);
        }

        string markerHash = Hash(markerBytes);
        ParsedRun run = new()
        {
            Run = new(Id(directory), directory, "campaign", terminal.Campaign, null,
                terminal.StartedAt.ToString("O", CultureInfo.InvariantCulture),
                terminal.FinishedAt.ToString("O", CultureInfo.InvariantCulture), terminal.Status, null,
                Hash(Encoding.UTF8.GetBytes((terminal.HistoricalTerminalSha256 ?? markerHash) + terminal.ReportSha256)))
        };
        AddArtifact(run, null, "campaign-completion", marker, markerHash);
        AddArtifact(run, null,
            terminal.Campaign == "weak-memory" ? "weak-memory-definition" :
            terminal.IsQueueMutation ? "queue-mutation-definition" : "mutation-definition",
            MutationNativeDocuments.BlobPath(directory, terminal.TrialJournal!, terminal.DefinitionBlobId!),
            terminal.DefinitionBlobId);
        AddArtifact(run, null,
            terminal.Campaign == "weak-memory" ? "weak-memory-result" :
            terminal.IsQueueMutation ? "queue-mutation-result" : "mutation-result",
            MutationNativeDocuments.BlobPath(directory, terminal.TrialJournal!, terminal.ResultBlobId!),
            terminal.ResultBlobId);
        return run;
    }

    private static async Task<ParsedRun> ParseRetainedFuzzAsync(string directory, string marker, byte[] markerBytes,
        CampaignTerminalEvidence terminal, Action<string>? pathGuard, CancellationToken ct)
    {
        FuzzRunReport report = await FuzzRunDocuments.ReadResultAsync(directory, terminal, pathGuard, ct);
        string markerHash = Hash(markerBytes);
        string source =
            Hash(Encoding.UTF8.GetBytes((terminal.HistoricalTerminalSha256 ?? markerHash) + terminal.ReportSha256));
        ParsedRun run = new()
        {
            Run = new(Id(directory), directory, "fuzz", report.Layer, null,
                report.StartedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                report.FinishedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), report.Status, null, source)
        };
        AddArtifact(run, null, "fuzz-result", FuzzRunDocuments.BlobPath(directory, terminal.ResultBlobId!),
            terminal.ResultBlobId);
        AddArtifact(run, null, "campaign-completion", marker, markerHash);
        AddArtifact(run, null, "executable", report.Executable, report.ExecutableSha256);
        foreach (string crash in report.CrashArtifacts)
        {
            AddArtifact(run, null, "crash", crash, report.ArtifactSha256.GetValueOrDefault(crash));
        }

        if (terminal.FinalCorpusDocumentId is not null && terminal.FinalCorpusInventorySha256 is { } digest)
        {
            await FuzzCorpusVerifier.VerifyCorpusSnapshotAsync(directory, Path.Combine(directory, "corpus"), report,
                pathGuard, ct);
            AddArtifact(run, null, "fuzz-corpus-inventory", FuzzRunDocuments.BlobPath(directory, digest), digest);
        }

        return run;
    }

    /// <summary>Combines top-level capture records into one history run without asserting cross-backend equivalence.</summary>
    /// <remarks>
    /// Each selected record must have capture ID, finish time and status. Incomplete records skip the run;
    /// unsupported statuses fail. Any failed/canceled capture makes the aggregate run failed. Raw trace hashes
    /// are recorded from capture metadata here, not independently verified as durable operation completion.
    /// </remarks>
    private static async Task<ParsedRun?> ParseCapturesAsync(string directory, string[] paths, CancellationToken ct)
    {
        ParsedRun run = new()
        {
            Run = new(Id(directory), directory, "profile-captures", null,
                null, null, null, "succeeded", null, "")
        };
        List<string> captureDigests = [];
        foreach (string? path in paths.Order(StringComparer.Ordinal))
        {
            byte[] bytes = await File.ReadAllBytesAsync(path, ct);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            JsonElement root = doc.RootElement;
            if (Str(root, "captureId") is null || Time(root, "finishedAt") is null
                                               || Str(root, "status") is null)
            {
                return null;
            }

            string status = Str(root, "status")!;
            if (status is not ("complete" or "failed" or "canceled"))
            {
                throw new InvalidDataException($"{path}: unsupported capture status '{status}'.");
            }

            string id = Str(root, "captureId")!;
            run.Nodes.Add(new(run.Run.Id, id, "profile", status, null, null, null, null, null));
            string digest = Hash(bytes);
            captureDigests.Add(digest);
            AddArtifact(run, id, "capture-result", path, digest);
            AddArtifact(run, id, "trace", Str(root, "rawTrace"), Str(root, "rawTraceSha256"),
                Json(root, "eventSource"));
            string manifest = Path.Combine(directory, id + ".manifest.json");
            if (File.Exists(manifest))
            {
                byte[] manifestBytes = await File.ReadAllBytesAsync(manifest, ct);
                using JsonDocument md = JsonDocument.Parse(manifestBytes);
                Version(md.RootElement, manifest, 1);
                AddArtifact(run, id, "capture-manifest", manifest, Hash(manifestBytes));
            }

            if (status != "complete")
            {
                run.Run = run.Run with { Status = "failed" };
            }

            run.Run = run.Run with
            {
                StartedAt = run.Run.StartedAt ?? Time(root, "startedAt"),
                FinishedAt = Time(root, "finishedAt")
            };
        }

        run.Run = run.Run with
        {
            SourceHash = Hash(Encoding.UTF8.GetBytes(string.Join("|", captureDigests)))
        };
        await ImportProfileAsync(directory, run, null, ct);
        FinalizeHash(run);
        return run;
    }

    /// <summary>Extends source identity with deterministically ordered small-artifact hash metadata.</summary>
    /// <remarks>
    /// Excludes trace and executable artifacts from this additional identity component. Does not open or
    /// rehash those large artifacts, establish a filesystem snapshot or guarantee that every source change
    /// will be detected independently of the parser's selected evidence.
    /// </remarks>
    private static void FinalizeHash(ParsedRun run)
    {
        IEnumerable<string> small = run.Artifacts.Where(a => a.Sha256 is not null
                                                             && a.Type is not ("trace" or "executable"))
            .OrderBy(a => a.Path, StringComparer.Ordinal)
            .Select(a => a.Path + ":" + a.Sha256);
        run.Run = run.Run with
        {
            SourceHash = Hash(Encoding.UTF8.GetBytes(
                run.Run.SourceHash + "|" + string.Join("|", small)))
        };
    }

    /// <summary>Enriches detached run evidence with capture, analysis and counter metadata from the results directory.</summary>
    /// <remarks>
    /// Preserves backend/method/unit fields instead of equating counters across sources. Version checks and
    /// metadata reads may fail; database mutation is deferred until the caller has parsed the entire batch.
    /// Raw trace references/hashes are metadata; merely importing them does not attest current trace contents.
    /// </remarks>
    private static async Task ImportProfileAsync(string directory, ParsedRun run, Action<string>? pathGuard,
        CancellationToken ct,
        bool includeCaptureJson = true)
    {
        string commandsPath = Path.Combine(directory, "commands.json");
        bool nativeCommands = OrderedCommandJournal.Exists(directory);
        if (nativeCommands || File.Exists(commandsPath))
        {
            System.Text.Json.Nodes.JsonArray projection =
                await OrderedCommandJournal.LoadProjectionAsync(directory, nativeCommands, ct, pathGuard);
            using JsonDocument commands = JsonDocument.Parse(projection.ToJsonString());
            if (commands.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement command in commands.RootElement.EnumerateArray())
                {
                    if (Num(command, "returncode") is not null && Str(command, "label") is { } label)
                    {
                        ImportProcessResources(run, command, "command:" + label,
                            nativeCommands ? "commands.native/journal.sqlite" : "commands.json");
                    }
                }
            }
        }

        Task<string> GuardedHashAsync(string file)
        {
            pathGuard?.Invoke(file);
            return HashFileAsync(file, ct);
        }

        string[] captureFiles = includeCaptureJson ? Directory.GetFiles(directory, "*.results.json") : [];
        Dictionary<string, (string Trace, string Digest, string Mode)> perfCaptures = new(StringComparer.Ordinal);
        Dictionary<string, (string Backend, string Trace, string Digest)> importedTraces = new(StringComparer.Ordinal);
        foreach (string? path in captureFiles.Order(StringComparer.Ordinal))
        {
            pathGuard?.Invoke(path);
            byte[] bytes = await File.ReadAllBytesAsync(path, ct);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            JsonElement root = doc.RootElement;
            string? id = Str(root, "captureId");
            if (id is null)
            {
                continue;
            }

            AddArtifact(run, id, "capture-result", path, Hash(bytes));
            AddArtifact(run, id, "trace", Str(root, "rawTrace"), Str(root, "rawTraceSha256"),
                Json(root, "eventSource"));
            if (Str(root, "backend") == "perf" && Str(root, "mode") is ("cpu" or "scheduler") and string mode
                                               && Str(root, "status") is "complete" or "succeeded"
                                               && Str(root, "rawTrace") is { } rawTrace &&
                                               Str(root, "rawTraceSha256") is { } digest)
            {
                _ = perfCaptures.TryAdd(id, (rawTrace, digest, mode));
            }

            if (Str(root, "backend") is ("lttng" or "perfetto") and string backend &&
                Str(root, "mode") is "trace" or "scheduler"
                && Str(root, "status") is "complete" or "succeeded" && Str(root, "rawTrace") is { } imported
                && Str(root, "rawTraceSha256") is { } importedDigest)
            {
                _ = importedTraces.TryAdd(id, (backend, imported, importedDigest));
            }

            string manifest = Path.Combine(directory, id + ".manifest.json");
            if (File.Exists(manifest))
            {
                pathGuard?.Invoke(manifest);
                byte[] manifestBytes = await File.ReadAllBytesAsync(manifest, ct);
                using JsonDocument md = JsonDocument.Parse(manifestBytes);
                Version(md.RootElement, manifest, 1);
                AddArtifact(run, id, "capture-manifest", manifest, Hash(manifestBytes));
            }
        }

        string[] comparisons =
            ["comparison.json", "counter-comparison.json", "analysis.json", "runs.jsonl", "commands.json"];
        foreach (string? name in comparisons)
        {
            if (nativeCommands && name == "commands.json")
            {
                continue;
            }

            string path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                if (name == "comparison.json")
                {
                    pathGuard?.Invoke(path);
                    using JsonDocument doc = await ReadAsync(path, ct);
                    Version(doc.RootElement, path, 1);
                }

                pathGuard?.Invoke(path);
                AddArtifact(run, null, name, path, await HashFileAsync(path, ct));
            }
        }

        string counterPath = Path.Combine(directory, "counter-comparison.json");
        if (File.Exists(counterPath))
        {
            pathGuard?.Invoke(counterPath);
            using JsonDocument doc = await ReadAsync(counterPath, ct);
            JsonElement root = doc.RootElement;
            if (Num(root, "schemaVersion") is not (1 or 2))
            {
                throw new InvalidDataException(
                    $"{counterPath}: unsupported counter-comparison schemaVersion; expected 1 or 2.");
            }

            string backend = Str(root, "backend") ?? "unknown";
            if (root.TryGetProperty("variants", out JsonElement variants) && variants.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement variant in variants.EnumerateArray())
                {
                    foreach (string? collection in new[] { "events", "derived" })
                    {
                        if (Obj(variant, collection) is { } events)
                        {
                            foreach (JsonProperty ev in events.EnumerateObject())
                            {
                                if (Num(ev.Value, "value") is { } value)
                                {
                                    run.Measurements.Add(new(run.Run.Id, null, ev.Name,
                                        Str(ev.Value, "unit") ?? "", value, Str(variant, "name"),
                                        run.ProfileInputs.GetValueOrDefault("counters_" + Str(variant, "name"))
                                            .Scenario,
                                        "counter-comparison.json", collection == "derived"
                                            ? "perf stat derived" +
                                              (Str(ev.Value, "domain") is { } domain ? " " + domain : "")
                                            : backend, 0,
                                        run.ProfileInputs.GetValueOrDefault("counters_" + Str(variant, "name"))
                                            .Workload,
                                        null));
                                }
                            }
                        }
                    }
                }
            }
        }

        string analysisPath = Path.Combine(directory, "analysis.json");
        HashSet<string> failedAnalyses = new(StringComparer.Ordinal);
        if (File.Exists(analysisPath))
        {
            pathGuard?.Invoke(analysisPath);
            using JsonDocument doc = await ReadAsync(analysisPath, ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"{analysisPath}: expected an array of profile captures.");
            }

            HashSet<(string Metric, string? Variant)> perfCounters =
            [
                .. run.Measurements
                    .Where(m => m.Method == "perf stat")
                    .Select(m => (m.Metric, m.Variant))
            ];

            foreach (JsonElement capture in doc.RootElement.EnumerateArray())
            {
                if (capture.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (Str(capture, "analysisStatus") is "failed" or "capture_failed"
                    && Str(capture, "captureId") is { } failedId)
                {
                    _ = failedAnalyses.Add(failedId);
                }

                if (Str(capture, "captureId") is { } importedId && Obj(capture, "traceEvidence") is { } traceEvidence
                                                                && importedTraces.Remove(importedId,
                                                                    out (string Backend, string Trace, string Digest)
                                                                    imported)
                                                                && Str(capture, "backend") == imported.Backend)
                {
                    await ImportNormalizedTraceAsync(run, importedId, traceEvidence, imported, directory, pathGuard,
                        ct);
                }

                if (Str(capture, "backend") == "perf" && Str(capture, "captureId") is { } perfId
                                                      && perfCaptures.Remove(perfId,
                                                          out (string Trace, string Digest, string Mode) saved)
                                                      && Str(capture, "mode") == saved.Mode)
                {
                    if (Obj(capture, "toolkitAnalysis") is { } toolkit && Num(toolkit, "schemaVersion") == 2)
                    {
                        await ImportPerfToolkitAsync(run, perfId, toolkit, saved, directory, GuardedHashAsync, ct);
                    }

                    string? sidecar = saved.Mode == "cpu" ? Str(capture, "modules")
                        : Obj(capture, "schedulerAnalysis") is { } scheduler ? Str(scheduler, "artifact") : null;
                    if (sidecar is not null)
                    {
                        await ImportPerfSidecarAsync(run, perfId, sidecar, saved, directory, GuardedHashAsync, ct);
                    }
                }

                if (Str(capture, "backend") != "perf"
                    || Str(capture, "mode") != "counters"
                    || Obj(capture, "counters") is not { } counters)
                {
                    continue;
                }

                string? captureId = Str(capture, "captureId");
                string? variant = captureId is not null && captureId.StartsWith("counters_", StringComparison.Ordinal)
                    ? captureId["counters_".Length..]
                    : captureId is not null && captureId.StartsWith("capture_", StringComparison.Ordinal)
                        ? captureId["capture_".Length..]
                        : null;
                foreach (JsonProperty counter in counters.EnumerateObject())
                {
                    if (Num(counter.Value, "value") is not { } value)
                    {
                        continue;
                    }

                    if (!perfCounters.Add((counter.Name, variant)))
                    {
                        continue;
                    }

                    run.Measurements.Add(new(run.Run.Id, captureId, counter.Name,
                        Str(counter.Value, "unit") ?? "", value, variant,
                        captureId is null ? null : run.ProfileInputs.GetValueOrDefault(captureId).Scenario,
                        "analysis.json", "perf stat", 0,
                        captureId is null ? null : run.ProfileInputs.GetValueOrDefault(captureId).Workload, null));
                }
            }
        }

        string normalized = Path.Combine(directory, "traces", "normalized");
        if (Directory.Exists(normalized))
        {
            pathGuard?.Invoke(normalized);
            foreach (string file in Directory.GetFiles(normalized, "*.stacks.json"))
            {
                string captureId = Path.GetFileName(file)[..^".stacks.json".Length];
                if (failedAnalyses.Contains(captureId))
                {
                    continue;
                }

                pathGuard?.Invoke(file);
                using JsonDocument parsed = await ReadAsync(file, ct);
                if (Num(parsed.RootElement, "schemaVersion") is not (1 or 2))
                {
                    throw new InvalidDataException(
                        $"{file}: unsupported normalized stack schemaVersion; expected 1 or 2.");
                }

                AddArtifact(run, captureId, "cpu-stacks", file, await HashFileAsync(file, ct),
                    Str(parsed.RootElement, "analysisStatus"));
            }

            foreach (string file in Directory.GetFiles(normalized, "*.timeline.jsonl"))
            {
                AddArtifact(run, Path.GetFileName(file)[..^".timeline.jsonl".Length],
                    "scheduler-timeline", file, await GuardedHashAsync(file));
            }
        }

        if (Directory.Exists(normalized))
        {
            foreach (string path in Directory.GetFiles(normalized, "*.etw-pmc.json").Order(StringComparer.Ordinal))
            {
                pathGuard?.Invoke(path);
                using JsonDocument doc = await ReadAsync(path, ct);
                JsonElement summary = doc.RootElement;
                Version(summary, path, 1);
                if (Str(summary, "backend") != "etw" || Str(summary, "method") != "etw-pmc-overflow")
                {
                    throw new InvalidDataException("Invalid ETW PMC summary method.");
                }

                string capture = Path.GetFileName(path)[..^".etw-pmc.json".Length];
                if (failedAnalyses.Contains(capture))
                {
                    continue;
                }

                string recordPath = Path.Combine(directory, capture + ".results.json");
                pathGuard?.Invoke(recordPath);
                using JsonDocument record = await ReadAsync(recordPath, ct);
                JsonElement captured = record.RootElement;
                if (Str(captured, "backend") != "etw" || Str(captured, "mode") != "counters"
                                                      || Str(captured, "status") != "complete")
                {
                    continue;
                }

                string configuration = Path.GetFullPath(Path.Combine(directory,
                    Str(captured, "counterConfiguration") ??
                    throw new InvalidDataException("Missing PMC configuration.")));
                if (!configuration.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    throw new InvalidDataException("PMC configuration is outside its capture directory.");
                }

                if (Num(summary, "targetProcessId") != Num(captured, "targetProcessId")
                    || Time(summary, "targetStartedAt") != Time(captured, "targetStartedAt")
                    || Time(summary, "targetFinishedAt") != Time(captured, "targetFinishedAt"))
                {
                    throw new InvalidDataException("PMC target attribution does not match the capture.");
                }

                string hash = await GuardedHashAsync(configuration);
                if (hash != Str(captured, "counterConfigurationSha256") || hash != Str(summary, "configurationSha256"))
                {
                    throw new InvalidDataException("PMC configuration digest mismatch.");
                }

                using JsonDocument config = await ReadAsync(configuration, ct);
                AddArtifact(run, capture, "pmc-configuration", configuration, hash);
                AddArtifact(run, capture, "etw-pmc-summary", path, await GuardedHashAsync(path));
                foreach (JsonElement counter in summary.GetProperty("counters").EnumerateArray())
                {
                    string name = Str(counter, "name") ?? throw new InvalidDataException("Missing PMC source name.");
                    JsonElement[] sources =
                    [
                        .. config.RootElement.GetProperty("sources").EnumerateArray().Where(c =>
                            Str(c, "name") == name && Num(c, "sourceId") == Num(counter, "sourceId")
                                                   && Num(c, "interval") == Num(counter, "interval") &&
                                                   Str(c, "role") == Str(counter, "role"))
                    ];
                    if (sources.Length != 1)
                    {
                        throw new InvalidDataException("PMC summary source does not match capture configuration.");
                    }

                    string method = "etw-pmc-overflow; source=" + Num(counter, "sourceId")
                                                                + "; interval=" + Num(counter, "interval");
                    string? variant = capture.StartsWith("counters_", StringComparison.Ordinal)
                        ? capture["counters_".Length..]
                        : capture;

                    void Measurement(string metric, string unit, double value) => run.Measurements.Add(new(
                        run.Run.Id, capture, metric, unit, value, variant,
                        run.ProfileInputs.GetValueOrDefault(capture).Scenario,
                        "traces/normalized/" + Path.GetFileName(path), method, 0,
                        run.ProfileInputs.GetValueOrDefault(capture).Workload, null));

                    double samples = Num(counter, "samples") ??
                                     throw new InvalidDataException("Missing PMC sample count.");
                    double interval = Num(counter, "interval") ??
                                      throw new InvalidDataException("Missing PMC interval.");
                    if (samples < 0 || samples != Math.Truncate(samples) || interval < 4096)
                    {
                        throw new InvalidDataException("Invalid PMC sample count or interval.");
                    }

                    Measurement("pmc_samples:" + name, "samples", samples);
                    if (Num(counter, "estimatedEvents") is { } estimate)
                    {
                        if (Str(counter, "status") != "complete" || estimate <= 0 || estimate != samples * interval)
                        {
                            throw new InvalidDataException("PMC estimate does not match its samples and interval.");
                        }

                        Measurement(Str(counter, "role") == "memory-stalls"
                            ? "memory_stalls:" + name
                            : "pmc_estimated_events:" + name, "estimated events", estimate);
                    }
                }
            }

            foreach (string? path in Directory.GetFiles(normalized, "*.etw.json").Order(StringComparer.Ordinal))
            {
                pathGuard?.Invoke(path);
                using JsonDocument doc = await ReadAsync(path, ct);
                JsonElement root = doc.RootElement;
                Version(root, path, 1);
                if (Str(root, "backend") != "etw")
                {
                    throw new InvalidDataException($"{path}: expected an ETW summary.");
                }

                string capture = Path.GetFileName(path)[..^".etw.json".Length];
                // CPU and scheduler captures are separate passes. Never pool their
                // ETW samples as if they were repeated measurements of one mode.
                string captureVariant = capture.StartsWith("scheduler_", StringComparison.Ordinal)
                    ? capture["scheduler_".Length..] + ".scheduler"
                    : capture.StartsWith("capture_", StringComparison.Ordinal)
                        ? capture["capture_".Length..] + ".cpu"
                        : capture;
                AddArtifact(run, capture, "etw-summary", path, await HashFileAsync(path, ct));
                foreach ((string? field, string? unit) in new[]
                         {
                             ("targetCpuSamples", "samples"), ("targetContextSwitchesIn", "events"),
                             ("targetContextSwitchesOut", "events"), ("targetReadyEvents", "events"),
                             ("readyLatencySamples", "intervals"),
                             ("readyLatencySumMilliseconds", "ms"),
                             ("scheduledRunningMilliseconds", "ms")
                         })
                {
                    if (Num(root, field) is { } value)
                    {
                        run.Measurements.Add(new(run.Run.Id, capture, field, unit, value,
                            captureVariant, run.ProfileInputs.GetValueOrDefault(capture).Scenario,
                            "traces/normalized/" + Path.GetFileName(path),
                            Str(root, "measurementMethod") ??
                            ("ETW tracerpt target PID/time window " + (Str(root, "attribution") ?? "unknown")),
                            0, run.ProfileInputs.GetValueOrDefault(capture).Workload, null));
                    }
                }

                double? latencyCount = Num(root, "readyLatencySamples");
                double? latencySum = Num(root, "readyLatencySumMilliseconds");
                if (latencyCount is > 0 && latencySum is >= 0)
                {
                    run.Measurements.Add(new(run.Run.Id, capture, "readyLatencyMeanMilliseconds",
                        "ms", latencySum.Value / latencyCount.Value, captureVariant,
                        run.ProfileInputs.GetValueOrDefault(capture).Scenario,
                        "traces/normalized/" + Path.GetFileName(path),
                        Str(root, "measurementMethod") ??
                        "ETW derived ready-to-running latency; target PID/time window", 0,
                        run.ProfileInputs.GetValueOrDefault(capture).Workload, null));
                }
            }
        }
    }
}