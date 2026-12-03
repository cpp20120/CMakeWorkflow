using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;
using System.Globalization;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Binary.Capnp;
using System.Security.Cryptography;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

public static class FuzzRunCampaign
{
    public static async Task<int> RunAsync(FuzzRunOptions options, CancellationToken ct,
        Action<string>? onRunDirectory = null, Action<string>? pathGuard = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!System.Text.RegularExpressions.Regex.IsMatch(options.Layer, "^[a-z][a-z0-9_]*$"))
        {
            throw new ArgumentException("--layer must be a DagFlow fuzz layer name.");
        }

        if (options.DurationSeconds is < 1 or > 86400 || options.InputTimeoutSeconds is < 1 or > 3600
                                                      || options.MaxLength is < 1 or > 1048576)
        {
            throw new ArgumentException("Fuzz duration, input timeout and max length must be positive and bounded.");
        }

        string buildDirectory = Path.GetFullPath(options.BuildDirectory);
        string targetName = "dagflow_fuzz_" + options.Layer;
        ObservedBuildContext observed = await CMakeInspection.InspectAsync(buildDirectory, ct);
        if (!observed.HasCodeModel || observed.SourceDirectory is null)
        {
            throw new InvalidOperationException("Fuzz run requires a configured CMake File API build tree.");
        }

        string backend = CacheValue(buildDirectory, "DAGFLOW_FUZZ_BACKEND")
                      ?? throw new InvalidOperationException("Build tree has no DAGFLOW_FUZZ_BACKEND cache entry.");
        if (backend is not ("libfuzzer" or "aflpp" or "honggfuzz"))
        {
            throw new InvalidOperationException($"Unsupported configured fuzz backend: {backend}");
        }

        if (options.Backend is not null && options.Backend != backend)
        {
            throw new InvalidOperationException(
                $"Requested backend {options.Backend} disagrees with configured {backend}.");
        }

