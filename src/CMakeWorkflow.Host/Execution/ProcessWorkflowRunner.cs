using System.Diagnostics;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core.Execution;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Core.Processes;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Execution;

internal sealed record ProcessRunPersistence(DurableAcceptanceStore Store, string OperationId);

// Actual non-CMake domain consumer of ExecutionScheduler, DurableByteWriter
// and WorkflowProcessBackend. Only this adapter knows the process manifest and
// report; the neutral scheduler never writes domain state.
/// <summary>Adapts the neutral scheduler to process-domain reports, logs and child execution.</summary>
/// <remarks>
/// Caller owns durable acceptance, results reservation and one-way dispatch authorization. This runner owns the
/// exclusive run lease, mutable report and journal for the duration of execution. It does not finalize ledger state.
/// Checkpoints are authoritative; the event journal is a best-effort projection. No external process starts before
/// the complete running-intent batch is durably saved and the caller confirmation callback succeeds.
/// </remarks>
internal static class ProcessWorkflowRunner
{
    /// <summary>Runs an authorized process graph, or one explicitly admitted recovery attempt.</summary>
    /// <remarks>
    /// Requires a validated graph and positive jobs. Saves safety checkpoints with CancellationToken.None, even when
    /// execution is canceled; cancellation does not undo persisted intent. A failed persistence/gate prevents its batch dispatch.
    /// Resume rechecks exact checkpoint bytes under the run lease and permanently claims before changing report state.
    /// Only nodes validated as never admitted are reset; successful results and their original logs are retained.
    /// Scheduler exceptions can be projected into report.Error; remaining running nodes become outcome_unknown.
    /// Final checkpoint failure can still throw, so a returned code and ledger finalization remain separate boundaries.
    /// </remarks>
    /// <param name="manifest">Validated immutable process graph.</param>
    /// <param name="snapshotSha256">Accepted snapshot hash to embed in every checkpoint.</param>
    /// <param name="paths">Authorized workspace policy for run and working-directory paths.</param>
    /// <param name="output">Host run directory, exclusively leased here; must exist for resume.</param>
    /// <param name="jobs">Positive maximum concurrently admitted nodes.</param>
    /// <param name="confirmDispatch">Caller gate binding the newly persisted running checkpoint before any process in the batch starts.</param>
    /// <param name="resume">Whether to recover an existing, explicitly admitted run.</param>
    /// <param name="expectedCheckpointSha256">Required exact checkpoint hash for resume; unused for a new run.</param>
    /// <param name="claimResume">Permanent attempt claim callback required for resume; invoked under the run lease before report mutation.</param>
    /// <param name="cancellationToken">Host execution lifetime token; not the RPC token that submitted durable work.</param>
    /// <param name="persistence">Ledger publication context for a native process run.</param>
    /// <returns>0 for success, 1 for failure, 130 for cancellation, or 4 for unresolved outcome; persistence failures may throw.</returns>
    internal static async Task<int> RunAsync(ProcessWorkflowManifest manifest, string snapshotSha256,
        WorkspaceReadPaths paths, string output, int jobs, Func<Task> confirmDispatch, bool resume = false,
        string? expectedCheckpointSha256 = null,
        Func<Task>? claimResume = null, ProcessRunPersistence? persistence = null,
        CancellationToken cancellationToken = default)
    {
        if (resume && !Directory.Exists(output))
        {
            throw new DirectoryNotFoundException(output);
        }

        _ = paths.Require(output);
        _ = Directory.CreateDirectory(output);
        await using FileStream runLease = new(paths.Require(Path.Combine(output, ".workflow-run.lock")),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        ProcessOperationReport report;
        if (resume)
        {
            byte[] bytes;
            if (persistence is { } native)
            {
                bytes = native.Store.ReadProcessCheckpoint(native.OperationId, output);
            }
            else
            {
                string file = paths.Require(Path.Combine(output, "run.json"));
                paths.Read(file);
                bytes = await File.ReadAllBytesAsync(file, cancellationToken);
            }

            if (ProcessWorkflowRecovery.Hash(bytes) != expectedCheckpointSha256)
            {
                throw new InvalidOperationException("resume_checkpoint_changed");
            }

            ProcessCheckpointEvidenceCodec codec = persistence?.Store.ProcessEvidenceCodec ??
                                                   ProcessCheckpointEvidenceCodec.Instance;
            _ = codec.ForResume(bytes);
            report = codec.Read(bytes);
            ProcessWorkflowRecovery.ValidatePlan(report, manifest, snapshotSha256, paths, output);
            await RecoveryFaults.HitAsync("process-before-resume-claim", null, cancellationToken);
            if (claimResume is null)
            {
                throw new InvalidOperationException("resume_claim_required");
            }

            await claimResume();
            await RecoveryFaults.HitAsync("process-after-resume-claim", null, cancellationToken);
            report.ResumeCount++;
            report.RecoveryPhase = "resuming";
            report.Status = "running";
            report.Error = null;
            report.FinishedAt = null;
            foreach (ProcessNodeReport? node in report.Nodes.Where(ProcessCheckpointEvidenceCodec.Eligible))
            {
                node.Status = "pending";
                node.Error = null;
            }
        }
        else
        {
            report = new ProcessOperationReport
            {
                SnapshotSha256 = snapshotSha256,
                Nodes =
                [
                    .. manifest.Nodes.Select(n => new ProcessNodeReport
                        { Id = n.Id, Dependencies = n.Dependencies ?? [] })
                ]
            };
        }

        Dictionary<string, ProcessNodeReport> states = report.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        Dictionary<string, int> index = manifest.Nodes.Select((node, i) => (node.Id, i))
            .ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        Dictionary<string, int> reportIndex = Enumerable.Range(0, report.Nodes.Count)
            .ToDictionary(i => report.Nodes[i].Id, StringComparer.Ordinal);
        SortedSet<int> dirty = [];
        ExecutionResourceCatalog resourceCatalog = new();
        ExecutionPlan<ProcessWorkflowNode> graph = new(manifest.Nodes
            .Where(n => states[n.Id].Status is not ("failed" or "canceled")).Select(n =>
                new ExecutionNode<ProcessWorkflowNode>(n.Id, n.Dependencies ?? [], n.Exclusive || n.Docker is not null, n)).ToList());
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (persistence is null)
        {
            _ = paths.Require(Path.Combine(output, "events.jsonl"));
        }

        await using ProcessEventJournal journal = persistence is { } durable
            ? ProcessEventJournal.OpenNative(output, resume, report,
                durable.Store.LastWorkflowEventSequence(durable.OperationId),
                events => _ = durable.Store.SaveProcessCheckpoint(durable.OperationId, report, events: events))
            : await ProcessEventJournal.OpenAsync(output, resume);

        async Task Persist(bool incremental = false)
        {
            // A write-ahead safety commit must not be interrupted by a client
            // cancellation after dispatch intent has entered the report.
            if (persistence is null)
            {
                byte[] bytes = DurableAcceptanceStore.ProjectProcessReport(report);
                string file = paths.Require(Path.Combine(output, "run.json"));
                _ = paths.Require(file + ".tmp");
                await DurableByteWriter.WriteAsync(file, bytes, CancellationToken.None);
            }

            await journal.PublishAsync(report, incremental ? dirty : null);
            dirty.Clear();
        }

        await Persist();
        try
        {
            await ExecutionScheduler.RunAsync(graph, jobs, stop,
                new ExecutionSchedulerHooks<ProcessWorkflowNode, ProcessNodeReport, int>
                {
                    GetStatus = id => states[id].Status switch
                    {
                        "succeeded" => ExecutionStatus.Succeeded,
                        "failed" => ExecutionStatus.Failed,
                        "blocked" => ExecutionStatus.Blocked,
                        "canceled" => ExecutionStatus.Canceled,
                        "needs_attention" => ExecutionStatus.NeedsAttention,
                        "running" => ExecutionStatus.Running,
                        "outcome_unknown" => ExecutionStatus.OutcomeUnknown,
                        _ => ExecutionStatus.Pending
                    },
                    Conflicts = static (_, _) => false,
                    ResourceIds = node => (node.Payload.Resources ?? []).Select(resource =>
                        resourceCatalog.Intern("named", resource, StringComparer.Ordinal)),
                    MarkCanceled = node =>
                    {
                        states[node.Id].Status = "canceled";
                        _ = dirty.Add(reportIndex[node.Id]);
                    },
                    MarkBlocked = node =>
                    {
                        states[node.Id].Status = "blocked";
                        _ = dirty.Add(reportIndex[node.Id]);
                    },
                    BeforeReserve = (node, token) => RecoveryFaults.HitAsync("process-before-reserve", node.Id, token),
                    Reserve = node =>
                    {
                        ProcessNodeReport state = states[node.Id];
                        state.Status = "running";
                        _ = dirty.Add(reportIndex[node.Id]);
                        state.StartedAt = DateTimeOffset.UtcNow;
                        string stem = "process_" +
                                      index[node.Id].ToString("D4", System.Globalization.CultureInfo.CurrentCulture) +
                                      (resume ? ".resume-" + report.ResumeCount : "");
                        state.Stdout = stem + ".stdout.log";
                        state.Stderr = stem + ".stderr.log";
                        return index[node.Id];
                    },
                    PersistCheckpoint = () => Persist(incremental: true),
                    ConfirmDispatch = async token =>
                    {
                        await RecoveryFaults.HitAsync("process-checkpoint-before-confirm", null, token);
                        await confirmDispatch();
                        await RecoveryFaults.HitAsync("process-checkpoint-confirmed", null, token);
                    },
                    BeforeExecute = (node, token) => RecoveryFaults.HitAsync("process-before-spawn", node.Id, token),
                    Execute = (node, reservation, token) => ExecuteNodeAsync(node.Payload,
                        states[node.Id], manifest, states, paths, output, persistence, report.ResumeCount, token,
                        cancellationToken),
                    AfterExecute = (node, token) => RecoveryFaults.HitAsync("process-child-completed", node.Id, token),
                    Complete = (node, completed) =>
                    {
                        Apply(states[node.Id], completed);
                        _ = dirty.Add(reportIndex[node.Id]);
                    },
                    DrainInFlight = (node, completed) => Apply(states[node.Id], completed)
                }, cancellation: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            foreach (ProcessNodeReport? state in report.Nodes.Where(x => x.Status == "pending"))
            {
                state.Status = "canceled";
            }
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            report.Error = error.Message;
            foreach (ProcessNodeReport? state in report.Nodes.Where(x => x.Status == "pending"))
            {
                state.Status = "blocked";
                state.Error = "Execution infrastructure failed: " + error.Message;
            }
        }
#pragma warning restore CA1031

        report.FinishedAt = DateTimeOffset.UtcNow;
        if (report.Nodes.Any(x => x.Status is "running" or "outcome_unknown"))
        {
            foreach (ProcessNodeReport? state in report.Nodes.Where(x => x.Status == "running"))
            {
                state.Status = "outcome_unknown";
            }

            report.Status = "outcome_unknown";
        }
        else
        {
            report.Status = cancellationToken.IsCancellationRequested
                ? "canceled"
                : report.Error is null && report.Nodes.All(x => x.Status == "succeeded")
                    ? "succeeded"
                    : "failed";
        }

        report.RecoveryPhase = report.Status == "outcome_unknown" ? "interrupted" : "finished";
        await RecoveryFaults.HitAsync("process-before-terminal-checkpoint", null, cancellationToken);
        await Persist();
        return report.Status switch { "succeeded" => 0, "canceled" => 130, "outcome_unknown" => 4, _ => 1 };
    }

    private static void Apply(ProcessNodeReport state, ProcessNodeReport result)
    {
        state.Status = result.Status;
        state.Error = result.Error;
        state.ExitCode = result.ExitCode;
        state.ProcessResources = result.ProcessResources;
        state.Artifacts = result.Artifacts;
        state.ActionCacheKey = result.ActionCacheKey;
        state.FinishedAt = result.FinishedAt;
    }

    /// <summary>Executes one admitted process with new log files and a node deadline.</summary>
    /// <remarks>
    /// Owns log destinations until the process backend returns or throws; the backend owns child/pump cleanup.
    /// Opening logs can occur before the pre-start cancellation check. Cancellation is projected as canceled only
    /// when the outer execution token is canceled; other cancellation is classified as failure. Other exceptions
    /// become failed node diagnostics. Such projection is not independent proof that orphan descendants have stopped.
    /// </remarks>
    /// <param name="node">Validated immutable launch definition.</param>
    /// <param name="state">Reserved report state supplying unique log names; not mutated by this worker.</param>
    /// <param name="manifest">Validated workflow, including declared dependency edges.</param>
    /// <param name="reports">Verified reports for completed dependencies.</param>
    /// <param name="paths">Workspace authorization policy.</param>
    /// <param name="output">Run directory for create-new log destinations.</param>
    /// <param name="stop">Scheduler stop token, linked to the per-node timeout.</param>
    /// <param name="requestCancellation">Outer Host execution token used to classify cancellation; despite the name, durable callers do not pass an RPC token.</param>
    /// <param name="persistence">Optional native lifecycle sink.</param>
    /// <param name="attempt">Durable attempt number for this node.</param>
    private static async Task<ProcessNodeReport> ExecuteNodeAsync(ProcessWorkflowNode node,
        ProcessNodeReport state, ProcessWorkflowManifest manifest,
        IReadOnlyDictionary<string, ProcessNodeReport> reports,
        WorkspaceReadPaths paths, string output,
        ProcessRunPersistence? persistence, int attempt, CancellationToken stop, CancellationToken requestCancellation)
    {
        bool started = false;
        bool completed = false;
        bool unknown = false;
        ProcessStartInfo? launchInfo = null;
        NuGetRestoreHostCredentials? credentials = null;

        void Observe(WorkflowProcessBackend.LifecycleObservation evidence)
        {
            started |= evidence.Stage == WorkflowProcessBackend.LifecycleStage.Started;
            unknown |= evidence.Stage == WorkflowProcessBackend.LifecycleStage.OutcomeUnknown;
            try
            {
                if (evidence.Stage == WorkflowProcessBackend.LifecycleStage.Started)
                {
                    RecoveryFaults.HitAsync("process-after-spawn-before-observation", node.Id, CancellationToken.None)
                        .GetAwaiter().GetResult();
                }

                if (evidence.Stage == WorkflowProcessBackend.LifecycleStage.CompletionObserved)
                {
                    RecoveryFaults.HitAsync("process-after-exit-before-observation", node.Id, CancellationToken.None)
                        .GetAwaiter().GetResult();
                }

                using DurableAcceptanceStore lifecycle = new(paths.WorkspaceDirectory);
                lifecycle.AppendProcessLifecycle(persistence!.OperationId, node.Id, attempt, evidence);
                completed |= evidence.Stage is WorkflowProcessBackend.LifecycleStage.CompletionObserved
                    or WorkflowProcessBackend.LifecycleStage.TerminationConfirmed;
                if (evidence.Stage == WorkflowProcessBackend.LifecycleStage.IdentityObserved)
                {
                    RecoveryFaults.HitAsync("process-after-identity-observation", node.Id, CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
            }
            catch
            {
                unknown = true;
                throw;
            }
        }

        ProcessNodeReport result = new() { Id = node.Id, Status = "running" };
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (node.TimeoutSeconds is { } seconds)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        }

        try
        {
            if (node.Docker?.Backend == DockerBackend.EngineHttp)
            {
                await DockerHttpExecution.RunAsync(node, manifest, reports, paths, output, persistence, state, result,
                    deadline.Token);
                result.FinishedAt = DateTimeOffset.UtcNow;
                return result;
            }

            await using FileStream? dotnetLease = node.DotNet is null
                ? null
                : await AcquireDotNetLeaseAsync(paths, deadline.Token);

            DockerLaunch? docker = node.Docker is null ? null :
                await DockerProcessAdapter.PrepareAsync(node, manifest, reports, paths, output,
                    persistence?.OperationId ?? output, deadline.Token);
            ProcessStartInfo info = node.CMakeBuildDirectory is { } build
                ? new ProcessStartInfo("cmake")
                {
                    WorkingDirectory = paths.WorkspaceDirectory,
                    UseShellExecute = false,
                    ArgumentList = { "--build", paths.Require(Path.Combine(paths.WorkspaceDirectory, build)) }
                }
                : docker is not null
                ? docker.Info
                : node.DotNet is not null
                ? await DotNetProcessAdapter.PrepareAsync(node, manifest, reports, paths, output, state.Stdout!,
                    deadline.Token)
                : node.Node is null
                    ? PrepareLiteral(node, paths)
                    : await NodeProcessAdapter.PrepareAsync(node, paths, output, state.Stdout!, deadline.Token);
            launchInfo = info;
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            await using FileStream stdout = new(paths.Require(Path.Combine(output, state.Stdout!)), FileMode.CreateNew,
                FileAccess.Write, FileShare.Read);
            await using FileStream stderr = new(paths.Require(Path.Combine(output, state.Stderr!)), FileMode.CreateNew,
                FileAccess.Write, FileShare.Read);
            deadline.Token.ThrowIfCancellationRequested();
            if (node.DotNet is not null)
            {
                NuGetRestoreHostCredentials.StripInheritedCredentials(info);
                await DotNetProcessAdapter.VerifySdkResolutionAsync(node, info, deadline.Token);
            }

            ProcessArtifactEvidence? prerequisites = node.DotNet is { NativeAot: true } publish
                ? await DotNetNativePrerequisites.BindAsync(publish, info, paths, output, state.Stdout!, deadline.Token)
                : null;
            NodeActionCache? cache = node.Node is { Cache: true } ? NodeActionCache.Open(node, info, paths) :
                node.DotNet is { Cache: true }
                    ? await NodeActionCache.OpenDotNetAsync(node, info, paths, deadline.Token)
                    : null;
            bool hit = cache is not null && await cache.RestoreAsync(deadline.Token);
            DotNetNativeCapture? nativeProfile = null;
            if (hit)
            {
                result.Status = "succeeded";
                result.ExitCode = 0;
            }
            else
            {
                if (node.DotNet is { } restore && !restore.RestoreCredentials.IsDefaultOrEmpty)
                {
                    string? binding =
                        Environment.GetEnvironmentVariable(NuGetRestoreHostCredentials.BindingFileVariable);
#pragma warning disable CA2000 // Ownership is retained for exception redaction and disposed in the enclosing finally.
                    credentials =
                        await NuGetRestoreHostCredentials.BindAsync(restore, paths, info, binding, deadline.Token);
#pragma warning restore CA2000
                }

                await using NuGetCredentialRedactingStream? protectedOutput = credentials?.Protect(stdout);
                await using NuGetCredentialRedactingStream? protectedError = credentials?.Protect(stderr);
                using DockerCapture? capture = DockerCapture.For(node.Docker);
                WorkflowProcessBackend.Specification supervised = new(info, capture ?? protectedOutput ?? (Stream)stdout,
                    protectedError ?? (Stream)stderr,
                    resources => result.ProcessResources = resources, persistence is null ? null : Observe)
                {
                    StandardInput = docker?.Input ?? default
                };
                WorkflowProcessBackend.Outcome execution;
                if (node.DotNet?.Profile == DotNetDiagnosticProfile.Native)
                {
                    (execution, nativeProfile) = await DotNetNativeProfile.RunAsync(supervised, paths, output,
                        state.Stdout!,
                        node.TimeoutSeconds, deadline.Token);
                }
                else
                {
                    execution = await WorkflowProcessBackend.RunAsync(supervised, null, _ => { }, ct: deadline.Token);
                }

                if (protectedOutput is not null && protectedError is not null)
                {
                    await protectedOutput.CompleteAsync(deadline.Token);
                    await protectedError.CompleteAsync(deadline.Token);
                }

                result.ProcessResources = execution.Resources;
                result.ExitCode = execution.ExitCode;
                result.Status = execution.ExitCode == 0 && execution.StartError is null ? "succeeded" : "failed";
                result.Error = credentials?.Redact(execution.StartError?.Message) ?? execution.StartError?.Message ??
                    (execution.ExitCode != 0 ? "Process exited with code " + execution.ExitCode : null);
                bool responded = result.Status == "succeeded";
                if (!responded && execution is { StartError: null, ExitCode: int jobExit } && persistence is not null &&
                    node.Docker is { Backend: DockerBackend.Cli, Kind: DockerOperationKind.ComposeJob, CleanupOnExit: true } job)
                {
                    responded = await ComposeOwnership.ConfirmJobAsync(persistence, node.Id, job,
                        jobExit, deadline.Token);
                }

                capture?.Publish(stdout, node.Docker!, result, persistence?.OperationId ?? output);
                if (node.Docker is { Kind: DockerOperationKind.ComposeUp or DockerOperationKind.ComposeJob, CleanupOnExit: true } &&
                    responded && persistence is not null)
                {
                    ComposeOwnership.Acknowledge(persistence, node.Id);
                }

                if (node.Docker is not null && result.Status == "succeeded")
                {
                    await stdout.FlushAsync(deadline.Token);
                    result.Artifacts = [await DockerCapture.PublishEvidenceAsync(paths, output, state.Stdout!,
                        deadline.Token)];
                }
            }

            if (node.Node is { } provider)
            {
                NodeArtifactPublication published = await NodeArtifactPublisher.PublishAsync(provider, paths, output,
                    state.Stdout!,
                    result.Status == "succeeded", deadline.Token);
                result.Artifacts = published.Evidence;
                if (published.Error is { } error)
                {
                    result.Status = "failed";
                    result.Error = result.Error is null ? error : result.Error + " " + error;
                }
                else if (cache is not null && result.Status == "succeeded")
                {
                    if (hit)
                    {
                        result.ActionCacheKey = cache.Key;
                    }
                    else
                    {
                        await cache.PublishAsync(paths.Require(Path.Combine(output, result.Artifacts[0].Leaf)),
                            result.Artifacts[0].Sha256, deadline.Token);
                    }
                }
            }
            else if (node.DotNet is { } dotnetProvider)
            {
                NodeArtifactPublication published = await NodeArtifactPublisher.PublishDotNetAsync(
                    dotnetProvider.Artifacts,
                    paths, output, state.Stdout!, result.Status == "succeeded", deadline.Token);
                result.Artifacts = published.Evidence;
                if (prerequisites is not null)
                {
                    result.Artifacts = result.Artifacts.Add(prerequisites);
                }
                if (published.Error is { } error)
                {
                    result.Status = "failed";
                    result.Error = result.Error is null ? error : result.Error + " " + error;
                }
                else if (cache is not null && result.Status == "succeeded")
                {
                    if (hit)
                    {
                        result.ActionCacheKey = cache.Key;
                    }
                    else
                    {
                        await cache.PublishAsync(paths.Require(Path.Combine(output, result.Artifacts[0].Leaf)),
                            result.Artifacts[0].Sha256, deadline.Token);
                    }
                }

                if (nativeProfile is not null)
                {
                    result.Artifacts = result.Artifacts.Add(await DotNetDiagnosticArtifacts.CollectNativeAsync(
                        nativeProfile, paths,
                        output, state.Stdout!, deadline.Token));
                }

                if (await DotNetDiagnosticArtifacts.CollectBinlogAsync(dotnetProvider, paths, output, state.Stdout!,
                        result.Status == "succeeded", result.Artifacts, deadline.Token) is { } binlog)
                {
                    result.Artifacts = result.Artifacts.Add(binlog);
                }

                if (await DotNetDiagnosticArtifacts.CollectEventPipeAsync(dotnetProvider, paths, output, state.Stdout!,
                        result.Artifacts, deadline.Token) is { } eventPipe)
                {
                    result.Artifacts = result.Artifacts.Add(eventPipe);
                }
            }
        }
        catch (OperationCanceledException)
        {
            result.Status = requestCancellation.IsCancellationRequested ? "canceled" : "failed";
            result.Error = requestCancellation.IsCancellationRequested
                ? "Canceled."
                : $"Timed out after {node.TimeoutSeconds} seconds.";
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            result.Status = "failed";
            result.Error = credentials?.Redact(error.Message) ?? error.Message;
        }
#pragma warning restore CA1031
        finally
        {
            try
            {
                credentials?.Dispose();
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                result.Status = "failed";
                result.Error = (result.Error is null ? "" : result.Error + " ") +
                               "The temporary NuGet configuration could not be removed.";
            }

            if (!unknown && (!started || completed))
            {
                try
                {
                    DotNetDiagnosticArtifacts.DeleteTemporaryBinlog(node.DotNet, paths, output, state.Stdout!);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException
                                                    or InvalidDataException)
                {
                    result.Status = "failed";
                    result.Error = (result.Error is null ? "" : result.Error + " ") +
                                   "The temporary MSBuild binary log could not be removed.";
                }
            }

            if (!unknown && launchInfo?.Environment.TryGetValue("CMWF_NATIVE_STAGING", out string? staging) == true &&
                staging is not null)
            {
                try
                {
                    File.Delete(paths.Require(staging));
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            if (!unknown && launchInfo is not null &&
                node.DotNet is { Kind: DotNetOperationKind.ExecuteAssembly } assembly &&
                DotNetProcessContract.UsesDependencyEntry(assembly))
            {
                string runInput = Path.Combine(output, Path.GetFileNameWithoutExtension(state.Stdout!) + ".inputs");
                ManagedAssemblyArtifact.TryDeleteDirectory(ManagedAssemblyArtifact.StagingDirectory(runInput));
            }
        }

        if (unknown || (started && !completed))
        {
            result.Status = "outcome_unknown";
        }

        result.FinishedAt = DateTimeOffset.UtcNow;
        return result;
    }

    private static ProcessStartInfo PrepareLiteral(ProcessWorkflowNode node, WorkspaceReadPaths paths)
    {
        string wd = node.WorkingDirectory is null
            ? paths.WorkspaceDirectory
            : Path.IsPathFullyQualified(node.WorkingDirectory)
                ? node.WorkingDirectory
                : Path.Combine(paths.WorkspaceDirectory, node.WorkingDirectory);
        ProcessStartInfo info = new(node.Executable!)
        {
            UseShellExecute = false,
            WorkingDirectory = paths.Require(wd)
        };
        foreach (string arg in node.Arguments ?? [])
        {
            info.ArgumentList.Add(arg);
        }

        foreach ((string key, string value) in node.Environment ?? [])
        {
            info.Environment[key] = value;
        }

        return info;
    }

    private static async Task<FileStream> AcquireDotNetLeaseAsync(WorkspaceReadPaths paths, CancellationToken ct)
    {
        string directory = paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "locks"));
        _ = Directory.CreateDirectory(directory);
        string path = paths.Require(Path.Combine(directory, "dotnet-workspace.lock"));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 or 35)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
        }
    }
}
