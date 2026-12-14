using CMakeWorkflow.CMake.Quality;
using CMakeWorkflow.Tooling.Tools;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using CMakeWorkflow.CMake.Artifacts;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Recipes;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core;

namespace CMakeWorkflow.CMake.Execution;

// Executes a CMake workflow node and produces domain evidence. This component
// does not own DAG admission, WorkflowReport, durable checkpoints or dispatch gates.
/// <summary>Executes an already admitted CMake node and returns domain evidence for runner integration.</summary>
/// <remarks>
/// The runner owns DAG admission, build-tree ownership, checkpoints and dispatch authorization. This adapter
/// re-observes provenance and validates artifacts around execution; it does not independently acquire that ownership.
/// A process can succeed while later provenance/evidence checks fail the node and block dependents. No rollback
/// of configure/build/invoke/run effects is implied by a failed or canceled result.
/// </remarks>
internal static class CMakeWorkflowNodeExecutor
{
    /// <summary>Executes one node with linked timeout and projects failures into a detached result.</summary>
    /// <remarks>
    /// Requires serialized access to the physical tree session. Run/profile requires exact target/configuration,
    /// current generation and executable hash matching the referenced successful build evidence. Input evidence
    /// is checked before execution and again on success; optional snapshots are verified after copying.
    /// Missing tools become needs_attention. Outer cancellation becomes canceled; timeout becomes failed.
    /// Other caught exceptions become failed diagnostics, including post-process evidence failures; process outcome
    /// is retained separately where available. Later session/result finalization can still throw.
    /// </remarks>
    /// <param name="node">Planned node and resolved context; planning alone does not replace admission checks here.</param>
    /// <param name="prerequisite">Referenced build result for run/profile, otherwise null as appropriate.</param>
    /// <param name="snapshotExecutable">Whether to retain executable hash/path evidence after a successful build.</param>
    /// <param name="session">Borrowed per-tree state; caller prevents overlapping mutations.</param>
    /// <param name="output">Owned run directory for logs, snapshots and extension artifacts.</param>
    /// <param name="logStem">Runner-reserved log prefix.</param>
    /// <param name="extension">Optional profile executor; owns its child/capture cleanup through task completion.</param>
    /// <param name="toolchain">Materialized Host toolchain, or null for ambient tools.</param>
    /// <param name="compilerCache">Execution-host compiler cache profile, when configured.</param>
    /// <param name="manifest">Original manifest path used to resolve relative evidence paths.</param>
    /// <param name="artifactSources">Borrowed producer results whose declared output evidence is already available.</param>
    /// <param name="ct">Node execution lifetime supplied by the runner, linked here to TimeoutSeconds.</param>
    /// <param name="buildParallelism">Optional cooperative limit for CMake build and CTest commands.</param>
    internal static async Task<NodeResult> ExecuteAsync(PlannedNode node, NodeResult? prerequisite,
        bool snapshotExecutable, BuildContextSession session, string output, string logStem,
        IWorkflowOperationExecutor? extension, WorkflowToolchainRuntime? toolchain,
        CompilerCacheProfile? compilerCache, string manifest,
        IReadOnlyDictionary<string, NodeResult> artifactSources, CancellationToken ct, int? buildParallelism = null)
    {
        WorkflowNode definition = node.Definition;
        SourceBoundManifestArtifacts? manifestArtifacts = node.ManifestArtifacts;

        string OutputPath(WorkflowArtifactOutput declared) => manifestArtifacts?.ResolveOutput(declared, output)
                                                              ?? WorkflowArtifacts.OutputPath(manifest, output,
                                                                  declared);

        NodeResult result = new()
        {
            Id = definition.Id,
            Kind = definition.Kind,
            BenchmarkTrial = definition.BenchmarkTrial,
            Dependencies = [.. node.Dependencies],
            BuildDirectory = node.Target.BuildDirectory,
            Configuration = node.Target.Configuration,
            Target = node.Target.Target,
            WorkingDirectory = node.WorkingDirectory,
            RequestedContext = node.Requested,
            EnvironmentOverrideHash = EnvironmentProvenance.FingerprintOverrides(definition.Environment),
            ToolchainFingerprint = toolchain?.Fingerprint,
            BuildVariantId = node.VariantBinding?.Id,
            KitLockSha256 = node.VariantBinding?.KitLockSha256,
            CompilerCacheFingerprint = compilerCache?.Fingerprint,
            StartedAt = DateTimeOffset.UtcNow,
            Status = "running",
            Stdout = logStem + ".stdout.log",
            Stderr = logStem + ".stderr.log"
        };
        Stopwatch timer = Stopwatch.StartNew();
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (definition.TimeoutSeconds is { } seconds)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        }

        if (definition.Kind == "profile_snapshot")
        {
            return await ExecuteProfileSnapshotAsync(node, result, extension, output, timer, deadline.Token, ct);
        }

        if (definition.Kind == "format_check")
        {
            return await ExecuteFormatCheckAsync(node, result, output, timer, deadline.Token, ct);
        }