        pathGuard?.Invoke(observed.SourceDirectory);
        CMakeTargetRef target = CMakeInspection.Resolve(new RequestedBuildContext(buildDirectory, options.Configuration),
            observed, targetName);
        _ = CMakeInspection.RequireTarget(observed, target, executableOnly: true);
        using BuildTreeOwnership ownership = await BuildTreeOwnership.AcquireAsync([buildDirectory], ct);
        CMakeBuildCommand build = await CMakeBuildCommand.CreateAsync(target, ct);
        string run = Path.Combine(Path.GetFullPath(options.ResultsDirectory),
            DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.CurrentCulture) + "-" + Guid.NewGuid().ToString("N"));
        pathGuard?.Invoke(run);
        string corpus = Path.Combine(run, "corpus");
        string artifacts = Path.Combine(run, "artifacts");
        string nativeRoot = Path.Combine(run, CampaignTerminalEvidence.DirectoryName);
        pathGuard?.Invoke(nativeRoot);
        ArtifactStoreFiles.RequireUnredirected(nativeRoot);
        _ = Directory.CreateDirectory(nativeRoot);
        DurableByteWriter.SyncDeploymentDirectory(run);
        DurableByteWriter.SyncDeploymentDirectory(Path.GetDirectoryName(run)!);
        string sourceCorpus = options.CorpusDirectory is null
            ? Path.Combine(observed.SourceDirectory, "fuzz", "corpus", options.Layer)
            : Path.GetFullPath(options.CorpusDirectory);
        pathGuard?.Invoke(sourceCorpus);
        FuzzDefinition definition = new(buildDirectory, observed.SourceDirectory, options.Layer, backend, options.Backend,
            sourceCorpus, options.CorpusDirectory is not null, options.Configuration, targetName,
            options.DurationSeconds, options.InputTimeoutSeconds, options.MaxLength, options.ReplayOnly);
        Storage.Documents.DocumentDescriptor admitted = await FuzzRunDocuments.PublishDefinitionAsync(run, definition, pathGuard, ct);
        CampaignTrialEvidence trials = CampaignTrialEvidence.Begin(run, "fuzz", "report.json",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["definitionDocumentId"] = admitted.Id.Value,
                ["definitionBlobId"] = admitted.Blob.Value
            }, pathGuard);
        CommandResult buildResult = await trials.RunAsync(observed.CMakeExecutable ?? "cmake",
            build.Arguments, build.WorkingDirectory, TimeSpan.FromMinutes(20), null, ct);
        RequireSuccess(buildResult, "CMake build");
        BuiltArtifact artifact = await CMakeFileApi.ResolveExecutableAsync(target, ct);
        string executable = artifact.ExecutablePath;
        pathGuard?.Invoke(executable);
        string executableHash = await CommandExecution.Sha256Async(executable, ct);
        _ = Directory.CreateDirectory(corpus);
        _ = Directory.CreateDirectory(artifacts);
        await File.WriteAllTextAsync(Path.Combine(run, "build.log"), buildResult.Output, ct);
        CopyInputs(sourceCorpus, corpus);
        if (options.CorpusDirectory is null)
        {
            pathGuard?.Invoke(Path.Combine(buildDirectory, targetName + "-corpus"));
            CopyInputs(Path.Combine(buildDirectory, targetName + "-corpus"), corpus);
        }

        if (Directory.GetFiles(corpus).Length == 0)
        {
            throw new InvalidOperationException("Fuzz corpus is empty; supply --corpus or initialize seeds.");
        }

        Dictionary<string, string> baseline = await InventoryAsync(corpus, ct);
        _ = await WriteInventoryAsync(Path.Combine(run, "initial-corpus.json"), baseline, ct);
        FuzzRunReport report = new()
        {
            DefinitionDocumentId = admitted.Id.Value,
            DefinitionBlobId = admitted.Blob.Value,
            SchemaVersion = 1,
            Layer = options.Layer,
            Backend = backend,
            BuildDirectory = buildDirectory,
            Target = targetName,
            Executable = executable,
            ExecutableSha256 = executableHash,
            SourceCorpus = sourceCorpus,
            StartedAt = DateTimeOffset.UtcNow,
            InitialInputs = baseline.Count,
            ReplayOnly = options.ReplayOnly,
            DurationSeconds = options.DurationSeconds,
            InputTimeoutSeconds = options.InputTimeoutSeconds,
            MaxLength = options.MaxLength,
            BuildArguments = [.. build.Arguments]
        };
        onRunDirectory?.Invoke(run);
        Console.WriteLine($"Fuzz run: {run}");
        try
        {
            string[] inputs = [.. Directory.GetFiles(corpus).Order(StringComparer.Ordinal)];
            if (backend == "libfuzzer")
            {
                foreach (string? input in inputs)
                {
                    ct.ThrowIfCancellationRequested();
                    CommandResult result = await trials.RunAsync(executable,
                        [
                            input, "-runs=1", $"-timeout={options.InputTimeoutSeconds}",
                            $"-artifact_prefix={artifacts}{Path.DirectorySeparatorChar}"
                        ],
                        run, TimeSpan.FromSeconds(options.InputTimeoutSeconds + 30), null, ct);
                    report.ReplayedInputs++;
                    if (result.ExitCode != 0 || result.TimedOut)
                    {
                        await File.WriteAllTextAsync(Path.Combine(run, "replay-failure.log"), result.Output, ct);
                        if (IsInfrastructureFailure(result.Output))
                        {
                            report.InfrastructureError = true;
                            report.Error = "LeakSanitizer cannot run in this environment; see replay-failure.log.";
                        }
                        else
                        {
                            report.FailedInputs.Add(Path.GetFileName(input));
                        }

                        break;
                    }
                }
            }
            else if (backend == "aflpp")
            {
                string map = Path.Combine(run, "replay-map");
                foreach (string? input in inputs)
                {
                    ct.ThrowIfCancellationRequested();
                    CommandResult result = await trials.RunAsync("afl-showmap",
                        ["-q", "-o", map, "--", executable, input], run,
                        TimeSpan.FromSeconds(options.InputTimeoutSeconds + 30), null, ct);
                    report.ReplayedInputs++;
                    if (result.ExitCode != 0 || result.TimedOut)
                    {
                        report.FailedInputs.Add(Path.GetFileName(input));
                        await File.WriteAllTextAsync(Path.Combine(run, "replay-failure.log"), result.Output, ct);
                        break;
                    }
                }
            }
            else
            {
                report.ReplayMechanism = "honggfuzz-native";
                if (options.ReplayOnly)
                {
                    CommandResult result = await trials.RunAsync("honggfuzz",
                        [
                            "-P", "-i", corpus, "--workspace", Path.Combine(artifacts, "honggfuzz-replay"),
                            "--run_time", "1", "--iterations", inputs.Length.ToString(CultureInfo.CurrentCulture), "--", executable
                        ],
                        run, TimeSpan.FromSeconds(Math.Max(30, inputs.Length * options.InputTimeoutSeconds)), null, ct);
                    await File.WriteAllTextAsync(Path.Combine(run, "replay.log"), result.Output, ct);
                    report.ReplayedInputs = inputs.Length;
                    if (result.ExitCode != 0 || result.TimedOut)
                    {
                        report.FailedInputs.Add("honggfuzz-native-replay");
                    }
                }
            }

            if (report.FailedInputs.Count == 0 && !report.InfrastructureError && !options.ReplayOnly)
            {
                (string? tool, IReadOnlyList<string>? args, IReadOnlyDictionary<string, string?>? environment) = CampaignCommandLine(backend, executable, corpus,
                    artifacts, options.DurationSeconds, options.InputTimeoutSeconds, options.MaxLength);
                report.CampaignTool = tool;
                report.CampaignArguments = [.. args];
                CommandResult result = await trials.RunAsync(tool, args, run,
                    TimeSpan.FromSeconds(options.DurationSeconds + 120), environment, ct);
                await File.WriteAllTextAsync(Path.Combine(run, "campaign.log"), result.Output, ct);
                report.CampaignExitCode = result.ExitCode;
                report.CampaignTimedOut = result.TimedOut;
            }

            Dictionary<string, string> after = await InventoryAsync(corpus, ct);
            report.FinalInputs = after.Count;
            await StageIndexedCorpusAsync(run, report, after, pathGuard, ct);
            report.FinalCorpusSha256 = await WriteInventoryAsync(Path.Combine(run, "final-corpus.json"), after, ct);
            HashSet<string> known = baseline.Values.ToHashSet(StringComparer.Ordinal);
            report.NewInputs = [.. after.Where(x => !known.Contains(x.Value))
                .Select(x => x.Key).Order(StringComparer.Ordinal)];
            report.CrashArtifacts = [.. Directory.GetFiles(artifacts, "*", SearchOption.AllDirectories)
                .Where(IsCrashArtifact)
                .Select(x => Path.GetRelativePath(run, x)).Order(StringComparer.Ordinal)];
            foreach (string crashArtifact in report.CrashArtifacts)
            {
                report.ArtifactSha256[crashArtifact] = await CommandExecution.Sha256Async(
                    Path.Combine(run, crashArtifact), ct);
            }

            report.Status = report.FailedInputs.Count == 0 && !report.InfrastructureError
                                                           && (report.CampaignExitCode is null or 0)
                                                           && !report.CampaignTimedOut &&
                                                           report.CrashArtifacts.Count == 0
                ? "succeeded"
                : "failed";
        }
        catch (OperationCanceledException)
        {
            report.Status = "canceled";
            throw;
        }

