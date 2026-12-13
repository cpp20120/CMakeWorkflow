using System.Diagnostics;
using System.Text.Json.Nodes;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.CMake.Recipes;

/// <summary>
/// Minimal interleaved-build probe, NOT a general workflow scheduler.
/// A single external context owns both build operations and preserves their order.
/// </summary>
public static class TwoTargetWorkflow
{
    public static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? buildDir = null, config = null, first = null, second = null;
        string? controllerBuildDir = null;
        List<string> firstArgs = [];
        List<string> secondArgs = [];
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--build-dir" when i + 1 < args.Length: buildDir = args[++i]; break;
                case "--controller-build-dir" when i + 1 < args.Length: controllerBuildDir = args[++i]; break;
                case "--config" when i + 1 < args.Length: config = args[++i]; break;
                case "--first" when i + 1 < args.Length: first = args[++i]; break;
                case "--second" when i + 1 < args.Length: second = args[++i]; break;
                case "--first-arg" when i + 1 < args.Length: firstArgs.Add(args[++i]); break;
                case "--second-arg" when i + 1 < args.Length: secondArgs.Add(args[++i]); break;
                default: throw new ArgumentException($"Invalid workflow sequence option: {args[i]}");
            }
        }

        if (string.IsNullOrWhiteSpace(buildDir) || string.IsNullOrWhiteSpace(first) ||
            string.IsNullOrWhiteSpace(second))
        {
            throw new ArgumentException("workflow sequence requires --build-dir, --first and --second.");
        }

        // Canonicalize each component before comparing directories: Path.GetFullPath
        // only removes lexical ".." and does not resolve symlinks or junctions.
        string workerDir = DirectoryIdentity.CanonicalExistingDirectory(buildDir);
        if (controllerBuildDir is not null)
        {
            string controllerDir = DirectoryIdentity.CanonicalExistingDirectory(controllerBuildDir);
            if (string.Equals(workerDir, controllerDir,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Unsafe nested build: the CMake controller and worker build directories are identical. " +
                    "Use a different configured worker build tree or launch the CLI outside Ninja.");
            }
        }

        BuildTreeOwnership.RejectController(workerDir, controllerBuildDir);
        using BuildTreeOwnership ownership = await BuildTreeOwnership.AcquireAsync([workerDir], ct);
        CMakeTargetRef firstTarget =
            await CMakeConfiguration.ResolveAsync(new CMakeTargetRef(workerDir, first, config), ct);
        CMakeTargetRef secondTarget =
            await CMakeConfiguration.ResolveAsync(new CMakeTargetRef(workerDir, second, config), ct);

        string results = CreateEvidenceDirectory(workerDir);
        OrderedCommandJournal journal = new(results);
        journal.Initialize();
        JsonArray commands = [];
        await Console.Error.WriteLineAsync($"[CMakeWorkflow] sequence evidence: {results}");

        await Console.Error.WriteLineAsync($"[CMakeWorkflow] sequence 1/4: build {firstTarget.Target}");
        BuiltArtifact firstArtifact = await BuildArtifactAsync(journal, commands, "build-first", firstTarget, ct);
        await Console.Error.WriteLineAsync($"[CMakeWorkflow] sequence 2/4: run {firstArtifact.ExecutablePath}");
        await RunArtifactAsync(journal, commands, "run-first", firstArtifact, firstArgs, ct);

        // Crucially, do NOT pre-build the second target. Its compilation happens
        // AFTER the first executable finishes, even when both use one build tree.
        await Console.Error.WriteLineAsync($"[CMakeWorkflow] sequence 3/4: build {secondTarget.Target}");
        BuiltArtifact secondArtifact = await BuildArtifactAsync(journal, commands, "build-second", secondTarget, ct);
        await Console.Error.WriteLineAsync($"[CMakeWorkflow] sequence 4/4: run {secondArtifact.ExecutablePath}");
        await RunArtifactAsync(journal, commands, "run-second", secondArtifact, secondArgs, ct);
        await Console.Error.WriteLineAsync("[CMakeWorkflow] sequence completed");
        return 0;
    }

    private static string CreateEvidenceDirectory(string workerDirectory)
    {
        string parent = workerDirectory;
        foreach (string name in new[] { ".cmakeworkflow", "sequences", Guid.NewGuid().ToString("N") })
        {
            string next = Path.Combine(parent, name);
            ArtifactStoreFiles.RequireUnredirected(next);
            _ = Directory.CreateDirectory(next);
            DurableByteWriter.SyncDeploymentDirectory(parent);
            parent = next;
        }

        return parent;
    }

    private static async Task<BuiltArtifact> BuildArtifactAsync(OrderedCommandJournal journal, JsonArray commands,
        string label, CMakeTargetRef target, CancellationToken ct)
    {
        (CMakeTargetRef resolved, string executable, CMakeBuildCommand command) =
            await ExternalCMakeBuildContext.PrepareAsync(target, ct);
        OrderedCommandJournal.Intent intent = OrderedCommandJournal.Prepare(label, executable, command.Arguments,
            command.WorkingDirectory, null, null, new Dictionary<string, string>(), captureLogs: false);
        ct.ThrowIfCancellationRequested();
        journal.Append(intent, commands.Count);
        await journal.RefreshProjectionAsync(commands);
        Stopwatch elapsed = Stopwatch.StartNew();
        BuiltArtifact? artifact = null;
        string? digest = null;
        int? exitCode = null;
        try
        {
            // Preserve the caller's terminal streams and inherited build ownership.
            exitCode = await ProcessRunner.RunExitCodeAsync(executable, command.Arguments, command.WorkingDirectory,
                ct);
            ProcessRunner.RequireSuccess(executable, exitCode.Value);
            artifact = await CMakeFileApi.ResolveExecutableAsync(resolved, ct);
            digest = await CommandExecution.Sha256Async(artifact.ExecutablePath, ct);
            return artifact;
        }
        finally
        {
            // Resolving the actual output is part of successful build evidence.
            // An exception or cancellation cannot authorize the next effect.
            int? verifiedCode = exitCode == 0 && digest is null ? null : exitCode;
            journal.Complete(intent, new OrderedCommandJournal.Outcome(verifiedCode,
                verifiedCode.HasValue ? false : null, elapsed.Elapsed.TotalSeconds, OutputSha256: digest,
                ObservedOutput: artifact?.ExecutablePath), commands.Count);
            await journal.RefreshProjectionAsync(commands);
        }
    }

    private static async Task RunArtifactAsync(OrderedCommandJournal journal, JsonArray commands, string label,
        BuiltArtifact artifact, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!File.Exists(artifact.ExecutablePath))
        {
            throw new FileNotFoundException("Built executable is missing.", artifact.ExecutablePath);
        }

        string digest = await CommandExecution.Sha256Async(artifact.ExecutablePath, ct);
        if (commands[^1]?["observed_output"]?.GetValue<string>() != artifact.ExecutablePath ||
            commands[^1]?["external_output_sha256"]?.GetValue<string>() != digest)
        {
            throw new InvalidDataException("Sequence executable changed after its build.");
        }

        OrderedCommandJournal.Intent intent = OrderedCommandJournal.Prepare(label, artifact.ExecutablePath,
            args, artifact.TargetRef.BuildDirectory, null, null, new Dictionary<string, string>(),
            captureLogs: false, executableSha256: digest);
        ct.ThrowIfCancellationRequested();
        journal.Append(intent, commands.Count);
        await journal.RefreshProjectionAsync(commands);
        Stopwatch elapsed = Stopwatch.StartNew();
        int? exitCode = null;
        try
        {
            exitCode = await ProcessRunner.RunExitCodeAsync(artifact.ExecutablePath, args,
                artifact.TargetRef.BuildDirectory, ct);
            ProcessRunner.RequireSuccess(artifact.ExecutablePath, exitCode.Value);
        }
        finally
        {
            journal.Complete(intent, new OrderedCommandJournal.Outcome(exitCode,
                exitCode.HasValue ? false : null, elapsed.Elapsed.TotalSeconds), commands.Count);
            await journal.RefreshProjectionAsync(commands);
        }
    }
}