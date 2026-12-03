using System.Diagnostics;
using System.Globalization;
using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.CMake.Execution;

// One connection/request owns dispatch. A completed nonzero exit is an observed
// trial outcome, not permission to repeat an uncertain command.
internal sealed class CampaignTrialEvidence(string directory, string id, string definitionDigest, Action<string>? pathGuard)
{
    private readonly OrderedCommandJournal journal = new(directory);
    private IReadOnlyList<OrderedCommandJournal.Entry> retained = [];
    private readonly List<double> elapsed = [];
    private readonly Dictionary<string, string> outputs = new(Planning.WorkflowPlanner.PathComparer);
    private bool recoveryEnabled;

    internal string Id => id;
    internal string DirectoryPath => directory;
    internal int Cursor { get; private set; }
    internal bool HasPendingIntent { get; private set; }

    internal void RequirePath(string path) => Require(path, pathGuard);

    internal static string TrialDirectory(string output, string trial)
    {
        return !Guid.TryParseExact(trial, "N", out Guid identity) || identity == Guid.Empty || identity.ToString("N") != trial
            ? throw new InvalidDataException("Invalid campaign trial identity.")
            : Path.Combine(Path.GetFullPath(output), CampaignTerminalEvidence.DirectoryName, trial);
    }

    internal sealed record Snapshot(string Directory, string Id, IReadOnlyDictionary<string, string?> Admission,
        IReadOnlyList<OrderedCommandJournal.Entry> Commands)
    {
        internal bool CanResume => Admission.GetValueOrDefault("recoveryVersion") == "1";
        internal DateTimeOffset Started => DateTimeOffset.ParseExact(Admission["startedUtc"]!, "O",
            CultureInfo.InvariantCulture);

        internal CampaignTrialEvidence Reopen(Action<string>? guard) =>
            !CanResume || Commands.Any(x => x.Outcome is null)
                ? throw new InvalidDataException("The selected trial lacks verified recovery inputs or has an unresolved intent.")
                : new(Directory, Id, OrderedCommandJournal.HashFields(Admission), guard)
                {
                    retained = Commands,
                    recoveryEnabled = true
                };
    }

    internal static async Task<Snapshot> InspectAsync(string output, string trial, Action<string>? guard, CancellationToken ct)
    {
        string directory = TrialDirectory(output, trial);
        Require(directory, guard);
        (Dictionary<string, string?> admission, IReadOnlyList<OrderedCommandJournal.Entry> commands) =
            new OrderedCommandJournal(directory).ReadCampaignSnapshot(guard);
        if (admission.GetValueOrDefault("report") is not { Length: > 0 } report || report is "." or ".." ||
            report != Path.GetFileName(report) || report.AsSpan().IndexOfAny('/', '\\', '\0') >= 0)
        {
            throw new InvalidDataException("Invalid admitted campaign report name.");
        }
        bool recoverable = admission.GetValueOrDefault("recoveryVersion") == "1";
        if (recoverable && (!DateTimeOffset.TryParseExact(admission.GetValueOrDefault("startedUtc"), "O",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            admission.GetValueOrDefault("trial") != trial))
        {
            throw new InvalidDataException("Campaign trial admission identity changed.");
        }
        await VerifyLogsAsync(directory, commands, guard, recoverable, ct);
        return new(directory, trial, admission, commands);
    }

    internal static CampaignTrialEvidence Begin(string output, string campaign, string report,
        IReadOnlyDictionary<string, string?> options, Action<string>? guard = null, Guid? trialId = null)
    {
        // A caller may reserve the ID before publishing its typed definition.
        // The journal still refuses to initialize an existing command namespace.
        if (trialId == Guid.Empty)
        {
            throw new ArgumentException("Campaign trial identity cannot be empty.", nameof(trialId));
        }

        string root = Path.Combine(output, CampaignTerminalEvidence.DirectoryName);
        string id = (trialId ?? Guid.NewGuid()).ToString("N");
        string directory = TrialDirectory(output, id);
        foreach (string path in new[] { root, directory, Path.Combine(directory, "logs"),
                     Path.Combine(directory, OrderedCommandJournal.NamespaceName) })
        {
            Require(path, guard);
        }
        Dictionary<string, string?> definition = new(options, StringComparer.Ordinal)
        {
            ["campaign"] = campaign,
            ["report"] = Path.GetFileName(report)
        };
        bool recoverable = definition.GetValueOrDefault("recoveryVersion") == "1";
        if (recoverable)
        {
            definition.Add("trial", id);
        }
        _ = Directory.CreateDirectory(Path.Combine(directory, "logs"));
        CampaignTrialEvidence evidence = new(directory, id, OrderedCommandJournal.HashFields(definition), guard)
        {
            recoveryEnabled = recoverable
        };
        evidence.journal.Initialize(definition);
        DurableByteWriter.SyncDeploymentDirectory(root);
        DurableByteWriter.SyncDeploymentDirectory(output);
        return evidence;
    }

    internal Task<CommandResult> RunAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment,
        CancellationToken ct) =>
        RunCoreAsync(executable, arguments, workingDirectory, timeout, environment, null, null, ct);

