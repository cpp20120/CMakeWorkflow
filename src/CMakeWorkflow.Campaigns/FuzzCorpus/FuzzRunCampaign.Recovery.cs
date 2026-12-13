using System.Globalization;
using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

public static partial class FuzzRunCampaign
{
    private const string InitialReference = "initial-corpus";

    private sealed record BuildAdmission(
        CMakeBuildCommand Command,
        string CMake,
        string Executable,
        string Inputs,
        string CacheSha);

    public static async Task<int> RunAsync(FuzzRunOptions options, CancellationToken ct,
        Action<string>? onRunDirectory = null, Action<string>? pathGuard = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!System.Text.RegularExpressions.Regex.IsMatch(options.Layer, "^[a-z][a-z0-9_]*$") ||
            options.DurationSeconds is < 1 or > 86400 || options.InputTimeoutSeconds is < 1 or > 3600 ||
            options.MaxLength is < 1 or > 1048576)
        {
            throw new ArgumentException("Invalid fuzz layer or campaign budgets.", nameof(options));
        }

        string build = CampaignRecovery.Guard(Path.GetFullPath(options.BuildDirectory), pathGuard);
        using BuildTreeOwnership ownership = await BuildTreeOwnership.AcquireAsync([build], ct);
        ObservedBuildContext context = await CMakeInspection.InspectAsync(build, ct, pathGuard);
        string source = context.SourceDirectory ??
                        throw new InvalidDataException("A configured CMake File API build tree is required.");
        string backend = CacheValue(build, "DAGFLOW_FUZZ_BACKEND") ?? "";
        string corpus = options.CorpusDirectory is null
            ? Path.Combine(source, "fuzz", "corpus", options.Layer)
            : Path.GetFullPath(options.CorpusDirectory);
        FuzzDefinition definition = new(build, source, options.Layer, backend, options.Backend,
            corpus, options.CorpusDirectory is not null, options.Configuration, "dagflow_fuzz_" + options.Layer,
            options.DurationSeconds, options.InputTimeoutSeconds, options.MaxLength, options.ReplayOnly);
        string run = Path.Combine(Path.GetFullPath(options.ResultsDirectory),
            DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture) + "-" +
            Guid.NewGuid().ToString("N"));
        BuildAdmission prepared = await PrepareAsync(run, definition, context, pathGuard, ct);
        byte[] frame = definition.Encode();
        _ = CampaignRecovery.Guard(run, pathGuard);
        using FileStream lease = CampaignRecovery.OpenLease(run, pathGuard, create: true);
        DurableByteWriter.SyncDeploymentDirectory(run);
        DurableByteWriter.SyncDeploymentDirectory(Path.GetDirectoryName(run)!);
        DocumentDescriptor admitted = await CampaignEvidenceDocuments.PublishAsync(FuzzRunDocuments.StorePath(run),
            frame, DocumentCodec.FuzzDefinitionCapnp, "definition", pathGuard, ct);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        CampaignTrialEvidence trial = CampaignTrialEvidence.Begin(run, "fuzz", "report.json",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["kind"] = "fuzz",
                ["recoveryVersion"] = "1",
                ["startedUtc"] = started.ToString("O", CultureInfo.InvariantCulture),
                ["definitionDocumentId"] = admitted.Id.Value,
                ["definitionBlobId"] = admitted.Blob.Value,
                ["inputs"] = prepared.Inputs,
                ["buildCache"] = prepared.CacheSha,
                ["executable"] = prepared.Executable
            }, pathGuard);
        await CampaignRecovery.ActivateAsync(run, trial.Id, pathGuard, ct);
        onRunDirectory?.Invoke(run);
        Console.WriteLine($"Fuzz run: {run}");
        Console.WriteLine($"Campaign trial: {trial.Id}");
        await RecoveryFaults.HitAsync("campaign-after-admission", null, ct);
        return await ExecuteAsync(run, definition, prepared, trial, [], admitted.Id.Value, admitted.Blob.Value,
            started, pathGuard, ct);
    }

    internal static async Task ContinueAsync(string run, FuzzDefinition definition,
        CampaignTrialEvidence.Snapshot existing,
        Action<string>? guard, CancellationToken ct)
    {
        _ = CampaignRecovery.Guard(definition.BuildDirectory, guard);
        using BuildTreeOwnership ownership = await BuildTreeOwnership.AcquireAsync([definition.BuildDirectory], ct);
        ObservedBuildContext context = await CMakeInspection.InspectAsync(definition.BuildDirectory, ct, guard);
        BuildAdmission prepared = await PrepareAsync(run, definition, context, guard, ct);
        if (existing.Admission["inputs"] != prepared.Inputs ||
            existing.Admission["executable"] != prepared.Executable ||
            (existing.Commands.Count == 0 && existing.Admission["buildCache"] != prepared.CacheSha))
        {
            throw new InvalidDataException("Fuzz execution inputs differ from admission.");
        }

        _ = await ExecuteAsync(run, definition, prepared, existing.Reopen(guard), existing.Commands,
            existing.Admission["definitionDocumentId"]!, existing.Admission["definitionBlobId"]!, existing.Started,
            guard, ct);
    }

    private static async Task<BuildAdmission> PrepareAsync(string run, FuzzDefinition definition,
        ObservedBuildContext context,
        Action<string>? guard, CancellationToken ct)
    {
        string build = definition.BuildDirectory;
        string source = CampaignRecovery.Guard(definition.SourceDirectory, guard);
        string seeds = CampaignRecovery.Guard(definition.SourceCorpus, guard);
        if (!context.HasCodeModel || context.SourceDirectory != source ||
            CacheValue(build, "DAGFLOW_FUZZ_BACKEND") != definition.Backend ||
            (definition.RequestedBackend is { } requested && requested != definition.Backend))
        {
            throw new InvalidDataException("Fuzz source or backend differs from its configured CMake build tree.");
        }

        CMakeTargetRef target =
            CMakeInspection.Resolve(new(build, definition.Configuration), context, definition.Target);
        string executable = CMakeInspection.RequireTarget(context, target, executableOnly: true).Executable ??
                            throw new InvalidDataException(
                                "The selected fuzz target has no unambiguous executable path.");
        _ = CampaignRecovery.Guard(executable, guard);
        CMakeBuildCommand command = await CMakeBuildCommand.CreateAsync(target, ct);
        string cmake = context.CMakeExecutable ?? "cmake";
        List<string> tools = [cmake];
        foreach (string key in new[] { "CMAKE_C_COMPILER", "CMAKE_CXX_COMPILER", "CMAKE_MAKE_PROGRAM" })
        {
            if (CacheValue(build, key) is { Length: > 0 } tool && File.Exists(tool))
            {
                tools.Add(tool);
            }
        }

        if (definition.Backend == "aflpp")
        {
            tools.Add("afl-showmap");
            if (!definition.ReplayOnly)
            {
                tools.Add("afl-fuzz");
            }
        }
        else if (definition.Backend == "honggfuzz")
        {
            tools.Add("honggfuzz");
        }

        string cache = CampaignRecovery.Guard(Path.Combine(build, "CMakeCache.txt"), guard);
        HashSet<string> excluded = new(StringComparer.Ordinal) { build, run, Path.Combine(source, ".git") };
        // The results parent is often inside the source tree. Its sibling runs are independent inputs.
        string results = Path.GetDirectoryName(run)!;
        if (results != source && !seeds.StartsWith(results + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            _ = excluded.Add(results);
        }

        string inputs = await CampaignRecoveryInputs.FingerprintAsync(build, tools, [source, seeds],
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["argv"] = OrderedCommandJournal.HashFields(command.Arguments.Select((value, index) =>
                    new KeyValuePair<string, string?>(index.ToString(CultureInfo.InvariantCulture), value))),
                ["executable"] = executable
            }, guard, ct, excluded);
        return new(command, cmake, executable, inputs, await CommandExecution.Sha256Async(cache, ct));
    }

    private static async Task<int> ExecuteAsync(string run, FuzzDefinition definition, BuildAdmission build,
        CampaignTrialEvidence trial, IReadOnlyList<OrderedCommandJournal.Entry> retained, string definitionId,
        string definitionBlob, DateTimeOffset started, Action<string>? guard, CancellationToken ct)
    {
        string executable = build.Executable;
        string corpus = CampaignRecovery.Guard(Path.Combine(run, "corpus"), guard);
        string artifacts = CampaignRecovery.Guard(Path.Combine(run, "artifacts"), guard);
        string initial = CampaignRecovery.Guard(Path.Combine(trial.DirectoryPath, "initial-corpus"), guard);
        string staging = CampaignRecovery.Guard(Path.Combine(trial.DirectoryPath, "seed-staging"), guard);
        _ = Directory.CreateDirectory(staging);
        CommandResult built = await trial.RunObservedAsync(build.CMake, build.Command.Arguments,
            build.Command.WorkingDirectory,
            TimeSpan.FromMinutes(20), null, CaptureInitialAsync, ct, executable);
        await WriteLogAsync("build.log", built.Output, ct);
        FuzzRunReport report = new()
        {
            DefinitionDocumentId = definitionId,
            DefinitionBlobId = definitionBlob,
            SchemaVersion = 1,
            Layer = definition.Layer,
            Backend = definition.Backend,
            BuildDirectory = definition.BuildDirectory,
            Target = definition.Target,
            Executable = executable,
            SourceCorpus = definition.SourceCorpus,
            StartedAt = started,
            ReplayOnly = definition.ReplayOnly,
            DurationSeconds = definition.DurationSeconds,
            InputTimeoutSeconds = definition.InputTimeoutSeconds,
            MaxLength = definition.MaxLength,
            BuildArguments = [.. build.Command.Arguments]
        };
        if (built.ExitCode != 0 || built.TimedOut)
        {
            report.Status = "failed";
            report.Error = "CMake build failed: " + built.Output;
            trial.RequireConsumed();
            await FinishAsync();
            return 1;
        }

        report.ExecutableSha256 = await CommandExecution.Sha256Async(executable, ct);
        DocumentDescriptor admitted = await RequireInventoryAsync(run, InitialReference, guard, ct);
        if (retained.Count > 0 && retained[0].Outcome is { } buildOutcome &&
            (admitted.Blob.Value != buildOutcome.ObservedOutput ||
             report.ExecutableSha256 != buildOutcome.OutputSha256))
        {
            throw new InvalidDataException("Initial corpus or executable differs from the committed build outcome.");
        }

        IReadOnlyDictionary<string, string> baseline = await FuzzRunDocuments.ReadCorpusAsync(run, admitted.Id.Value,
            admitted.Blob.Value, guard, ct, InitialReference);
        RequireSame(baseline, await InventoryAsync(initial, ct, guard), "Retained initial corpus");
        if (baseline.Count == 0)
        {
            report.Status = "failed";
            report.Error = "Fuzz corpus is empty; supply --corpus or initialize seeds.";
            trial.RequireConsumed();
            await FinishAsync();
            return 1;
        }

        report.InitialInputs = baseline.Count;
        _ = Directory.CreateDirectory(corpus);
        _ = Directory.CreateDirectory(artifacts);
        if (retained.Count <= 1)
        {
            foreach ((string name, string seedDigest) in baseline)
            {
                await CopySeedAsync(Path.Combine(initial, name), Path.Combine(corpus, name), seedDigest, staging, guard,
                    ct);
                await RecoveryFaults.HitAsync("fuzz-during-initialization", name, ct);
            }

            RequireSame(baseline, await InventoryAsync(corpus, ct, guard), "Initialized working corpus");
            if ((await CrashInventoryAsync(run, artifacts, guard, ct)).Count != 0)
            {
                throw new InvalidDataException("Unexpected crash files before fuzz dispatch.");
            }
        }
        else
        {
            await VerifyObservationAsync(run, retained[^1], guard, ct);
        }

        await RecoveryFaults.HitAsync("fuzz-after-initialization", null, ct);
        await WriteInventoryAsync(Path.Combine(run, "initial-corpus.json"), baseline, guard, ct);
        string[] inputs = [.. baseline.Keys.Order(StringComparer.Ordinal).Select(name => Path.Combine(corpus, name))];
        string? latestObservation = null;
        int timeout = definition.InputTimeoutSeconds;
        switch (definition.Backend)
        {
            case "libfuzzer":
            case "aflpp":
                foreach (string input in inputs)
                {
                    if (trial.Cursor >= retained.Count &&
                        await CommandExecution.Sha256Async(CampaignRecovery.Guard(input, guard), ct) !=
                        baseline[Path.GetFileName(input)])
                    {
                        throw new InvalidDataException($"Fuzz replay input differs from admission: {input}");
                    }

                    CommandResult result = definition.Backend == "libfuzzer"
                        ? await RunAsync(executable, [
                            input, "-runs=1", $"-timeout={timeout}",
                            $"-artifact_prefix={artifacts}{Path.DirectorySeparatorChar}"
                        ], timeout + 30)
                        : await RunAsync("afl-showmap",
                            ["-q", "-o", Path.Combine(run, "replay-map"), "--", executable, input],
                            timeout + 30);
                    report.ReplayedInputs++;
                    if (result.ExitCode == 0 && !result.TimedOut)
                    {
                        continue;
                    }

                    await WriteLogAsync("replay-failure.log", result.Output, ct);
                    if (definition.Backend == "libfuzzer" && IsInfrastructureFailure(result.Output))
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

                break;
            case "honggfuzz":
                report.ReplayMechanism = "honggfuzz-native";
                if (definition.ReplayOnly)
                {
                    CommandResult replay = await RunAsync("honggfuzz",
                        [
                            "-P", "-i", corpus, "--workspace", Path.Combine(artifacts, "honggfuzz-replay"),
                            "--run_time", "1", "--iterations", inputs.Length.ToString(CultureInfo.CurrentCulture), "--",
                            executable
                        ],
                        Math.Max(30, inputs.Length * timeout));
                    await WriteLogAsync("replay.log", replay.Output, ct);
                    report.ReplayedInputs = inputs.Length;
                    if (replay.ExitCode != 0 || replay.TimedOut)
                    {
                        report.FailedInputs.Add("honggfuzz-native-replay");
                    }
                }

                break;
            default:
                throw new InvalidDataException("Unsupported admitted fuzz backend.");
        }

        if (report.FailedInputs.Count == 0 && !report.InfrastructureError && !definition.ReplayOnly)
        {
            (string tool, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?>? environment) =
                CampaignCommandLine(definition.Backend, executable, corpus, artifacts,
                    definition.DurationSeconds, timeout, definition.MaxLength);
            report.CampaignTool = tool;
            report.CampaignArguments = [.. args];
            CommandResult result = await RunAsync(tool, args, definition.DurationSeconds + 120, environment);
            await WriteLogAsync("campaign.log", result.Output, ct);
            report.CampaignExitCode = result.ExitCode;
            report.CampaignTimedOut = result.TimedOut;
        }

        trial.RequireConsumed();
        Dictionary<string, string> after = await InventoryAsync(corpus, ct, guard);
        Dictionary<string, string> crashes = await CrashInventoryAsync(run, artifacts, guard, ct);
        if (latestObservation is { } digest)
        {
            RequireSameObservation(digest, after, crashes);
        }
        else
        {
            RequireSame(baseline, after, "Working corpus");
        }

        report.FinalInputs = after.Count;
        await StageIndexedCorpusAsync(run, report, after, guard, ct);
        report.FinalCorpusSha256 = Mutation.MutationNativeRun.Hash(InventoryProjection(after));
        HashSet<string> known = baseline.Values.ToHashSet(StringComparer.Ordinal);
        report.NewInputs =
            [.. after.Where(x => !known.Contains(x.Value)).Select(x => x.Key).Order(StringComparer.Ordinal)];
        report.CrashArtifacts = [.. crashes.Keys.Order(StringComparer.Ordinal)];
        foreach (string path in report.CrashArtifacts)
        {
            report.ArtifactSha256.Add(path, crashes[path]);
        }

        report.Status = report.FailedInputs.Count == 0 && !report.InfrastructureError &&
                        report.CampaignExitCode is null or 0 && !report.CampaignTimedOut &&
                        report.CrashArtifacts.Count == 0
            ? "succeeded"
            : "failed";
        await FinishAsync();
        await WriteInventoryAsync(Path.Combine(run, "final-corpus.json"), after, guard, CancellationToken.None);
        Console.WriteLine(
            $"{report.Status}: replayed {report.ReplayedInputs}, corpus {report.InitialInputs} -> {report.FinalInputs}, new {report.NewInputs.Count}, artifacts {report.CrashArtifacts.Count}");
        return report.Status == "succeeded" ? 0 : 1;

        async Task<string?> CaptureInitialAsync(string label, CommandResult result)
        {
            if (result.ExitCode != 0 || result.TimedOut)
            {
                return null;
            }

            _ = Directory.CreateDirectory(initial);
            await CopyInputsAsync(definition.SourceCorpus, initial, staging, guard, CancellationToken.None);
            if (!definition.ExplicitCorpus)
            {
                await CopyInputsAsync(Path.Combine(definition.BuildDirectory, definition.Target + "-corpus"), initial,
                    staging,
                    guard, CancellationToken.None);
            }

            Dictionary<string, string> inventory = await InventoryAsync(initial, CancellationToken.None, guard);
            DocumentDescriptor document = await FuzzRunDocuments.PublishCorpusAsync(run, inventory, guard,
                CancellationToken.None, InitialReference);
            return document.Blob.Value;
        }

        async Task<CommandResult> RunAsync(string tool, IReadOnlyList<string> args, int seconds,
            IReadOnlyDictionary<string, string?>? environment = null)
        {
            if (await CommandExecution.Sha256Async(executable, ct) != report.ExecutableSha256)
            {
                throw new InvalidDataException("The built fuzz executable changed after its committed outcome.");
            }

            int index = trial.Cursor;
            CommandResult result = await trial.RunObservedAsync(tool, args, run, TimeSpan.FromSeconds(seconds),
                environment,
                async (label, _) =>
                {
                    Dictionary<string, string> observedCorpus =
                        await InventoryAsync(corpus, CancellationToken.None, guard);
                    Dictionary<string, string> observedCrashes =
                        await CrashInventoryAsync(run, artifacts, guard, CancellationToken.None);
                    byte[] frame = Observation(observedCorpus, observedCrashes);
                    string hash = Mutation.MutationNativeRun.Hash(frame);
                    await CampaignRecovery.WriteAsync(Path.Combine(trial.DirectoryPath, label + ".corpus.capnp"),
                        frame, guard, CancellationToken.None);
                    latestObservation = hash;
                    return hash;
                }, ct);
            if (index < retained.Count)
            {
                latestObservation = retained[index].Outcome!.ObservedOutput;
            }

            return result;
        }

        Task WriteLogAsync(string name, string output, CancellationToken token) =>
            CampaignRecovery.WriteAsync(Path.Combine(run, name), Encoding.UTF8.GetBytes(output), guard, token);

        async Task FinishAsync()
        {
            report.FinishedAt = DateTimeOffset.UtcNow;
            await PublishReportAsync(run, report, guard, trial);
        }
    }

    internal static async Task<bool> HasPartialEvidenceAsync(string run, CampaignTrialEvidence.Snapshot trial,
        Action<string>? guard, CancellationToken ct)
    {
        if (!trial.CanResume || trial.Commands.Count == 0)
        {
            return false;
        }

        DocumentDescriptor? initial = await CampaignEvidenceDocuments.ResolveAsync(FuzzRunDocuments.StorePath(run),
            InitialReference, DocumentCodec.FuzzCorpusCapnp, guard, ct);
        if (trial.Commands[0].Outcome is { ReturnCode: 0, TimedOut: false } build)
        {
            if (initial is null || initial.Blob.Value != build.ObservedOutput)
            {
                throw new InvalidDataException("The committed fuzz build has no matching initial corpus inventory.");
            }

            IReadOnlyDictionary<string, string> verified = await FuzzRunDocuments.ReadCorpusAsync(run, initial.Id.Value,
                initial.Blob.Value, guard, ct, InitialReference);
            RequireSame(verified, await InventoryAsync(Path.Combine(trial.Directory, "initial-corpus"), ct, guard),
                "Retained initial corpus");
        }

        foreach (OrderedCommandJournal.Entry entry in trial.Commands.Skip(1).Where(entry => entry.Outcome is not null))
        {
            if (entry.Outcome?.ObservedOutput is not { } digest)
            {
                throw new InvalidDataException($"Missing committed corpus observation for {entry.Intent.Label}.");
            }

            string path = CampaignRecovery.Guard(Path.Combine(trial.Directory, entry.Intent.Label + ".corpus.capnp"),
                guard);
            _ = await FuzzCorpusInventory.ReadAsync(path, digest, ct);
        }

        return initial is not null;
    }

    internal static async Task<(CampaignTerminalEvidence, byte[])> RecoverResultAsync(string run,
        CampaignTrialEvidence.Snapshot trial, FuzzDefinition definition, DocumentDescriptor result,
        CampaignTerminalEvidence? terminal, Action<string>? guard, CancellationToken ct)
    {
        FuzzRunReport retained = await CampaignEvidenceDocuments.ReadAsync(FuzzRunDocuments.StorePath(run), "result",
            new(result.Id, result.Blob, result.Codec), FuzzNativeResult.Decode, guard, ct);
        byte[] projection = ProjectReport(retained);
        string hash = Mutation.MutationNativeRun.Hash(projection);
        if (terminal is null)
        {
            DocumentDescriptor? corpus = await CampaignEvidenceDocuments.ResolveAsync(FuzzRunDocuments.StorePath(run),
                "corpus", DocumentCodec.FuzzCorpusCapnp, guard, ct);
            terminal = await trial.Reopen(guard).SealAsync(new("fuzz", "report.json", hash,
                retained.StartedAt, retained.FinishedAt, retained.Status)
            {
                DefinitionDocumentId = trial.Admission["definitionDocumentId"],
                DefinitionBlobId = trial.Admission["definitionBlobId"],
                ResultDocumentId = result.Id.Value,
                ResultBlobId = result.Blob.Value,
                FinalCorpusDocumentId = corpus?.Id.Value,
                FinalCorpusInventorySha256 = corpus?.Blob.Value,
                IsIndexedFuzzCorpus = corpus is not null
            });
        }
        else
        {
            await CampaignTrialEvidence.VerifyAsync(run, terminal, guard, ct);
        }

        if (terminal.ReportSha256 != hash ||
            (retained.Executable != trial.Admission.GetValueOrDefault("executable") && trial.CanResume))
        {
            throw new InvalidDataException("Published fuzz result differs from the selected trial.");
        }

        FuzzRunReport verified = await FuzzRunDocuments.ReadResultAsync(run, terminal, guard, ct);
        if (verified.IndexedCorpus)
        {
            await FuzzCorpusPayloads.VerifyAsync(run, verified, guard, ct);
            IReadOnlyDictionary<string, string> corpus = await FuzzRunDocuments.ReadCorpusAsync(run,
                terminal.FinalCorpusDocumentId!, terminal.FinalCorpusInventorySha256!, guard, ct);
            if (verified.FinalCorpusSha256 != Mutation.MutationNativeRun.Hash(InventoryProjection(corpus)) &&
                trial.CanResume)
            {
                throw new InvalidDataException("Published final corpus differs from the typed fuzz result.");
            }

            if (trial.CanResume && trial.Commands.Count > 1)
            {
                RequireSameObservation(trial.Commands[^1].Outcome?.ObservedOutput ??
                                       throw new InvalidDataException(
                                           "The terminal fuzz result lacks a committed corpus observation."),
                    new(corpus, StringComparer.Ordinal), verified.ArtifactSha256);
            }
        }

        if (trial.CanResume)
        {
            _ = await HasPartialEvidenceAsync(run, trial, guard, ct);
            if (trial.Commands.Count == 0 || trial.Started != verified.StartedAt)
            {
                throw new InvalidDataException("Fuzz result differs from the admitted attempt.");
            }

            if (trial.Commands[0].Outcome is { ReturnCode: 0, TimedOut: false } outcome &&
                verified.ExecutableSha256 != outcome.OutputSha256)
            {
                throw new InvalidDataException("Fuzz result executable differs from committed build evidence.");
            }

            if (verified.Backend != definition.Backend)
            {
                throw new InvalidDataException("Fuzz result backend differs from admission.");
            }
        }

        return (terminal, projection);
    }

    internal static async Task RestoreCorpusProjectionsAsync(string run, CampaignTerminalEvidence terminal,
        Action<string>? guard,
        CancellationToken ct)
    {
        DocumentDescriptor? initial = await CampaignEvidenceDocuments.ResolveAsync(FuzzRunDocuments.StorePath(run),
            InitialReference, DocumentCodec.FuzzCorpusCapnp, guard, ct);
        if (initial is not null)
        {
            IReadOnlyDictionary<string, string> baseline = await FuzzRunDocuments.ReadCorpusAsync(run,
                initial.Id.Value, initial.Blob.Value, guard, ct, InitialReference);
            await WriteInventoryAsync(Path.Combine(run, "initial-corpus.json"), baseline, guard, ct);
        }

        if (terminal.FinalCorpusDocumentId is { } id && terminal.FinalCorpusInventorySha256 is { } blob)
        {
            IReadOnlyDictionary<string, string> corpus =
                await FuzzRunDocuments.ReadCorpusAsync(run, id, blob, guard, ct);
            await WriteInventoryAsync(Path.Combine(run, "final-corpus.json"), corpus, guard, ct);
        }
    }

    private static async Task<DocumentDescriptor> RequireInventoryAsync(string run, string reference,
        Action<string>? guard,
        CancellationToken ct) =>
        await CampaignEvidenceDocuments.ResolveAsync(FuzzRunDocuments.StorePath(run), reference,
            DocumentCodec.FuzzCorpusCapnp,
            guard, ct) ?? throw new InvalidDataException("Missing retained fuzz inventory.");

    private static async Task VerifyObservationAsync(string run, OrderedCommandJournal.Entry entry,
        Action<string>? guard,
        CancellationToken ct)
    {
        string digest = entry.Outcome?.ObservedOutput ??
                        throw new InvalidDataException("Missing committed fuzz observation.");
        Dictionary<string, string> corpus = await InventoryAsync(Path.Combine(run, "corpus"), ct, guard);
        Dictionary<string, string> crashes = await CrashInventoryAsync(run, Path.Combine(run, "artifacts"), guard, ct);
        RequireSameObservation(digest, corpus, crashes);
    }

    private static void RequireSameObservation(string digest, Dictionary<string, string> corpus,
        Dictionary<string, string> crashes)
    {
        if (Mutation.MutationNativeRun.Hash(Observation(corpus, crashes)) != digest)
        {
            throw new InvalidDataException(
                "The working corpus or crash artifacts differ from the committed fuzz outcome.");
        }
    }

    private static byte[] Observation(Dictionary<string, string> corpus, Dictionary<string, string> crashes)
    {
        Dictionary<string, string> entries = new(StringComparer.Ordinal);
        foreach ((string name, string digest) in corpus)
        {
            entries.Add("corpus-" + name, digest);
        }

        foreach ((string path, string digest) in crashes)
        {
            entries.Add("crash-" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(path)), digest);
        }

        return FuzzCorpusInventory.Encode(entries);
    }

    private static async Task<Dictionary<string, string>> CrashInventoryAsync(string run, string directory,
        Action<string>? guard, CancellationToken ct)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        await ReadAsync(CampaignRecovery.Guard(directory, guard));
        return result;

        async Task ReadAsync(string parent)
        {
            foreach (string item in Directory.EnumerateFileSystemEntries(parent))
            {
                ct.ThrowIfCancellationRequested();
                _ = CampaignRecovery.Guard(item, guard);
                if (Directory.Exists(item))
                {
                    await ReadAsync(item);
                }
                else if (IsCrashArtifact(item))
                {
                    result.Add(Path.GetRelativePath(run, item), await CommandExecution.Sha256Async(item, ct));
                }
            }
        }
    }

    private static void RequireSame(IReadOnlyDictionary<string, string> expected, Dictionary<string, string> actual,
        string label)
    {
        if (expected.Count != actual.Count || expected.Any(item => actual.GetValueOrDefault(item.Key) != item.Value))
        {
            throw new InvalidDataException($"{label} differs from its retained inventory.");
        }
    }

    private static async Task CopyInputsAsync(string source, string destination, string staging, Action<string>? guard,
        CancellationToken ct)
    {
        if (!Directory.Exists(CampaignRecovery.Guard(source, guard)))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(source).Order(StringComparer.Ordinal))
        {
            _ = CampaignRecovery.Guard(path, guard);
            byte[] bytes = await File.ReadAllBytesAsync(path, ct);
            string digest = Mutation.MutationNativeRun.Hash(bytes);
            string target = CampaignRecovery.Guard(Path.Combine(destination, Path.GetFileName(path)), guard);
            if (File.Exists(target) && await CommandExecution.Sha256Async(target, ct) != digest)
            {
                target += "-" + digest[..12];
            }

            await CopySeedAsync(path, target, digest, staging, guard, ct);
        }
    }

    private static async Task CopySeedAsync(string source, string destination, string digest, string staging,
        Action<string>? guard,
        CancellationToken ct)
    {
        _ = CampaignRecovery.Guard(destination, guard);
        if (!File.Exists(destination))
        {
            byte[] bytes = await File.ReadAllBytesAsync(CampaignRecovery.Guard(source, guard), ct);
            if (Mutation.MutationNativeRun.Hash(bytes) != digest)
            {
                throw new InvalidDataException($"Campaign seed changed while copying: {source}");
            }

            string staged = Path.Combine(staging, Guid.NewGuid().ToString("N"));
            await CampaignRecovery.WriteAsync(staged, bytes, guard, ct);
            DurableByteWriter.PublishNewFile(staged, destination);
        }

        if (await CommandExecution.Sha256Async(destination, ct) != digest)
        {
            throw new InvalidDataException($"Retained campaign seed changed: {destination}");
        }
    }
}