#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            report.Status = "failed";
            report.Error = error.Message;
        }
#pragma warning restore CA1031

        finally
        {
            report.FinishedAt = DateTimeOffset.UtcNow;
            await PublishReportAsync(run, report, pathGuard, trials);
        }

        Console.WriteLine(
            $"{report.Status}: replayed {report.ReplayedInputs}, corpus {report.InitialInputs} -> {report.FinalInputs}, new {report.NewInputs.Count}, artifacts {report.CrashArtifacts.Count}");
        return report.Status == "succeeded" ? 0 : 1;
    }

    public static async Task<int> TriageAsync(string runDirectory, CancellationToken ct,
        Action<string>? pathGuard = null)
    {
        string run = Path.GetFullPath(runDirectory);
        FuzzRunReport report = await ReadReportAsync(run, pathGuard, ct);
        pathGuard?.Invoke(report.Executable);
        if (report.InfrastructureError)
        {
            throw new InvalidOperationException(report.Error ??
                                                "Fuzz run failed because the execution environment was unavailable.");
        }

        if (await CommandExecution.Sha256Async(report.Executable, ct) != report.ExecutableSha256)
        {
            throw new InvalidOperationException(
                "Fuzzer executable changed since the campaign; rebuild or keep the original binary.");
        }

        using FuzzCorpusPayloads.Snapshot? snapshot = report.IndexedCorpus && report.FailedInputs.Count > 0
            ? await FuzzCorpusPayloads.OpenSnapshotAsync(run, report, pathGuard, ct) : null;
        string corpus = snapshot?.DirectoryPath ?? Path.Combine(run, "corpus");
        if (report.IndexedCorpus && snapshot is null)
        {
            await FuzzCorpusPayloads.VerifyAsync(run, report, pathGuard, ct);
        }
        if (report.FailedInputs.Count > 0 && snapshot is null)
        {
            if (report.NativeEvidenceVersion is not null && report.FinalCorpusSha256 is null)
            {
                throw new InvalidDataException("Native fuzz run has no bound final corpus inventory.");
            }

            await VerifyCorpusSnapshotAsync(run, corpus, report, pathGuard, ct);
        }

        if (snapshot is not null && report.FailedInputs.Any(name => name != "honggfuzz-native-replay" &&
                (name != Path.GetFileName(name) || !File.Exists(Path.Combine(corpus, name)))))
        {
            throw new InvalidDataException("Failed fuzz input is absent from the retained corpus.");
        }
        JsonArray findings = [];
        int unreproduced = 0;
        string[] failed = [.. report.FailedInputs.Where(x => x == Path.GetFileName(x) && File.Exists(Path.Combine(corpus, x)))
            .Select(x => Path.Combine("corpus", x))];
        string[] candidates = [.. report.CrashArtifacts.Concat(failed).Distinct(StringComparer.Ordinal)];
        string logDirectory = Path.Combine(run, "triage-logs");
        _ = Directory.CreateDirectory(logDirectory);
        foreach (string? artifact in candidates)
        {
            string path = snapshot is not null && failed.Contains(artifact, StringComparer.Ordinal) &&
                !report.CrashArtifacts.Contains(artifact)
                ? Path.Combine(snapshot.DirectoryPath, Path.GetFileName(artifact)) : Path.GetFullPath(Path.Combine(run, artifact));
            pathGuard?.Invoke(path);
            if (!path.StartsWith(run + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new IOException($"Triage artifact escapes the run directory: {artifact}");
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Crash artifact is missing.", path);
            }

            ArtifactStoreFiles.RequireUnredirected(path);
            if (report.NativeEvidenceVersion is not null && report.CrashArtifacts.Contains(artifact) &&
                !report.ArtifactSha256.ContainsKey(artifact))
            {
                throw new InvalidDataException("Native fuzz crash artifact has no bound digest.");
            }

            if (report.ArtifactSha256.TryGetValue(artifact, out string? expectedArtifactHash)
                && await CommandExecution.Sha256Async(path, ct) != expectedArtifactHash)
            {
                throw new IOException($"Crash artifact changed after the campaign: {artifact}");
            }

            CommandResult result;
            bool reproduced = false;
            if (report.Backend == "libfuzzer")
            {
                result = await CommandExecution.RunAsync(report.Executable,
                    [path, "-runs=1", $"-timeout={report.InputTimeoutSeconds}"], run,
                    TimeSpan.FromSeconds(report.InputTimeoutSeconds + 30), null, ct);
                reproduced = (result.ExitCode != 0 || result.TimedOut)
                             && !IsInfrastructureFailure(result.Output);
            }
            else if (report.Backend == "aflpp")
            {
                result = await CommandExecution.RunAsync("afl-showmap",
                    ["-q", "-o", Path.Combine(run, "triage-map"), "--", report.Executable, path],
                    run, TimeSpan.FromSeconds(report.InputTimeoutSeconds + 30), null, ct);
                reproduced = result.ExitCode != 0 || result.TimedOut;
            }
            else if (report.Backend == "honggfuzz")
            {
                string single = Path.Combine(run, report.IndexedCorpus ? "triage-input-" + Guid.NewGuid().ToString("N") : "triage-input");
                string input = Path.Combine(single, Path.GetFileName(path));
                _ = Directory.CreateDirectory(single);
                try
                {
                    if (report.IndexedCorpus)
                    {
                        pathGuard?.Invoke(input);
                        ArtifactStoreFiles.RequireUnredirected(single);
                        ArtifactStoreFiles.RequireUnredirected(input);
                    }
                    File.Copy(path, input, overwrite: !report.IndexedCorpus);
                    string workspace = Path.Combine(run, "triage-honggfuzz", Guid.NewGuid().ToString("N"));
                    result = await CommandExecution.RunAsync("honggfuzz",
                        [
                            "-P", "-i", single, "--workspace", workspace, "--run_time", "1",
                            "--iterations", "1", "--", report.Executable
                        ], run,
                        TimeSpan.FromSeconds(report.InputTimeoutSeconds + 30), null, ct);
                    reproduced = Directory.Exists(workspace)
                                 && Directory.GetFiles(workspace, "*", SearchOption.AllDirectories).Any(IsCrashArtifact);
                }
                finally
                {
                    Directory.Delete(single, recursive: true);
                }
            }
            else
            {
                throw new InvalidOperationException($"Unknown fuzz backend: {report.Backend}");
            }

            if (!reproduced)
            {
                unreproduced++;
            }


            string logName = Convert.ToHexStringLower(SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(artifact)))[..16] + ".log";

            string logPath = Path.Combine(logDirectory, logName);
            await File.WriteAllTextAsync(logPath, result.Output, ct);
            findings.Add((JsonNode?)new JsonObject
            {
                ["artifact"] = artifact,
                ["sha256"] = await CommandExecution.Sha256Async(path, ct),
                ["reproduced"] = reproduced,
                ["infrastructureError"] = IsInfrastructureFailure(result.Output),
                ["exitCode"] = result.ExitCode,
                ["timedOut"] = result.TimedOut,
                ["log"] = Path.GetRelativePath(run, logPath)
            });
        }

        string output = Path.Combine(run, "triage.json");
        await File.WriteAllTextAsync(output, findings.ToJsonString(
            new JsonSerializerOptions { WriteIndented = true }) + "\n", ct);
        Console.WriteLine($"Fuzz triage: {output}");
        return unreproduced == 0 ? 0 : 1;
    }

    public static Task<int> MergeAsync(string runDirectory, string? outputDirectory, CancellationToken ct) =>
        MergeAsync(runDirectory, outputDirectory, coverage: false, ct: ct);

    public static async Task<int> MergeAsync(string runDirectory, string? outputDirectory,
        bool coverage, CancellationToken ct, Action<string>? pathGuard = null)
    {
        string run = Path.GetFullPath(runDirectory);
        FuzzRunReport report = await ReadReportAsync(run, pathGuard, ct);
        pathGuard?.Invoke(report.BuildDirectory);
        pathGuard?.Invoke(report.Executable);
        if (report.Status != "succeeded")
        {
            throw new InvalidOperationException("Only a successful fuzz run can be merged; triage failed runs first.");
        }

        using FuzzCorpusPayloads.Snapshot? snapshot = report.IndexedCorpus
            ? await FuzzCorpusPayloads.OpenSnapshotAsync(run, report, pathGuard, ct) : null;
        string source = snapshot?.DirectoryPath ?? Path.Combine(run, "corpus");
        if (snapshot is null)
        {
            await VerifyCorpusSnapshotAsync(run, source, report, pathGuard, ct);
        }
        string destination = Path.GetFullPath(outputDirectory
                                           ?? Path.Combine(report.BuildDirectory, report.Target + "-corpus"));
        pathGuard?.Invoke(destination);
        pathGuard?.Invoke(source);
        if (report.IndexedCorpus)
        {
            string relative = Path.GetRelativePath(Path.Combine(BuildTreeOwnership.CanonicalPath(run), CampaignTerminalEvidence.DirectoryName),
                BuildTreeOwnership.CanonicalPath(destination));
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new ArgumentException("Corpus merge destination cannot be inside native evidence.");
            }
        }
        using BuildTreeOwnership? ownership = outputDirectory is null
            ? await BuildTreeOwnership.AcquireAsync([report.BuildDirectory], ct)
            : null;
        _ = Directory.CreateDirectory(destination);
        HashSet<string> known = (await InventoryAsync(destination, ct)).Values.ToHashSet(StringComparer.Ordinal);
        int imported = 0;
        if (coverage)
        {
            if (report.Backend != "libfuzzer")
            {
                throw new NotSupportedException("Coverage-guided corpus merge requires libFuzzer.");
            }

            if (await CommandExecution.Sha256Async(report.Executable, ct) != report.ExecutableSha256)
            {
                throw new InvalidOperationException("Fuzzer executable changed since the campaign.");
            }

            CommandResult result = await CommandExecution.RunAsync(report.Executable,
                ["-merge=1", $"-timeout={report.InputTimeoutSeconds}", destination, source],
                run, TimeSpan.FromMinutes(30), null, ct);
            await File.WriteAllTextAsync(Path.Combine(run, "coverage-merge.log"), result.Output, ct);
            RequireSuccess(result, "libFuzzer coverage merge");
            HashSet<string> after = (await InventoryAsync(destination, ct)).Values.ToHashSet(StringComparer.Ordinal);
            imported = after.Except(known, StringComparer.Ordinal).Count();
        }
        else
        {
            foreach (string? file in Directory.GetFiles(source).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                string hash = await CommandExecution.Sha256Async(file, ct);
                if (!known.Add(hash))
                {
                    continue;
                }

                string name = Path.GetFileName(file);
                string target = Path.Combine(destination, name);
                if (File.Exists(target))
                {
                    target = Path.Combine(destination, name + "-" + hash[..12]);
                }

                if (File.Exists(target))
                {
                    throw new IOException($"Corpus destination name collision: {target}");
                }

                File.Copy(file, target);
                if (await CommandExecution.Sha256Async(target, ct) != hash)
                {
                    throw new IOException($"Corpus copy hash mismatch: {target}");
                }

                imported++;
            }
        }

        JsonObject summary = new()
        {
            ["schemaVersion"] = 1,
            ["runDirectory"] = run,
            ["destination"] = destination,
            ["imported"] = imported,
            ["mode"] = coverage ? "libfuzzer-coverage" : "sha256",
            ["totalInputs"] = Directory.GetFiles(destination).Length
        };
        string output = Path.Combine(run, "merge.json");
        await File.WriteAllTextAsync(output, summary.ToJsonString(
            new JsonSerializerOptions { WriteIndented = true }) + "\n", ct);
        Console.WriteLine($"Fuzz corpus: {imported} imported into {destination}");
        return 0;
    }

    private static (string Tool, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string?>? Environment)
        CampaignCommandLine(string backend, string executable, string corpus, string artifacts,
            int duration, int timeout, int maxLength) => backend switch
            {
                "libfuzzer" => (executable, [
                    corpus, $"-max_total_time={duration}",
            $"-timeout={timeout}", $"-max_len={maxLength}",
            $"-artifact_prefix={artifacts}{Path.DirectorySeparatorChar}"
                ], null),
                "aflpp" => ("afl-fuzz", [
                        "-i", corpus, "-o", Path.Combine(artifacts, "afl"),
                "-V", duration.ToString(CultureInfo.CurrentCulture), "-G", maxLength.ToString(CultureInfo.CurrentCulture), "--", executable
                    ],
                    new Dictionary<string, string?> { ["AFL_NO_UI"] = "1" }),
                "honggfuzz" => ("honggfuzz", [
                    "-P", "-i", corpus, "--workspace",
            Path.Combine(artifacts, "honggfuzz"), "--run_time", duration.ToString(CultureInfo.CurrentCulture),
            "--max_file_size", maxLength.ToString(CultureInfo.CurrentCulture), "--", executable
                ], null),
                _ => throw new ArgumentException($"Unknown fuzz backend: {backend}")
            };

    private static void CopyInputs(string source, string destination)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        foreach (string? file in Directory.GetFiles(source).Order(StringComparer.Ordinal))
        {
            byte[] bytes = File.ReadAllBytes(file);
            string name = Path.GetFileName(file);
            string target = Path.Combine(destination, name);
            if (File.Exists(target) && !File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
            {

                string hash = Convert.ToHexStringLower(SHA256.HashData(bytes))[..12];

                target = Path.Combine(destination, name + "-" + hash);
            }

            if (!File.Exists(target))
            {
                File.WriteAllBytes(target, bytes);
            }
        }
    }

    private static bool IsCrashArtifact(string path)
    {
        string name = Path.GetFileName(path);
        return !name.Equals("README.txt", StringComparison.OrdinalIgnoreCase) && (name.StartsWith("crash-", StringComparison.Ordinal)
               || name.StartsWith("timeout-", StringComparison.Ordinal)
               || name.StartsWith("oom-", StringComparison.Ordinal)
               || name.StartsWith("SIG", StringComparison.Ordinal)
               || Path.GetDirectoryName(path)!.Split(Path.DirectorySeparatorChar)
                   .Contains("crashes", StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsInfrastructureFailure(string output) =>
        output.Contains("LeakSanitizer has encountered a fatal error", StringComparison.Ordinal)
        && output.Contains("LeakSanitizer does not work under ptrace", StringComparison.Ordinal);

    private static async Task<Dictionary<string, string>> InventoryAsync(string directory, CancellationToken ct)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach (string file in Directory.GetFiles(directory))
        {
            ArtifactStoreFiles.RequireUnredirected(file);
            result[Path.GetFileName(file)] = await CommandExecution.Sha256Async(file, ct);
        }

        return result;
    }

    private static async Task<string> WriteInventoryAsync(string path, IReadOnlyDictionary<string, string> inventory,
        CancellationToken ct)
    {
        JsonObject items = [];
        foreach ((string? name, string? hash) in inventory.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            items[name] = hash;
        }

        ArtifactStoreFiles.RequireUnredirected(path);
        ArtifactStoreFiles.RequireUnredirected(path + ".tmp");
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(items.ToJsonString(
            new JsonSerializerOptions { WriteIndented = true }) + "\n");
        await DurableByteWriter.WriteAsync(path, bytes, ct);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    internal static async Task StageCorpusAsync(string run, FuzzRunReport report, IReadOnlyDictionary<string, string> entries,
        Action<string>? pathGuard, CancellationToken ct)
    {
        Storage.Documents.DocumentDescriptor inventory = await FuzzRunDocuments.PublishCorpusAsync(run, entries, pathGuard, ct);
        report.NativeCorpusDocumentId = inventory.Id.Value;
        report.NativeCorpusInventorySha256 = inventory.Blob.Value;
    }

    internal static async Task StageIndexedCorpusAsync(string run, FuzzRunReport report, IReadOnlyDictionary<string, string> entries,
        Action<string>? pathGuard, CancellationToken ct)
    {
        Storage.Documents.DocumentDescriptor inventory = await FuzzRunDocuments.PublishCorpusAsync(run, entries, pathGuard, ct);
        await FuzzCorpusPayloads.PublishAsync(run, inventory.Blob.Value, entries, pathGuard, ct);
        report.NativeCorpusDocumentId = inventory.Id.Value;
        report.NativeCorpusInventorySha256 = inventory.Blob.Value;
        report.IndexedCorpus = true;
    }

    internal static async Task VerifyCorpusSnapshotAsync(string run, string corpus, FuzzRunReport report,
        Action<string>? pathGuard, CancellationToken ct)
    {
        if (report.IndexedCorpus)
        {
            await FuzzCorpusPayloads.VerifyAsync(run, report, pathGuard, ct);
            return;
        }
        pathGuard?.Invoke(corpus);
        ArtifactStoreFiles.RequireUnredirected(corpus);
        IReadOnlyDictionary<string, string> expected;
        if (report.NativeCorpusDocumentId is { } id && report.NativeCorpusInventorySha256 is { } blob)
        {
            expected = await FuzzRunDocuments.ReadCorpusAsync(run, id, blob, pathGuard, ct);
        }
        else if (report.NativeCorpusInventorySha256 is { } digest)
        {
            string path = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, FuzzCorpusInventory.FinalFile);
            pathGuard?.Invoke(path);
            ArtifactStoreFiles.RequireUnredirected(path);
            if (!File.Exists(path))
            {
                throw new InvalidDataException("Fuzz run has no bound native corpus inventory.");
            }
            expected = await FuzzCorpusInventory.ReadAsync(path, digest, ct);
        }
        else
        {
            string path = Path.Combine(run, "final-corpus.json");
            pathGuard?.Invoke(path);
            ArtifactStoreFiles.RequireUnredirected(path);
            if (!File.Exists(path))
            {
                throw new IOException("Fuzz run has no final corpus SHA-256 inventory.");
            }
            byte[] bytes = await File.ReadAllBytesAsync(path, ct);
            if (report.FinalCorpusSha256 is { } legacyDigest &&
                Convert.ToHexStringLower(SHA256.HashData(bytes)) != legacyDigest)
            {
                throw new InvalidDataException("Fuzz corpus inventory differs from terminal evidence.");
            }
            using JsonDocument document = JsonDocument.Parse(bytes);
            expected = document.RootElement.EnumerateObject()
                .ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal);
        }

        Dictionary<string, string> actual = await InventoryAsync(corpus, ct);
        if (expected.Count != actual.Count || expected.Any(x => !actual.TryGetValue(x.Key, out string? hash)
                                                                || hash != x.Value))
        {
            throw new IOException("Fuzz corpus changed after the campaign; refusing to merge it.");
        }
    }

    private static string? CacheValue(string buildDirectory, string key)
    {
        string cache = Path.Combine(buildDirectory, "CMakeCache.txt");
        if (!File.Exists(cache))
        {
            return null;
        }

        foreach (string line in File.ReadLines(cache))
        {
            if (line.StartsWith(key + ":", StringComparison.Ordinal))
            {
                return line[(line.IndexOf('=', StringComparison.Ordinal) + 1)..];
            }
        }

        return null;
    }

    private static void RequireSuccess(CommandResult result, string operation)
    {
        if (result.TimedOut || result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{operation} failed: {result.Output}");
        }
    }

    internal static async Task PublishReportAsync(string run, FuzzRunReport report, Action<string>? pathGuard = null,
        CampaignTrialEvidence? trials = null)
    {
        string root = Path.Combine(run, CampaignTerminalEvidence.DirectoryName);
        string authority = Path.Combine(root, CampaignTerminalEvidence.FileName);
        string path = Path.Combine(run, "report.json");
        foreach (string item in new[] { root, authority, authority + ".tmp", path, path + ".tmp" })
        {
            pathGuard?.Invoke(item);
            ArtifactStoreFiles.RequireUnredirected(item);
        }

        if (!Directory.Exists(root) || File.Exists(authority))
        {
            throw new InvalidDataException("Fuzz publication requires a fresh native run namespace.");
        }

        if (report.IndexedCorpus)
        {
            await FuzzCorpusPayloads.VerifyAsync(run, report, pathGuard, CancellationToken.None);
        }

        report.NativeEvidenceVersion = trials is null ? 1 : 2;
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(report, FuzzJson.Default.FuzzRunReport) + "\n");
        Storage.Documents.DocumentDescriptor result = await FuzzRunDocuments.PublishResultAsync(run, report, pathGuard,
            CancellationToken.None);
        CampaignTerminalEvidence evidence = new("fuzz", "report.json",
            Convert.ToHexStringLower(SHA256.HashData(bytes)), report.StartedAt, report.FinishedAt, report.Status)
        {
            FinalCorpusInventorySha256 = report.NativeCorpusInventorySha256,
            FinalCorpusDocumentId = report.NativeCorpusDocumentId,
            IsIndexedFuzzCorpus = report.IndexedCorpus,
            ResultDocumentId = result.Id.Value,
            ResultBlobId = result.Blob.Value,
            DefinitionDocumentId = report.DefinitionDocumentId,
            DefinitionBlobId = report.DefinitionBlobId
        };
        if (trials is not null)
        {
            evidence = await trials.SealAsync(evidence);
        }
        byte[] frame = evidence.Encode();
        await DurableByteWriter.WriteAsync(path, bytes, CancellationToken.None);
        await DurableByteWriter.WriteAsync(authority, frame, CancellationToken.None);
    }

    internal static async Task<FuzzRunReport> ReadReportAsync(string run, Action<string>? pathGuard, CancellationToken ct)
    {
        string root = Path.Combine(run, CampaignTerminalEvidence.DirectoryName);
        pathGuard?.Invoke(root);
        ArtifactStoreFiles.RequireUnredirected(root);
        CampaignTerminalEvidence? evidence = null;
        if (Path.Exists(root))
        {
            string authority = Path.Combine(root, CampaignTerminalEvidence.FileName);
            pathGuard?.Invoke(authority);
            ArtifactStoreFiles.RequireUnredirected(authority);
            evidence = CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(authority, ct));
            await CampaignTrialEvidence.VerifyAsync(run, evidence, pathGuard, ct);
            if (evidence.ResultDocumentId is not null)
            {
                return await FuzzRunDocuments.ReadResultAsync(run, evidence, pathGuard, ct);
            }
        }

        string path = Path.Combine(run, "report.json");
        pathGuard?.Invoke(path);
        ArtifactStoreFiles.RequireUnredirected(path);
        byte[] bytes = await File.ReadAllBytesAsync(path, ct);
        if (evidence is not null && (evidence.Campaign != "fuzz" || evidence.Report != "report.json" ||
            evidence.ReportSha256 != Convert.ToHexStringLower(SHA256.HashData(bytes))))
        {
            throw new InvalidDataException("Fuzz report differs from native terminal evidence.");
        }

        FuzzRunReport report = JsonSerializer.Deserialize(bytes, FuzzJson.Default.FuzzRunReport)
            ?? throw new IOException("Invalid fuzz report.");
        report.NativeCorpusInventorySha256 = evidence?.FinalCorpusInventorySha256;
        return evidence is not null && (report.Status != evidence.Status || report.StartedAt != evidence.StartedAt ||
            report.FinishedAt != evidence.FinishedAt || report.SchemaVersion != 1 ||
            report.NativeEvidenceVersion != (evidence.TrialJournal is null ? 1 : 2) ||
            (report.Status == "succeeded" && report.FinalCorpusSha256 is null) ||
            (report.FinalCorpusSha256 is { } digest && (digest.Length != 64 || !digest.All(Uri.IsHexDigit))))
            ? throw new InvalidDataException("Invalid native fuzz report.")
            : evidence is null && (report.NativeEvidenceVersion is not null || report.FinalCorpusSha256 is not null)
            ? throw new InvalidDataException("Native fuzz evidence namespace is missing.")
            : report;
    }
}