    internal Task<CommandResult> RunProducingAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, TimeSpan timeout, string output, CancellationToken ct) =>
        RunCoreAsync(executable, arguments, workingDirectory, timeout, null, output, null, ct);

    internal Task<CommandResult> RunObservedAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment,
        Func<string, CommandResult, Task<string?>> observe, CancellationToken ct, string? output = null) =>
        RunCoreAsync(executable, arguments, workingDirectory, timeout, environment, output, observe, ct);

    private async Task<CommandResult> RunCoreAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment,
        string? declaredOutput, Func<string, CommandResult, Task<string?>>? observe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string label = Label(Cursor);
        string[] argv = [.. arguments];
        if (recoveryEnabled)
        {
            executable = ResolveExecutable(executable, workingDirectory);
        }
        string? executableSha = Path.IsPathFullyQualified(executable) && File.Exists(executable)
            ? await CommandExecution.Sha256Async(executable, ct) : null;
        if (outputs.TryGetValue(executable, out string? expectedExecutable) && executableSha != expectedExecutable)
        {
            throw new InvalidDataException($"Campaign executable differs from its committed build: {executable}");
        }
        foreach (string input in argv)
        {
            if (outputs.TryGetValue(input, out string? expectedInput))
            {
                Require(input, pathGuard);
                if (await CommandExecution.Sha256Async(input, ct) != expectedInput)
                {
                    throw new InvalidDataException($"Campaign input differs from its committed producer: {input}");
                }
            }
        }
        OrderedCommandJournal.Intent intent = new(label, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            [executable, .. argv], Path.GetFullPath(workingDirectory), checked((int)Math.Ceiling(timeout.TotalSeconds)),
            declaredOutput, OrderedCommandJournal.HashFields(environment ?? new Dictionary<string, string?>()), true, executableSha);
        if (Cursor < retained.Count)
        {
            OrderedCommandJournal.Entry entry = retained[Cursor++];
            if (entry.Intent != (intent with { Argv = entry.Intent.Argv, StartedUtc = entry.Intent.StartedUtc }) ||
                !entry.Intent.Argv.SequenceEqual(intent.Argv, StringComparer.Ordinal) ||
                entry.Outcome is not { ReturnCode: int exitCode, TimedOut: bool timedOut } outcome)
            {
                throw new InvalidDataException($"Committed campaign command '{label}' differs from the admitted execution.");
            }
            if (declaredOutput is not null && exitCode == 0 && !timedOut)
            {
                Require(declaredOutput, pathGuard);
                if (outcome.OutputSha256 is not { } expected ||
                    await CommandExecution.Sha256Async(declaredOutput, ct) != expected)
                {
                    throw new InvalidDataException($"Retained output for '{label}' changed: {declaredOutput}");
                }
                outputs[declaredOutput] = expected;
            }
            string savedOut = await ReadLogAsync(directory, label, ".stdout", outcome.StdoutSha256, pathGuard, ct);
            string savedErr = await ReadLogAsync(directory, label, ".stderr", outcome.StderrSha256, pathGuard, ct);
            elapsed.Add(outcome.ElapsedSeconds);
            return new(exitCode, savedOut + savedErr, timedOut, Stdout: savedOut, Stderr: savedErr);
        }

        if (recoveryEnabled)
        {
            await RecoveryFaults.HitAsync("campaign-before-intent", label, ct);
        }
        if (declaredOutput is not null)
        {
            Require(declaredOutput, pathGuard);
        }
        journal.Append(intent, Cursor, definitionDigest);
        HasPendingIntent = true;
        Cursor++;
        if (recoveryEnabled)
        {
            await RecoveryFaults.HitAsync("campaign-after-intent", label, ct);
        }
        Stopwatch timer = Stopwatch.StartNew();
        CommandResult result = await CommandExecution.RunAsync(executable, argv, workingDirectory, timeout, environment, ct);
        timer.Stop();
        if (recoveryEnabled)
        {
            await RecoveryFaults.HitAsync("campaign-before-outcome", label, ct);
        }
        string stdout = result.Stdout ?? result.Output;
        string stderr = result.Stderr ?? "";
        string? outputSha = null;
        if (declaredOutput is not null && result.ExitCode == 0 && !result.TimedOut)
        {
            Require(declaredOutput, pathGuard);
            using FileStream artifact = File.Open(declaredOutput, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            DurableByteWriter.SyncDeploymentFile(artifact);
            DurableByteWriter.SyncDeploymentDirectory(Path.GetDirectoryName(declaredOutput)!);
            outputSha = await CommandExecution.Sha256Async(declaredOutput, CancellationToken.None);
        }
        await WriteLogAsync(label, ".stdout", stdout);
        await WriteLogAsync(label, ".stderr", stderr);
        string? observation = observe is null ? null : await observe(label, result);
        journal.Complete(intent, new(result.ExitCode, result.TimedOut, timer.Elapsed.TotalSeconds,
            OrderedCommandJournal.Hash(stdout), OrderedCommandJournal.Hash(stderr), outputSha, observation), Cursor, definitionDigest);
        elapsed.Add(timer.Elapsed.TotalSeconds);
        if (declaredOutput is not null && outputSha is not null)
        {
            outputs[declaredOutput] = outputSha;
        }
        HasPendingIntent = false;
        if (recoveryEnabled)
        {
            await RecoveryFaults.HitAsync("campaign-after-outcome", label, ct);
        }
        return result;
    }

    internal double ElapsedSince(int from) => elapsed.Skip(from).Sum();

    internal void RequireConsumed()
    {
        if (HasPendingIntent || Cursor < retained.Count)
        {
            throw new InvalidDataException("Campaign execution did not consume the complete committed journal.");
        }
    }

    internal static string ResolveExecutable(string executable, string workingDirectory)
    {
        if (Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            executable.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            string path = Path.GetFullPath(executable, workingDirectory);
            return File.Exists(path) ? path : throw new InvalidDataException($"Campaign executable is missing: {path}");
        }
        IEnumerable<string> directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries);
        string[] names = OperatingSystem.IsWindows() && !Path.HasExtension(executable) ? [executable + ".exe", executable] : [executable];
        foreach (string entry in directories)
        {
            string parent = Path.GetFullPath(entry.Trim('"'), workingDirectory);
            foreach (string name in names)
            {
                string path = Path.Combine(parent, name);
                if (File.Exists(path) && (OperatingSystem.IsWindows() ||
                    (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                {
                    return path;
                }
            }
        }
        throw new InvalidDataException($"Campaign executable was not found on PATH: {executable}");
    }

    private Task WriteLogAsync(string label, string suffix, string text)
    {
        string path = Path.Combine(directory, "logs", label + suffix);
        Require(path, pathGuard);
        Require(path + ".tmp", pathGuard);
        return DurableByteWriter.WriteAsync(path, Encoding.UTF8.GetBytes(text), CancellationToken.None);
    }

    internal async Task<CampaignTerminalEvidence> SealAsync(CampaignTerminalEvidence terminal)
    {
        string digest = await ReadDigestAsync(directory, terminal, pathGuard, CancellationToken.None);
        return terminal with { TrialJournal = id, TrialEvidenceSha256 = digest };
    }

    internal static async Task VerifyAsync(string output, CampaignTerminalEvidence terminal, Action<string>? guard, CancellationToken ct)
    {
        if (terminal.TrialJournal is not { } trial)
        {
            return; // Historical native version-one completion.
        }
        string root = Path.Combine(output, CampaignTerminalEvidence.DirectoryName);
        Require(root, guard);
        string directory = Path.Combine(root, trial);
        // A migrated mutation result retains the original journal and exact terminal
        // identity. Never pretend that the old journal admitted new document IDs.
        CampaignTerminalEvidence journalTerminal = terminal;
        if (terminal.Campaign is "mutation" or "weak-memory" && terminal.HistoricalTerminalSha256 is { } original)
        {
            journalTerminal = terminal with
            {
                DefinitionDocumentId = null,
                DefinitionBlobId = null,
                ResultDocumentId = null,
                ResultBlobId = null,
                HistoricalTerminalSha256 = null,
                IsQueueMutation = false
            };
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(journalTerminal.Encode())) != original)
            {
                throw new InvalidDataException("Migrated mutation terminal differs from its original identity.");
            }
        }
        if (await ReadDigestAsync(directory, journalTerminal, guard, ct) != terminal.TrialEvidenceSha256)
        {
            throw new InvalidDataException("Campaign trial evidence differs from terminal completion.");
        }
    }

    private static async Task<string> ReadDigestAsync(string directory, CampaignTerminalEvidence terminal,
        Action<string>? guard, CancellationToken ct)
    {
        Require(directory, guard);
        string logs = Path.Combine(directory, "logs");
        Require(logs, guard);
        (string digest, IReadOnlyList<OrderedCommandJournal.Entry> commands) = new OrderedCommandJournal(directory).ReadCampaign(terminal.Campaign,
            terminal.Report, terminal.Status == "succeeded", terminal.DefinitionDocumentId, terminal.DefinitionBlobId, guard);
        await VerifyLogsAsync(directory, commands, guard, strict: false, ct);
        return digest;
    }

    private static async Task VerifyLogsAsync(string directory, IReadOnlyList<OrderedCommandJournal.Entry> commands,
        Action<string>? guard, bool strict, CancellationToken ct)
    {
        for (int i = 0; i < commands.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            OrderedCommandJournal.Entry entry = commands[i];
            string label = Label(i);
            if (entry.Intent.Label != label)
            {
                throw new InvalidDataException("Campaign trial identity changed.");
            }
            if (entry.Outcome is null)
            {
                continue; // Interrupted final intent remains unknown, never retried implicitly.
            }
            if (entry.Outcome is not { ReturnCode: not null } observed)
            {
                if (strict)
                {
                    throw new InvalidDataException($"Campaign outcome '{label}' has no observed exit.");
                }
                continue;
            }
            if (strict && (observed.TimedOut is null || !double.IsFinite(observed.ElapsedSeconds) || observed.ElapsedSeconds < 0))
            {
                throw new InvalidDataException($"Campaign outcome '{label}' has invalid observation fields.");
            }
            _ = await ReadLogAsync(directory, label, ".stdout", observed.StdoutSha256, guard, ct);
            _ = await ReadLogAsync(directory, label, ".stderr", observed.StderrSha256, guard, ct);
        }
    }

    private static string Label(int index) => "trial-" + (index + 1).ToString("D8", CultureInfo.InvariantCulture);

    private static async Task<string> ReadLogAsync(string directory, string label, string suffix, string? expected,
        Action<string>? guard, CancellationToken ct)
    {
        string path = Path.Combine(directory, "logs", label + suffix);
        Require(path, guard);
        byte[] bytes = await File.ReadAllBytesAsync(path, ct);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) == expected
            ? Encoding.UTF8.GetString(bytes) : throw new InvalidDataException($"Campaign trial output digest changed: {label}{suffix}");
    }

    private static void Require(string path, Action<string>? guard)
    {
        guard?.Invoke(path);
        ArtifactStoreFiles.RequireUnredirected(path);
    }
}
