using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Core;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Profiling.Analysis;
using CMakeWorkflow.Profiling.Workflows;

namespace CMakeWorkflow.Profiling.Replay;

// Replay never profiles a CMake UTILITY wrapper. Direct run nodes and opted-in
// native harness cases are replayable only with preserved binary identity.
// The replay is instrumented evidence, not another timing sample.
public static class ProfileReplayCommand
{
    private sealed record Input(
        string SourceDirectory,
        string NodeId,
        string Executable,
        string Sha256,
        string WorkingDirectory,
        string[] Arguments,
        string? CpuSet,
        string? WorkloadRecipe);

    private static async Task<Input> LoadAsync(string directory, string nodeId,
        string? caseName, int harnessIndex, CancellationToken ct, Action<string>? pathGuard = null)
    {
        directory = Path.GetFullPath(directory);
        pathGuard?.Invoke(Path.Combine(directory, "run.json"));
        using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "run.json"), ct));
        JsonElement root = doc.RootElement;
        if (root.GetProperty("status").GetString() != "succeeded")
        {
            throw new InvalidDataException("Profile replay requires a succeeded workflow run.");
        }

        JsonElement[] matches = [.. root.GetProperty("nodes").EnumerateArray().Where(x => x.GetProperty("id").GetString() == nodeId)];
        if (matches.Length != 1 || matches[0].GetProperty("status").GetString() != "succeeded")
        {
            throw new InvalidDataException($"Node '{nodeId}' must have succeeded.");
        }

        JsonElement node = matches[0];
        if (node.TryGetProperty("actionCacheHit", out JsonElement hit) && hit.ValueKind == JsonValueKind.True)
        {
            throw new InvalidDataException("Profile replay requires an original process execution.");
        }

        if (caseName is not null)
        {
            return node.GetProperty("kind").GetString() != "invoke"
                ? throw new InvalidDataException("--case is valid only for native harness invoke nodes.")
                : await LoadHarnessCaseAsync(directory, node.GetProperty("outputs").EnumerateObject()
                    .ToDictionary(property => property.Name, property => property.Value.GetString()!, StringComparer.Ordinal),
                    nodeId, caseName, harnessIndex, pathGuard, null, ct);
        }

        if (node.GetProperty("kind").GetString() != "run")
        {
            throw new InvalidDataException(
                "A direct run node or an explicit --case is required; CMake wrappers are not profiled.");
        }

        JsonElement artifact = node.GetProperty("artifact");
        string executable = artifact.GetProperty("executable").GetString()!;
        string expected = artifact.GetProperty("sha256").GetString()!;
        string? cpuSet = null;
        if (node.TryGetProperty("executionConditions", out JsonElement conditions)
            && conditions.ValueKind == JsonValueKind.Object
            && conditions.TryGetProperty("cpuSetRequested", out JsonElement requested))
        {
            cpuSet = requested.ValueKind == JsonValueKind.String ? requested.GetString() : null;
            if (cpuSet is null)
            {
                throw new InvalidDataException("Recorded replay CPU affinity is invalid.");
            }
        }
        return await LoadDirectAsync(directory, nodeId, executable, expected,
            node.GetProperty("environmentOverrideHash").GetString(),
            node.GetProperty("workingDirectory").GetString()!,
            [.. node.GetProperty("arguments").EnumerateArray().Select(x => x.GetString()!)],
            cpuSet, pathGuard, ct);
    }

    private static async Task<Input> LoadDirectAsync(string directory, string nodeId, string executable, string expected,
        string? overrideHash, string cwd, string[] args, string? cpuSet, Action<string>? pathGuard, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(executable) || expected.Length != 64 || expected.Any(x => !Uri.IsHexDigit(x)))
        {
            throw new InvalidDataException("Run report has no verified executable identity.");
        }

        if (!string.Equals(overrideHash,
                "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Cannot replay a run with environment overrides absent from the report.");
        }

        if (cpuSet is not null && !WorkflowExecutionAdmission.ValidCpuSet(cpuSet))
        {
            throw new InvalidDataException("Recorded replay CPU affinity is invalid.");
        }

        pathGuard?.Invoke(executable);
        pathGuard?.Invoke(cwd);
        if (!Directory.Exists(cwd))
        {
            throw new DirectoryNotFoundException(cwd);
        }

        await using FileStream stream = File.OpenRead(executable);
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        return !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidOperationException(
                "Benchmark executable changed since its original run; preserve an immutable build to profile the baseline.")
            : new Input(directory, nodeId, executable, actual, cwd, args, cpuSet, null);
    }

    // The source harness writes a versioned replayCases descriptor containing
    // exact *native* argv/cwd and effective CPU affinity. The C# snapshotter
    // copies its binary while the original workflow still owns the build tree.
    private static async Task<Input> LoadHarnessCaseAsync(string directory,
        Dictionary<string, string> outputs, string nodeId, string caseName, int harnessIndex,
        Action<string>? pathGuard, NodeResult? native, CancellationToken ct)
    {
        if (harnessIndex is < 0 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(harnessIndex));
        }

        string prefix;
        if (outputs.ContainsKey("dagflow-manifest.json"))
        {
            if (harnessIndex != 0)
            {
                throw new InvalidDataException("A single harness result has index zero.");
            }

            prefix = "dagflow-";
        }
        else
        {
            prefix = $"dagflow-{harnessIndex}-";
        }

        string Resolve(string field)
        {
            if (!outputs.TryGetValue(prefix + field, out string? relative) || string.IsNullOrEmpty(relative))
            {
                throw new InvalidDataException($"Harness snapshot is missing '{prefix + field}'.");
            }

            if (Path.IsPathRooted(relative))
            {
                throw new InvalidDataException("Harness snapshot path is absolute.");
            }

            string absolute = Path.GetFullPath(Path.Combine(directory, relative));
            pathGuard?.Invoke(absolute);
            string rel = Path.GetRelativePath(directory, absolute);
            if (rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                            || Path.IsPathRooted(rel) || !File.Exists(absolute))
            {
                throw new InvalidDataException("Harness snapshot escapes its workflow run.");
            }

            string cursor = directory;
            foreach (string part in rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                cursor = Path.Combine(cursor, part);
                if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("Harness snapshot contains a linked path.");
                }
            }

            return absolute;
        }

        string manifestPath = Resolve("manifest.json");
        using JsonDocument manifest = native is null
            ? JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct))
            : await OpenBoundManifestAsync(manifestPath, ct);
        JsonElement root = manifest.RootElement;
        if (!root.TryGetProperty("replayCases", out JsonElement cases)
            || cases.ValueKind != JsonValueKind.Object
            || !cases.TryGetProperty(caseName, out JsonElement spec))
        {
            throw new InvalidDataException($"Case '{caseName}' has no native replay descriptor.");
        }

        if (!spec.TryGetProperty("schemaVersion", out JsonElement version) || version.GetInt32() != 1)
        {
            throw new InvalidDataException("Unsupported harness replay descriptor version.");
        }

        if (!spec.TryGetProperty("replayable", out JsonElement allowed) || allowed.ValueKind != JsonValueKind.True)
        {
            throw new InvalidDataException($"Case '{caseName}' cannot be safely replayed: " +
                                           (spec.TryGetProperty("reason", out JsonElement reason)
                                               ? reason.GetString()
                                               : "unknown"));
        }

        string binary = Resolve("replay-binary");
        string expected = root.GetProperty("binary_sha256").GetString()!;
        if (expected.Length != 64 || expected.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new InvalidDataException("Invalid native binary identity.");
        }

        RequireNativeArtifact(binary, expected);
        await using (FileStream stream = File.OpenRead(binary))
        {
            if (!expected.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Snapshotted benchmark binary changed since its original run.");
            }
        }

        string cwd = spec.GetProperty("workingDirectory").GetString()!;
        pathGuard?.Invoke(cwd);
        if (!Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd))
        {
            throw new DirectoryNotFoundException("Original benchmark cwd is not available: " + cwd);
        }

        string[] argv = [.. spec.GetProperty("arguments").EnumerateArray().Select(x => x.GetString()!)];
        string? cpus = spec.TryGetProperty("cpuSet", out JsonElement mask) ? mask.GetString() : null;
        if (!string.IsNullOrEmpty(cpus) && (cpus.Any(c => !char.IsAsciiDigit(c) && c is not (',' or '-'))
                                            || !OperatingSystem.IsLinux()))
        {
            throw new InvalidDataException("Recorded CPU affinity cannot be reproduced on this platform.");
        }

        string recipe = root.GetProperty("cases").GetProperty(caseName).GetRawText();
        return new Input(directory, nodeId, binary, expected, cwd, argv,
            string.IsNullOrWhiteSpace(cpus) ? null : cpus, recipe);

        async Task<JsonDocument> OpenBoundManifestAsync(string path, CancellationToken token)
        {
            await using FileStream stream = File.OpenRead(path);
            if (stream.Length is < 1 or > 16 * 1024 * 1024)
            {
                throw new InvalidDataException("Harness replay manifest exceeds the supported size.");
            }
            byte[] bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, token);
            RequireNativeArtifact(path, Convert.ToHexString(SHA256.HashData(bytes)));
            return JsonDocument.Parse(bytes.AsMemory(bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0));
        }

        void RequireNativeArtifact(string path, string hash)
        {
            if (native is not null && !native.DeclaredArtifacts.Any(item => item.Role == "output" &&
                string.Equals(item.Path, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                string.Equals(item.Sha256, hash, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("Harness replay evidence is missing from the original native report or has changed.");
            }
        }
    }

    public static async Task<int> ExecuteAsync(string[] args, CancellationToken ct,
        Action<string>? onRunDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length < 4 || args[0] != "replay")
        {
            throw new ArgumentException(
                "profile replay BASELINE_DIR CANDIDATE_DIR --node ID [--case NAME] [--harness INDEX] [--backend auto|perf|etw] [--results-dir DIR] [--timeout-seconds N]");
        }

        Dictionary<string, string> options = new(StringComparer.Ordinal);
        for (int i = 3; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || args[i] is not ("--node" or "--case" or "--harness" or "--backend"
                                         or "--results-dir" or "--timeout-seconds")
                                     || !options.TryAdd(args[i], args[i + 1]))
            {
                throw new ArgumentException($"Invalid profile replay option: {args[i]}");
            }
        }

        string nodeId = options.GetValueOrDefault("--node")
                     ?? throw new ArgumentException("profile replay requires --node ID.");
        string? caseName = options.GetValueOrDefault("--case");
        if (!int.TryParse(options.GetValueOrDefault("--harness", "0"), out int harnessIndex)
            || harnessIndex < 0 || harnessIndex > 1000 || (caseName is null && options.ContainsKey("--harness")))
        {
            throw new ArgumentException("--harness requires --case and an index from 0 to 1000.");
        }

        ProfileReplayOutcome result = await ReplayAsync(new ProfileReplayOptions(args[1], args[2], nodeId,
            caseName, harnessIndex, options.GetValueOrDefault("--backend", "auto"),
            options.GetValueOrDefault("--results-dir", "out/profiles"),
            double.TryParse(options.GetValueOrDefault("--timeout-seconds", "300"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                out double parsedSeconds)
                ? parsedSeconds
                : double.NaN), ct, onRunDirectory);
        Console.WriteLine($"Profile replay: {result.RunDirectory}");
        return 0;
    }

    /// <summary>Creates a buildless, serial durable replay graph without starting capture.</summary>
    /// <remarks>
    /// The returned document must be persisted and admitted through workflow/start.
    /// Captures are durable; the caller can run profile/analyze on the completed run directory.
    /// No automatic retry is authorized for an interrupted capture.
    /// </remarks>
    public static async Task<WorkflowDocument> PrepareWorkflowAsync(ProfileReplayOptions request,
        Action<string>? pathGuard, CancellationToken ct)
    {
        ValidatePreparation(request);
        pathGuard?.Invoke(request.BaselineDirectory);
        pathGuard?.Invoke(request.CandidateDirectory);
        pathGuard?.Invoke(request.ResultsDirectory);
        Input before = await LoadAsync(request.BaselineDirectory, request.NodeId,
            request.CaseName, request.HarnessIndex, ct, pathGuard);
        Input after = await LoadAsync(request.CandidateDirectory, request.NodeId,
            request.CaseName, request.HarnessIndex, ct, pathGuard);
        return BuildReplay(request, before, after);
    }

    internal static async Task<WorkflowDocument> PrepareNativeWorkflowAsync(ProfileReplayOptions request,
        NativeExecutionReport baseline, NativeExecutionReport candidate, Action<string> pathGuard, CancellationToken ct)
    {
        ValidatePreparation(request);
        Input before = await LoadNativeAsync(baseline, request, pathGuard, ct);
        Input after = await LoadNativeAsync(candidate, request, pathGuard, ct);
        return BuildReplay(request, before, after);
    }

    private static Task<Input> LoadNativeAsync(NativeExecutionReport terminal, ProfileReplayOptions request,
        Action<string> pathGuard, CancellationToken ct)
    {
        NodeResult? candidate = terminal.Report.Nodes.SingleOrDefault(n => n.Id == request.NodeId);
        NodeResult node = terminal.Report.Status == "succeeded" && candidate is { Status: "succeeded" } &&
            candidate.ActionCacheHit != true
            ? candidate
            : throw new InvalidDataException("Native profile replay requires a succeeded original process.");

        return (request.CaseName, node.Kind, node.Artifact) switch
        {
            ({ } name, "invoke", _) => LoadHarnessCaseAsync(terminal.RunDirectory, node.Outputs, node.Id, name,
                request.HarnessIndex, pathGuard, node, ct),
            (null, "run", { } artifact) => LoadDirectAsync(terminal.RunDirectory, node.Id, artifact.Executable,
                artifact.Sha256, node.EnvironmentOverrideHash, node.WorkingDirectory, [.. node.Arguments],
                node.ExecutionConditions.GetValueOrDefault("cpuSetRequested"), pathGuard, ct),
            _ => throw new InvalidDataException("Replay requires a direct run or a verified native harness case.")
        };
    }

    private static void ValidatePreparation(ProfileReplayOptions request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.NodeId) || request.HarnessIndex is < 0 or > 1000 ||
            (request.CaseName is null && request.HarnessIndex != 0) ||
            !double.IsFinite(request.TimeoutSeconds) || request.TimeoutSeconds is <= 0 or > 86400 ||
            request.Backend is not ("auto" or "perf" or "etw" or "instruments"))
        {
            throw new ArgumentException("Invalid replay request.");
        }
    }

    private static WorkflowDocument BuildReplay(ProfileReplayOptions request, Input before, Input after)
    {
        if (!before.Arguments.SequenceEqual(after.Arguments, StringComparer.Ordinal) ||
            !string.Equals(before.WorkloadRecipe, after.WorkloadRecipe, StringComparison.Ordinal) ||
            !string.Equals(before.CpuSet, after.CpuSet, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Replay inputs differ in argv, workload recipe or CPU affinity.");
        }

        if (string.Equals(before.Executable, after.Executable,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Replay requires independently preserved baseline and candidate binaries.");
        }

        string[] modes = OperatingSystem.IsLinux() ? ["counters", "cpu", "scheduler"]
            : OperatingSystem.IsWindows() ? ["cpu", "scheduler"] : ["cpu"];
        List<WorkflowNode> nodes = [];
        string? previous = null;
        foreach (string mode in modes)
        {
            foreach ((string label, Input item) in new[] { ("before", before), ("after", after) })
            {
                string id = $"{(mode == "counters" ? "counters" : mode == "scheduler" ? "scheduler" : "capture")}_{label}";
                nodes.Add(new WorkflowNode
                {
                    Id = id,
                    Kind = "profile_snapshot",
                    SnapshotExecutable = item.Executable,
                    SnapshotSha256 = item.Sha256,
                    WorkingDirectory = item.WorkingDirectory,
                    Arguments = [.. item.Arguments],
                    DependsOn = previous is null ? [] : [previous],
                    Exclusive = true,
                    Resources = ["measurement-host"],
                    TimeoutSeconds = request.TimeoutSeconds + 180,
                    Constraints = item.CpuSet is null ? null : new WorkflowExecutionConstraints { CpuSet = item.CpuSet },
                    Options = new Dictionary<string, string>
                    {
                        ["backend"] = request.Backend,
                        ["mode"] = mode,
                        ["captureTimeoutSeconds"] = request.TimeoutSeconds.ToString(
                            System.Globalization.CultureInfo.InvariantCulture)
                    }
                });
                previous = id;
            }
        }

        return new WorkflowDocument { SchemaVersion = 2, Contexts = [], Nodes = nodes };
    }

    // Typed application entry: validation/replay are shared by the CLI adapter
    // and Host RPC. The optional guard restricts all executable evidence paths.
    public static async Task<ProfileReplayOutcome> ReplayAsync(ProfileReplayOptions request,
        CancellationToken ct, Action<string>? onRunDirectory = null, Action<string>? pathGuard = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.NodeId) || request.HarnessIndex is < 0 or > 1000
                                                      || (request.CaseName is null && request.HarnessIndex != 0))
        {
            throw new ArgumentException("Invalid profile replay node, case or harness index.");
        }

        if (!double.IsFinite(request.TimeoutSeconds) || request.TimeoutSeconds is <= 0 or > 86400)
        {
            throw new ArgumentException("--timeout-seconds must be in (0, 86400].");
        }

        if (request.Backend is not ("auto" or "perf" or "etw" or "instruments"))
        {
            throw new ArgumentException("Invalid profiling backend.");
        }

        pathGuard?.Invoke(request.BaselineDirectory);
        pathGuard?.Invoke(request.CandidateDirectory);
        pathGuard?.Invoke(request.ResultsDirectory);
        Input before = await LoadAsync(request.BaselineDirectory, request.NodeId,
            request.CaseName, request.HarnessIndex, ct, pathGuard);
        Input after = await LoadAsync(request.CandidateDirectory, request.NodeId,
            request.CaseName, request.HarnessIndex, ct, pathGuard);
        if (!before.Arguments.SequenceEqual(after.Arguments, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "Baseline and candidate argv differ; automatic replay requires the identical workload.");
        }

        if (!string.Equals(before.WorkloadRecipe, after.WorkloadRecipe, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Baseline and candidate harness case recipes differ.");
        }

        if (!string.Equals(before.CpuSet, after.CpuSet, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Baseline and candidate CPU affinity differ.");
        }

        if (string.Equals(before.Executable, after.Executable,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Baseline/candidate reference the same mutable executable path; use independently preserved builds.");
        }

        string backend = request.Backend;
        double duration = request.TimeoutSeconds;
        string destination = Path.GetFullPath(request.ResultsDirectory);
        string output = Path.Combine(destination, "profile-replay-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.CurrentCulture)
                                                                 + "-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(output);
        onRunDirectory?.Invoke(output);
        JsonObject metadata = new()
        {
            ["schemaVersion"] = 1,
            ["nodeId"] = request.NodeId,
            ["case"] = request.CaseName,
            ["harnessIndex"] = request.HarnessIndex,
            ["cpuSet"] = before.CpuSet,
            ["sourceBaseline"] = before.SourceDirectory,
            ["sourceCandidate"] = after.SourceDirectory,
            ["baselineExecutableSha256"] = before.Sha256,
            ["candidateExecutableSha256"] = after.Sha256,
            ["semantics"] =
                "Independent, instrumented replays of verified original run argv; not additional uninstrumented timing samples."
        };
        await File.WriteAllTextAsync(Path.Combine(output, "replay.json"), metadata.ToJsonString() + "\n", ct);
        ProfileWorkflowExecutor executor = new();
        string[] modes = OperatingSystem.IsLinux() ? ["counters", "cpu", "scheduler"]
            : OperatingSystem.IsWindows() ? ["cpu", "scheduler"] : ["cpu"];
        foreach (string? mode in modes)
        {
            foreach ((string? label, Input? item) in new[] { ("before", before), ("after", after) })
            {
                // Check binary identity again immediately before each pass;
                // externally mutated build trees are never silently accepted.
                await using (FileStream stream = File.OpenRead(item.Executable))
                {
                    if (!string.Equals(item.Sha256, Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)),
                        StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Executable changed during profiling replay.");
                    }
                }

                string name = $"{(mode == "counters" ? "counters" : mode == "scheduler" ? "scheduler" : "capture")}_{label}";
                Dictionary<string, string> affinity = WorkflowExecutionAdmission.Require(item.CpuSet is null
                    ? null
                    : new WorkflowExecutionConstraints { CpuSet = item.CpuSet });
                WorkflowOperationResult result = await executor.ExecuteAsync(new WorkflowOperationRequest(
                    "profile", item.Executable, item.Arguments, item.WorkingDirectory,
                    new Dictionary<string, string>(), new Dictionary<string, string>
                    {
                        ["backend"] = backend,
                        ["mode"] = mode,
                        ["captureTimeoutSeconds"] = duration.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    },
                    output, name, CpuSet: item.CpuSet,
                    CpuAffinityLauncher: affinity.GetValueOrDefault("cpuAffinityLauncher")), ct);
                if (result.ExitCode != 0)
                {
                    throw new InvalidOperationException($"Profile replay {name} failed with exit code {result.ExitCode}.");
                }
            }
        }

        _ = await ProfileAnalyzer.AnalyzeAsync(output, ct, emitResultPath: false);
        return new ProfileReplayOutcome(1, output, Path.Combine(output, "analysis.json"));
    }
}