        WorkflowActionCache? actionCache = null;
        try
        {
            EvaluatedVariant? variant = node.VariantBinding is { } binding
                ? await BuildVariantConfiguration.LoadAsync(node.Requested.SourceDirectory!, binding, deadline.Token,
                    node.ReadGuard)
                : null;
            if (variant is not null)
            {
                string tree = BuildVariantConfiguration.CheckedPath(node.Requested.SourceDirectory!,
                    BuildVariantConfiguration.BuildDirectory(variant), node.ReadGuard);
                BuildVariantConfiguration.VerifyTree(tree, variant, required: definition.Kind != "configure");
                if (definition.Kind != "configure" && node.Observed.ManagedConfigure?.BuildVariantId != variant.Id)
                {
                    ObservedBuildContext current =
                        await CMakeInspection.InspectAsync(node.Target.BuildDirectory, deadline.Token);
                    if (current.ManagedConfigure?.BuildVariantId != variant.Id)
                    {
                        throw new InvalidDataException(
                            "variant-provenance-mismatch: configure the approved variant first.");
                    }
                }
            }

            if (toolchain is not null || (OperatingSystem.IsLinux() && definition.Kind != "inspect"))
            {
                WorkflowToolchainAdmission.ValidateBuildTree(node.Target.BuildDirectory, toolchain);
            }

            result.ExecutionConditions = WorkflowExecutionAdmission.Require(definition.Constraints);
            if (definition.Constraints?.Profiler is { } requiredProfiler)
            {
                result.ExecutionConditions["profilerRequired"] = requiredProfiler.Backend + "/" + requiredProfiler.Mode;
            }

            for (int index = 0; index < definition.Inputs.Count; index++)
            {
                WorkflowArtifactInput input = definition.Inputs[index];
                NodeResult? producer = input.From is null ? null : artifactSources[input.From];
                WorkflowArtifactEvidence? produced = producer?.DeclaredArtifacts.SingleOrDefault(x =>
                                                         x.Role == "output" && x.Name == input.Artifact)
                                                     ?? (input.From is null
                                                         ? null
                                                         : throw new InvalidDataException(
                                                             $"{definition.Id}: producer output '{input.Artifact}' has no verified evidence."));
                string path = input.Path is null
                    ? produced!.Path
                    : manifestArtifacts?.Input(input.Path) ??
                      WorkflowArtifacts.ManifestPath(Path.GetDirectoryName(manifest)!, input.Path);
                manifestArtifacts?.RequireUnredirected(path);
                string sha = await WorkflowArtifacts.HashAsync(path, deadline.Token);
                if ((input.Sha256 is { } expected && !sha.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    || (produced is not null && sha != produced.Sha256)
                    || (manifestArtifacts is not null && input.Path is { } logical &&
                        !sha.Equals(manifestArtifacts.InputDigests[logical], StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidDataException($"{definition.Id}: declared input changed: {path}");
                }

                string? snapshot = null;
                if (input.Snapshot)
                {
                    snapshot = Path.Combine(output, "artifacts", definition.Id, "inputs",
                        index.ToString(CultureInfo.CurrentCulture));
                    await WorkflowArtifacts.CopySnapshotAsync(path, snapshot, deadline.Token);
                    if (await WorkflowArtifacts.HashAsync(snapshot, deadline.Token) != sha)
                    {
                        throw new InvalidDataException($"{definition.Id}: source changed during snapshot: {path}");
                    }
                }

                result.DeclaredArtifacts.Add(new(
                    input.Artifact ?? index.ToString(CultureInfo.CurrentCulture), path, sha,
                    "input", input.From, snapshot));
            }

            foreach (WorkflowArtifactOutput declared in definition.Outputs.Where(x =>
                         x.Fresh || manifestArtifacts is not null))
            {
                string path = OutputPath(declared);
                if (declared.Fresh && (File.Exists(path) || Directory.Exists(path)))
                {
                    throw new InvalidDataException($"{definition.Id}: fresh output already exists: {path}");
                }

                if (manifestArtifacts is not null && declared.Root == "manifest")
                {
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    manifestArtifacts.RequireUnredirected(path);
                }
            }

            result.ObservedContext = await CMakeInspection.InspectAsync(node.Requested.BuildDirectory, deadline.Token);
            // Inspect never changes the execution session or claims ownership.
            result.SessionBefore = definition.Kind == "inspect"
                ? session.State(node.Requested with { Mode = "observe" }, result.ObservedContext)
                : session.Observe(node.Requested, result.ObservedContext, "BeforeOperation");
            if (definition.Kind == "inspect")
            {
                result.Status = "succeeded";
                result.SessionAfter = result.SessionBefore;
            }
            else if (definition.Kind == "configure")
            {
                session.BeginConfigure();
                await ConfigureAsync(node, result, session, output, toolchain, compilerCache, variant,
                    ct: deadline.Token);
            }
            else
            {
                // Re-inspect under ownership at every operation, including after configure.
                session.Validate(node.Requested, result.ObservedContext);
                CMakeTargetRef target = CMakeInspection.Resolve(BuildContextSession.ResolutionRequest(node.Requested),
                    result.ObservedContext, node.Target.Target);
                result.Configuration = target.Configuration;
                switch (definition.Kind)
                {
                    case "build":
                    case "invoke":
                        if (definition.Kind == "build")
                        {
                            _ = CMakeInspection.RequireTarget(result.ObservedContext, target);
                        }

                        CMakeBuildCommand command = await CMakeBuildCommand.CreateAsync(target, deadline.Token);
                        result.Executable = toolchain?.CMake ?? result.ObservedContext.CMakeExecutable ?? "cmake";
                        result.Arguments = [.. command.Arguments];
                        if (buildParallelism is { } buildJobs)
                        {
                            result.Arguments.AddRange(["--parallel", buildJobs.ToString(CultureInfo.InvariantCulture)]);
                        }

                        break;
                    case "run":
                    case "profile":
                        if (prerequisite?.BuildVerification is not
                            { Verification: "BackendSucceeded" or "ManuallyAccepted" } verified
                            || verified.Target != target)
                        {
                            throw new InvalidOperationException(
                                "Run requires a successful native build verification for this exact target/configuration.");
                        }

                        if (verified.Generation != GenerationObservation.From(result.ObservedContext))
                        {
                            throw new InvalidOperationException(
                                "Generation changed since the referenced build verification; add a new build before Run. Artifact existence does not verify the new buildsystem.");
                        }

                        NativeTargetObservation item =
                            CMakeInspection.RequireTarget(result.ObservedContext, target, executableOnly: true);
                        if (item.Executable is null)
                        {
                            throw new InvalidOperationException(
                                "Executable artifact is Unknown/ambiguous; no path is guessed.");
                        }

                        if (prerequisite?.Artifact is not { } builtArtifact
                            || builtArtifact.Target != target
                            || !WorkflowPlanner.PathComparer.Equals(builtArtifact.Executable, item.Executable))
                        {
                            throw new InvalidOperationException(
                                "Run requires the executable artifact produced and recorded by its build node.");
                        }

                        string currentHash = await HashExecutableAsync(item.Executable, deadline.Token);
                        if (currentHash != builtArtifact.Sha256)
                        {
                            throw new InvalidOperationException(
                                "Executable changed since the referenced build node; add a new build dependency before Run.");
                        }

                        result.Executable = item.Executable;
                        result.ExecutableSha256 = currentHash;
                        result.Artifact = new ArtifactReference(definition.From!, target, item.Executable,
                            currentHash, "VerifiedAgainstBuild");
                        result.Arguments = manifestArtifacts?.Arguments(definition, result.DeclaredArtifacts, output)
                                           ?? [.. definition.Arguments];
                        break;
                    case "ctest":
                        result.Executable = toolchain?.CTest ?? result.ObservedContext.CTestExecutable ?? "ctest";
                        result.Arguments =
                            ["--test-dir", target.BuildDirectory, "--output-on-failure", "--no-tests=error"];
                        if (buildParallelism is { } testJobs)
                        {
                            result.Arguments.AddRange(["--parallel", testJobs.ToString(CultureInfo.InvariantCulture)]);
                        }

                        if (!string.IsNullOrEmpty(target.Configuration))
                        {
                            result.Arguments.AddRange(["-C", target.Configuration]);
                        }

                        if (definition.TestRegex is not null)
                        {
                            result.Arguments.AddRange(["-R", definition.TestRegex]);
                        }

                        if (definition.LabelRegex is not null)
                        {
                            result.Arguments.AddRange(["-L", definition.LabelRegex]);
                        }

                        break;
                    default:
                        break;
                }

                if (definition.Kind == "profile")
                {
                    if (extension is null || !extension.Supports("profile"))
                    {
                        throw new InvalidOperationException("Profile operation is unavailable in this CLI.");
                    }

                    WorkflowOperationResult operation = await extension.ExecuteAsync(new WorkflowOperationRequest(
                        "profile", result.Executable!, result.Arguments, node.WorkingDirectory,
                        MergeEnvironment(toolchain, definition.Environment), definition.Options, output, definition.Id,
                        definition.Constraints?.CpuSet, definition.Constraints?.Profiler,
                        result.ExecutionConditions.GetValueOrDefault("cpuAffinityLauncher")), deadline.Token);
                    result.ExitCode = operation.ExitCode;
                    result.Outputs = new Dictionary<string, string>(operation.Outputs);
                    result.Profile = operation.Profile;
                    if (operation.Outputs.TryGetValue("backend", out string? selectedBackend))
                    {
                        result.ExecutionConditions["profilerBackend"] = selectedBackend;
                    }

                    if (operation.Outputs.TryGetValue("eventSource", out string? eventSource))
                    {
                        result.ExecutionConditions["profilerEventSource"] = eventSource;
                    }

                    result.ExperimentResult = operation.Status;
                    if (operation.Message is not null)
                    {
                        result.Error = operation.Message;
                    }
                }
                else
                {
                    if (definition.Kind == "invoke" && definition.HarnessDirectory is not null)
                    {
                        DagFlowHarnessSnapshot.RequireFresh(node.Target.BuildDirectory, definition.HarnessDirectory);
                    }

                    IReadOnlyDictionary<string, string> environment =
                        MergeEnvironment(toolchain, definition.Environment);
                    CompilerCacheMeasurement? cacheMeasurement = null;
                    if (compilerCache is not null && definition.Kind is "build" or "invoke")
                    {
                        await compilerCache.RequireConfiguredAsync(result.ObservedContext, deadline.Token);
                        cacheMeasurement = new(compilerCache, output, logStem, result.WorkingDirectory, environment);
                        await cacheMeasurement.StartAsync(deadline.Token);
                        environment = cacheMeasurement.Environment;
                    }

                    if (definition.ActionCache)
                    {
                        string cachedOutput = OutputPath(definition.Outputs[0]);
                        actionCache = WorkflowActionCache.Create(result, cachedOutput, environment,
                            manifestArtifacts?.SourceSnapshotId);
                        result.ActionDigest = actionCache.Key;
                        result.ActionCacheHit = await actionCache.TryRestoreAsync(deadline.Token);
                    }

                    if (result.ActionCacheHit == true)
                    {
                        result.Stdout = null;
                        result.Stderr = null;
                    }
                    else
                    {
                        result.ExitCode = await WorkflowProcessDispatcher.RunAsync(result,
                            environment, output, deadline.Token,
                            elapsed => Console.Error.WriteLine(
                                $"[CMakeWorkflow] RUNNING {result.Id} {elapsed:hh\\:mm\\:ss} elapsed"));
                    }

                    if (cacheMeasurement is not null)
                    {
                        result.CompilerCache = await cacheMeasurement.FinishAsync(deadline.Token);
                    }
                }

                result.Status = result.ActionCacheHit == true || result.ExitCode == 0 ? "succeeded" : "failed";
                if (result.ExitCode is not null and not 0)
                {
                    result.Error ??= $"Process exited with code {result.ExitCode}.";
                }

                // The command's result remains factual even if subsequent context
                // validation rejects the node and blocks dependent execution.
                if (definition.Kind is "run" or "ctest" or "invoke")
                {
                    result.ExperimentResult = result.ActionCacheHit == true ? "cache-hit" : result.Status;
                }

                if (definition.Kind == "build")
                {
                    int nativeExitCode = result.ExitCode ??
                                         throw new InvalidOperationException("Native build returned no exit code.");
                    result.BuildVerification = new(target, nativeExitCode == 0 ? "BackendSucceeded" : "BackendFailed",
                        nativeExitCode, result.ObservedContext.IndexFile,
                        GenerationObservation.From(result.ObservedContext));
                    if (result.ExitCode == 0)
                    {
                        result.ObservationAfter =
                            await CMakeInspection.InspectAsync(target.BuildDirectory, deadline.Token);
                        if (compilerCache is not null)
                        {
                            await compilerCache.RequireConfiguredAsync(result.ObservationAfter, deadline.Token);
                        }

                        result.BuildVerification = result.BuildVerification with
                        {
                            ObservationIndex = result.ObservationAfter.IndexFile,
                            Generation = GenerationObservation.From(result.ObservationAfter)
                        };
                        result.SessionAfter = session.Observe(node.Requested, result.ObservationAfter, "AfterBuild");
                        // Classify actual target/configuration conflicts before applying
                        // provenance policy; a new generation alone is not a mismatch.
                        CMakeTargetRef after = CMakeInspection.Resolve(
                            BuildContextSession.ResolutionRequest(node.Requested) with
                            {
                                ProvenancePolicy = "allowUnverified"
                            }, result.ObservationAfter, target.Target);
                        if (after != target)
                        {
                            throw new InvalidOperationException(
                                "Build regenerated a different configuration; dependent execution is blocked.");
                        }

                        NativeTargetObservation builtTarget =
                            CMakeInspection.RequireTarget(result.ObservationAfter, after);
                        NativeTargetObservation beforeTarget =
                            CMakeInspection.RequireTarget(result.ObservedContext, target);
                        if (builtTarget.Type != beforeTarget.Type || builtTarget.Executable != beforeTarget.Executable)
                        {
                            throw new InvalidOperationException(
                                "Build regenerated a different target type or artifact path; dependent execution is blocked.");
                        }

                        session.Validate(node.Requested, result.ObservationAfter);
                        if (snapshotExecutable && builtTarget.Type == "EXECUTABLE" &&
                            builtTarget.Executable is { } executable
                            && File.Exists(executable))
                        {
                            string sha = await HashExecutableAsync(executable, deadline.Token);
                            result.Artifact = new ArtifactReference(definition.Id, target, executable,
                                sha, "VerifiedAfterBuild");
                            result.ExecutableSha256 = sha;
                        }
                    }
                }
                else if (definition.Kind == "invoke" && result.ExitCode == 0)
                {
                    result.ObservationAfter = await CMakeInspection.InspectAsync(target.BuildDirectory, deadline.Token);
                    result.SessionAfter = session.Observe(node.Requested, result.ObservationAfter, "AfterInvoke");
                    CMakeTargetRef after = CMakeInspection.Resolve(
                        BuildContextSession.ResolutionRequest(node.Requested) with
                        {
                            ProvenancePolicy = "allowUnverified"
                        }, result.ObservationAfter, target.Target);
                    if (after != target)
                    {
                        throw new InvalidOperationException(
                            "Invoke regenerated a different configuration; dependent execution is blocked.");
                    }

                    session.Validate(node.Requested, result.ObservationAfter);
                    // Only attach measurements after the CLI's provenance checks pass.
                    if (definition.HarnessDirectory is not null)
                    {
                        result.Outputs = await DagFlowHarnessSnapshot.CaptureAsync(
                            node.Target.BuildDirectory, definition.HarnessDirectory, output, definition.Id,
                            deadline.Token);
                    }
                    else if (result.Stdout is not null && result.StartedAt is { } invokedAt)
                    {
                        result.Outputs = await DagFlowHarnessSnapshot.CaptureReportedAsync(
                            node.Target.BuildDirectory, Path.Combine(output, result.Stdout),
                            output, definition.Id, invokedAt, deadline.Token);
                    }
                }
            }

            if (result.Status == "succeeded")
            {
                foreach (WorkflowArtifactEvidence? evidence in result.DeclaredArtifacts.Where(x => x.Role == "input"))
                {
                    manifestArtifacts?.RequireUnredirected(evidence.Path);
                    if (await WorkflowArtifacts.HashAsync(evidence.Path, deadline.Token) != evidence.Sha256)
                    {
                        throw new InvalidDataException(
                            $"{definition.Id}: input changed during execution: {evidence.Path}");
                    }
                }

                foreach (WorkflowArtifactOutput declared in definition.Outputs)
                {
                    string path = OutputPath(declared);
                    if (manifestArtifacts is not null && declared.Root == "manifest" && !File.Exists(path))
                    {
                        throw new InvalidDataException($"Mapped manifest output must be a file: {path}");
                    }

                    string sha = await WorkflowArtifacts.HashAsync(path, deadline.Token);
                    result.DeclaredArtifacts.Add(new(declared.Name, path, sha, "output"));
                    if (actionCache is not null && result.ActionCacheHit == false)
                    {
                        await actionCache.PublishAsync(sha, deadline.Token);
                    }
                }

                if (definition.Metrics is { } metrics)
                {
                    result.Metrics = await BenchmarkMetricExtractor.ReadAsync(
                        metrics, Path.Combine(output, result.Stdout!), deadline.Token);
                }
            }
        }
        catch (MissingWorkflowToolException error)
        {
            result.Status = "needs_attention";
            result.Error = error.Message;
        }
        catch (OperationCanceledException)
        {
            result.Status = ct.IsCancellationRequested ? "canceled" : "failed";
            result.Error = ct.IsCancellationRequested
                ? "Canceled."
                : $"Timed out after {definition.TimeoutSeconds} seconds.";
            if (definition.Kind is "run" or "profile" or "ctest" or "invoke" && result.Executable is not null)
            {
                result.ExperimentResult = ct.IsCancellationRequested ? "canceled" : "timedOut";
            }
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            result.Status = "failed";
            result.Error = error.Message;
            // Preserve the factual process result if later provenance or snapshot
            // validation rejects the node after the command has completed.
            if (definition.Kind is "run" or "profile" or "ctest" or "invoke"
                && result.ExperimentResult == "NotRun")
            {
                result.ExperimentResult = "failed";
            }
        }
#pragma warning restore CA1031


        result.SessionAfter ??= session.State(node.Requested,
            result.ObservationAfter ?? result.ObservedContext ?? node.Observed);
        result.FinishedAt = DateTimeOffset.UtcNow;
        result.DurationSeconds = timer.Elapsed.TotalSeconds;
        return result;
    }

    // Snapshot replay is a buildless extension node. Hash checks bracket the
    // external capture and the runner persists its running intent before entry.
    private static async Task<NodeResult> ExecuteFormatCheckAsync(PlannedNode node, NodeResult result, string output,
        Stopwatch timer, CancellationToken deadline, CancellationToken ct)
    {
        List<string> arguments = node.Definition.Arguments;
        FormatRequest request = new(node.WorkingDirectory)
        {
            Languages = arguments.FirstOrDefault() switch
            {
                "cmake" => FormatLanguage.CMake,
                "cpp" => FormatLanguage.Cpp,
                _ => FormatLanguage.All
            },
            ToolPolicy = arguments.Count == 2 ? ToolResolutionPolicy.ManagedOnly : ToolResolutionPolicy.AllowSystem,
            Jobs = 1,
            ReadGuard = node.ReadGuard
        };
        try
        {
            FormatResult report = await SourceFormatting.RunAsync(request, deadline);
            await using (FileStream log = new(Path.Combine(output, result.Stdout!), FileMode.CreateNew,
                             FileAccess.Write, FileShare.Read))
            {
                await System.Text.Json.JsonSerializer.SerializeAsync(log, report, FormatReportJson.Default.FormatResult,
                    CancellationToken.None);
            }

            result.Stderr = null;
            result.ExitCode = report.Status == FormatStatus.Cancelled && !ct.IsCancellationRequested
                ? 2
                : report.ExitCode;
            result.Status = result.ExitCode switch
            {
                0 => "succeeded",
                130 => "canceled",
                _ => "failed"
            };
            if (result.ExitCode != 0)
            {
                result.Error = report.Status == FormatStatus.Cancelled && !ct.IsCancellationRequested
                    ? "Formatting check timed out."
                    : $"Formatting check: {report.Status}.";
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            result.Status = "failed";
            result.Error = error.Message;
        }

        result.FinishedAt = DateTimeOffset.UtcNow;
        result.DurationSeconds = timer.Elapsed.TotalSeconds;
        return result;
    }

    private static async Task<NodeResult> ExecuteProfileSnapshotAsync(PlannedNode node, NodeResult result,
        IWorkflowOperationExecutor? extension, string output, Stopwatch timer,
        CancellationToken deadline, CancellationToken cancellationToken)
    {
        WorkflowNode definition = node.Definition;
        result.Executable = definition.SnapshotExecutable;
        result.Arguments = [.. definition.Arguments];
        try
        {
            if (extension is null || !extension.Supports("profile"))
            {
                throw new InvalidOperationException("Profile executor is unavailable.");
            }

            result.ExecutionConditions = WorkflowExecutionAdmission.Require(definition.Constraints);
            string expected = definition.SnapshotSha256!;
            string actual = await HashExecutableAsync(result.Executable!, deadline);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Replay executable changed before profiler dispatch.");
            }

            result.ExecutableSha256 = actual;
            WorkflowOperationResult captured = await extension.ExecuteAsync(new WorkflowOperationRequest(
                "profile", result.Executable!, result.Arguments, node.WorkingDirectory,
                definition.Environment, definition.Options, output, definition.Id,
                definition.Constraints?.CpuSet, definition.Constraints?.Profiler,
                result.ExecutionConditions.GetValueOrDefault("cpuAffinityLauncher")), deadline);
            result.ExitCode = captured.ExitCode;
            result.Outputs = new Dictionary<string, string>(captured.Outputs);
            result.Profile = captured.Profile;
            result.ExperimentResult = captured.Status;
            result.Error = captured.Message;
            // Even a successful profiler result is invalid if the original binary
            // was replaced while the capture was in progress.
            if (!string.Equals(await HashExecutableAsync(result.Executable!, deadline), expected,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Replay executable changed during profiler capture.");
            }

            result.Artifact = new ArtifactReference(definition.Id, node.Target,
                result.Executable!, actual, "VerifiedSnapshot");
            result.Status = captured.ExitCode == 0 ? "succeeded" : "failed";
            if (captured.ExitCode != 0)
            {
                result.Error ??= $"Profiler exited with code {captured.ExitCode}.";
            }
        }
        catch (OperationCanceledException)
        {
            result.Status = cancellationToken.IsCancellationRequested ? "canceled" : "failed";
            result.Error = cancellationToken.IsCancellationRequested ? "Canceled." : "Profile replay timed out.";
            result.ExperimentResult = cancellationToken.IsCancellationRequested ? "canceled" : "timedOut";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                          or InvalidOperationException or ArgumentException or NotSupportedException
                                          or MissingWorkflowToolException)
        {
            result.Status = "failed";
            result.Error = error.Message;
            result.ExperimentResult = "failed";
        }

        result.FinishedAt = DateTimeOffset.UtcNow;
        result.DurationSeconds = timer.Elapsed.TotalSeconds;
        return result;
    }

    /// <summary>Records configure invocation evidence around explicit native configuration and identity verification.</summary>
    /// <remarks>
    /// Requires a source directory and caller-owned tree session. Writes Attempted provenance before File API
    /// query creation and process launch. Native success records Succeeded, then observed index identity is saved
    /// and validated; exceptions can rewrite Attempted to Interrupted or Succeeded to Rejected.
    /// Provenance writes do not use the durable runner checkpoint protocol and are not canceled by the node token.
    /// A provenance-write failure can propagate and replace the original exception; native/tree effects are not undone.
    /// </remarks>
    private static async Task ConfigureAsync(PlannedNode node, NodeResult result, BuildContextSession session,
        string output, WorkflowToolchainRuntime? toolchain, CompilerCacheProfile? compilerCache,
        EvaluatedVariant? variant, CancellationToken ct)
    {
        RequestedBuildContext request = node.Requested;
        if (request.SourceDirectory is null || !Directory.Exists(request.SourceDirectory))
        {
            throw new InvalidOperationException("Configure requires an existing context.sourceDirectory.");
        }

        // Context paths are explicit CLI arguments; CMake interprets the named preset.
        // No cache variables, preset inheritance or toolchain rules are reconstructed.
        _ = Directory.CreateDirectory(request.BuildDirectory);
        result.Configure = new ConfigureProvenance
        {
            BuildDirectory = request.BuildDirectory,
            SourceDirectory = request.SourceDirectory,
            Preset = request.ConfigurePreset,
            BuildVariantId = variant?.Id
        };
        result.Executable = toolchain?.CMake ?? result.ObservedContext?.CMakeExecutable ?? "cmake";
        result.WorkingDirectory = request.SourceDirectory;
        result.Arguments = [];
        if (request.ConfigurePreset is not null)
        {
            if (toolchain is not null)
            {
                throw new InvalidOperationException(
                    "Explicit toolchain and configurePreset cannot be combined without verifying preset compiler selection.");
            }

            result.Arguments.AddRange(["--preset", request.ConfigurePreset]);
        }
        else if (toolchain is not null)
        {
            result.Arguments.AddRange([
                "-G", toolchain.Generator,
                "-DCMAKE_CXX_COMPILER:FILEPATH=" + toolchain.Compiler
            ]);
            if (toolchain.CCompiler is not null)
            {
                result.Arguments.Add("-DCMAKE_C_COMPILER:FILEPATH=" + toolchain.CCompiler);
            }

            if (toolchain.LinuxCompiler is { } linux)
            {
                result.Arguments.AddRange([
                    "-DCMAKE_SYSROOT:PATH=" + linux.Sysroot,
                    "-DCMAKE_C_COMPILER_TARGET:STRING=" + linux.TargetTriple,
                    "-DCMAKE_CXX_COMPILER_TARGET:STRING=" + linux.TargetTriple,
                    "-DCMAKE_LINKER:FILEPATH=" + linux.Linker,
                    "-DCMAKE_AR:FILEPATH=" + linux.Archiver,
                    "-DCMAKE_RANLIB:FILEPATH=" + linux.Ranlib,
                    "-DCMAKE_C_FLAGS_INIT:STRING=" + linux.DriverFlags,
                    "-DCMAKE_CXX_FLAGS_INIT:STRING=" + linux.DriverFlags,
                    "-DCMAKE_FIND_ROOT_PATH_MODE_INCLUDE:STRING=ONLY",
                    "-DCMAKE_FIND_ROOT_PATH_MODE_LIBRARY:STRING=ONLY",
                    "-DCMAKE_FIND_ROOT_PATH_MODE_PACKAGE:STRING=ONLY"
                ]);
            }

            if (toolchain.AppleArchitecture is not null || toolchain.EnvironmentProfileId == "macos-appleclang")
            {
                result.Arguments.AddRange([
                    "-DCMAKE_OSX_SYSROOT:PATH=" + toolchain.Sdk,
                    "-DCMAKE_OSX_ARCHITECTURES:STRING=" + (toolchain.AppleArchitecture ?? "arm64")
                ]);
                if (toolchain.AppleDeploymentTarget is not null)
                {
                    result.Arguments.Add("-DCMAKE_OSX_DEPLOYMENT_TARGET:STRING=" + toolchain.AppleDeploymentTarget);
                }
            }

            if (toolchain.Vcpkg is { } vcpkg)
            {
                result.Arguments.AddRange([
                    "-DCMAKE_TOOLCHAIN_FILE:FILEPATH=" + vcpkg.VcpkgToolchain,
                    "-DVCPKG_CHAINLOAD_TOOLCHAIN_FILE:FILEPATH=" + vcpkg.ChainloadToolchain,
                    "-DVCPKG_MANIFEST_DIR:PATH=" + vcpkg.ManifestRoot,
                    "-DVCPKG_INSTALLED_DIR:PATH=" + vcpkg.InstalledDirectory,
                    "-DVCPKG_TARGET_TRIPLET:STRING=" + vcpkg.Triplet,
                    "-DVCPKG_HOST_TRIPLET:STRING=" + vcpkg.Triplet,
                    "-DVCPKG_MANIFEST_MODE:BOOL=ON",
                    "-DVCPKG_MANIFEST_INSTALL:BOOL=OFF"
                ]);
                if (vcpkg.NativeKit)
                {
                    string hook = await NativeVcpkgProjectHook.PrepareAsync(request.BuildDirectory, ct);
                    result.Arguments.Add("-DCMAKE_PROJECT_INCLUDE:FILEPATH=" + hook);
                }
            }

            if (toolchain.RequireConfiguredFingerprint)
            {
                result.Arguments.Add("-D" + WorkflowToolchainAdmission.FingerprintProperty + ":INTERNAL=" +
                                     toolchain.Fingerprint);
            }

            if (toolchain.Ninja is not null)
            {
                result.Arguments.Add("-DCMAKE_MAKE_PROGRAM:FILEPATH=" + toolchain.Ninja);
            }
        }

        result.Arguments.AddRange(["-S", request.SourceDirectory, "-B", request.BuildDirectory]);
        if (variant is not null)
        {
            if (toolchain is null)
            {
                result.Arguments.AddRange(["-G", variant.Environment.Generator]);
            }

            result.Arguments.AddRange(BuildVariantConfiguration.CacheArguments(variant));
        }

        if (compilerCache is not null)
        {
            result.Arguments.AddRange([
                "-DCMAKE_C_COMPILER_LAUNCHER:FILEPATH=" + compilerCache.Executable,
                "-DCMAKE_CXX_COMPILER_LAUNCHER:FILEPATH=" + compilerCache.Executable
            ]);
        }

        result.Configure.Executable = result.Executable;
        result.Configure.WorkingDirectory = result.WorkingDirectory;
        result.Configure.Arguments = [.. result.Arguments];
        await CMakeInspection.WriteProvenanceAsync(request.BuildDirectory, result.Configure);
        try
        {
            string query = Path.Combine(request.BuildDirectory, ".cmake", "api", "v1", "query",
                "client-cmake-workflow");
            _ = Directory.CreateDirectory(query);
            foreach (string? kind in new[] { "codemodel-v2", "cache-v2", "toolchains-v1" })
            {
                await File.WriteAllTextAsync(Path.Combine(query, kind), "", ct);
            }

            IReadOnlyDictionary<string, string> environment =
                MergeEnvironment(toolchain, new Dictionary<string, string>());
            result.ExitCode = await WorkflowProcessDispatcher.RunAsync(result,
                compilerCache?.EnvironmentFor(environment) ?? environment, output, ct,
                elapsed => Console.Error.WriteLine(
                    $"[CMakeWorkflow] RUNNING {result.Id} {elapsed:hh\\:mm\\:ss} elapsed"));
            result.Configure.ExitCode = result.ExitCode;
            result.Configure.State = result.ExitCode == 0 ? "Succeeded" : "Failed";
            await CMakeInspection.WriteProvenanceAsync(request.BuildDirectory, result.Configure);
            result.ObservationAfter = await CMakeInspection.InspectAsync(request.BuildDirectory, ct);
            result.Configure.IndexFile = result.ObservationAfter.IndexFile;
            result.Configure.IndexHash = result.ObservationAfter.IndexHash;
            await CMakeInspection.WriteProvenanceAsync(request.BuildDirectory, result.Configure);
            result.ObservationAfter = await CMakeInspection.InspectAsync(request.BuildDirectory, ct);
            result.Status = result.ExitCode == 0 ? "succeeded" : "failed";
            if (result.ExitCode != 0)
            {
                result.Error = $"Configure exited with code {result.ExitCode}.";
            }
            else
            {
                // Verify requested selection against the new observation; never silently
                // replace a requested Debug/Release configuration with the generated one.
                CMakeInspection.ValidateIdentity(request, result.ObservationAfter);
                if (variant is not null)
                {
                    BuildVariantConfiguration.VerifyTree(request.BuildDirectory, variant, required: true);
                }

                if (toolchain?.RequireConfiguredFingerprint == true)
                {
                    WorkflowToolchainAdmission.ValidateBuildTree(request.BuildDirectory, toolchain);
                }

                if (compilerCache is not null)
                {
                    await compilerCache.RequireConfiguredAsync(result.ObservationAfter, ct);
                }

                if (request.Configuration is not null || result.ObservationAfter.MultiConfig == false)
                {
                    result.Configuration = CMakeInspection.Resolve(request, result.ObservationAfter).Configuration;
                }

                session.Configured(request, result.ObservationAfter);
            }
        }
        catch
        {
            if (result.Configure.State is "Attempted" or "Succeeded")
            {
                result.Configure.State = result.Configure.State == "Attempted" ? "Interrupted" : "Rejected";
                await CMakeInspection.WriteProvenanceAsync(request.BuildDirectory, result.Configure);
            }

            throw;
        }
    }

    internal static async Task<string> HashExecutableAsync(string executable, CancellationToken ct)
    {
        await using FileStream file = File.OpenRead(executable);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
    }

    private static IReadOnlyDictionary<string, string> MergeEnvironment(WorkflowToolchainRuntime? toolchain,
        IReadOnlyDictionary<string, string> overrides)
    {
        if (toolchain is null)
        {
            return overrides;
        }

        Dictionary<string, string> values =
            toolchain.Variables.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        // A run recipe may override application variables, but not silently
        // replace the compiler/SDK activation promised by its build context.
        HashSet<string> protectedKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "PATH", "INCLUDE", "LIB", "LIBPATH", "VCToolsInstallDir", "VCINSTALLDIR",
            "WindowsSdkDir", "WindowsSDKVersion", "VSCMD_ARG_HOST_ARCH", "VSCMD_ARG_TGT_ARCH"
        };
        if (toolchain.RequireConfiguredFingerprint)
        {
            protectedKeys.UnionWith(toolchain.Variables.Keys);
        }

        foreach (KeyValuePair<string, string> entry in overrides)
        {
            if (protectedKeys.Contains(entry.Key) && (!values.TryGetValue(entry.Key, out string? current)
                                                      || !string.Equals(current, entry.Value,
                                                          StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Run override conflicts with bound toolchain environment: " +
                                                    entry.Key);
            }

            values[entry.Key] = entry.Value;
        }

        return values;
    }
}