using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Core.Persistence;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.RateLimiting;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Host.History;
using CMakeWorkflow.Host.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CMakeWorkflow.Host.Workflows;

/// <summary>Owns background execution tasks independently of individual RPC connections.</summary>
/// <remarks>
/// Accepted work is linked to the supplied Host shutdown token, never the submitting request token.
/// The in-memory task map prevents duplicate scheduling here; executor file leases and ledger transitions guard cross-process execution.
/// The Host owner signals shutdown and drains tasks before disposing shared resources. Background failures are observed
/// and logged; they do not manufacture terminal success/failure evidence for an uncertain runner.
/// </remarks>
public sealed class DurableExecutionCoordinator : IDisposable
{
    private readonly CancellationToken shutdown;
    private readonly HostOperationComposition operations;
    private readonly HostResourceGovernor? governor;
    private readonly ILogger logger;
    private readonly ILogger workflowLogger;
    private readonly ConcurrentDictionary<string, Task> active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> cancellation = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HostScheduledOperation> scheduled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> cleanupRetries = new(StringComparer.Ordinal);
    private readonly ITimer cleanupTimer;
    private int disposed;

    public DurableExecutionCoordinator(CancellationToken shutdown) : this(null, shutdown)
    {
    }

    // The persistent server owns the governor and disposes it only after DrainAsync.
    internal DurableExecutionCoordinator(HostResourceGovernor? governor, CancellationToken shutdown,
        ILoggerFactory? loggerFactory = null, TimeSpan? cleanupInterval = null, HostOperationComposition? operations = null)
    {
        TimeSpan interval = cleanupInterval ?? TimeSpan.FromSeconds(30);
        cleanupTimer = TimeProvider.System.CreateTimer(_ => RetryCleanup(), null, interval, interval);
        this.shutdown = shutdown;
        this.operations = operations ?? HostOperationComposition.CreateDefault();
        this.governor = governor;
        ILoggerFactory logging = loggerFactory ?? NullLoggerFactory.Instance;
        logger = logging.CreateLogger<DurableExecutionCoordinator>();
        workflowLogger = logging.CreateLogger(typeof(CMake.Execution.WorkflowRunner));
    }

    internal IWorkflowToolchainProvider InspectionToolchains => operations.WorkflowServices.InspectionToolchains;

    internal ValueTask<HostProfileLease> BeginConnectionProfileAsync(CancellationToken ct) =>
        operations.WorkflowServices.ProfileForAsync(nativeEvidence: false, nativeAnalysis: false, ct);

    internal Task<OperationReference> StartAsync(string workspace, ExecutionStartRequest request, CancellationToken ct) =>
        operations.StartAsync(this, workspace, request, ct);

    /// <summary>Accepts a CMake request durably and schedules eligible work under Host ownership.</summary>
    /// <remarks>
    /// A returned reference acknowledges acceptance, not execution completion. Existing non-initial state is returned without implicit redispatch.
    /// </remarks>
    public OperationReference Start(string workspace, WorkflowStartRequest request) =>
        Task.Run(() => StartWorkflowAsync(workspace, request, CancellationToken.None)).GetAwaiter().GetResult();

    // The synchronous compatibility entry point and the RPC share admission and replay verification.
    internal async Task<OperationReference> StartWorkflowAsync(string workspace, WorkflowStartRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Volatile.Read(ref disposed) != 0 || shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException("host_shutting_down");
        }

        ct.ThrowIfCancellationRequested();
        string canonical = new WorkspaceReadPaths(workspace).WorkspaceDirectory;
        using FileStream lease = WorkspaceDeploymentLease.Open(canonical, exclusive: false);
        WorkflowLedgerPath.FenceFresh(canonical);
        using DurableAcceptanceStore store = new(canonical);
        if (governor is not null && store.Find(request.ClientRequestId) is null)
        {
            _ = governor.Demand(request.Jobs, exclusive: false);
        }

        AcceptedWorkflow accepted = await store.AcceptWorkflowAsync(request, ct);
        if (store.ReadBinaryInput(accepted.OperationId) is not null && store.UsesNativeWorkflowReports &&
            accepted.State is "dispatch_authorized" or "cancel_requested" &&
            !IsActive(accepted.WorkspaceId, accepted.OperationId) &&
            await TryCommitPublishedReportAsync(canonical, store, accepted, ct))
        {
            accepted = store.Get(accepted.OperationId)!;
        }

        return ScheduleWorkflow(canonical, store, accepted, request);
    }

    internal async Task<OperationReference> StartBinaryAsync(string workspace, ExecutionStartRequest request,
        CancellationToken ct)
    {
        if (Volatile.Read(ref disposed) != 0 || shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException("host_shutting_down");
        }

        ct.ThrowIfCancellationRequested();
        long admissionStarted = Stopwatch.GetTimestamp();
        string canonical = new WorkspaceReadPaths(workspace).WorkspaceDirectory;
        using FileStream lease = WorkspaceDeploymentLease.Open(canonical, exclusive: false);
        WorkflowLedgerPath.Fence(canonical);
        using DurableAcceptanceStore store = new(canonical);
        if (governor is not null && store.Find(request.ClientRequestId) is null)
        {
            _ = governor.Demand(request.Jobs, exclusive: false);
        }

        long storeOpened = Stopwatch.GetTimestamp();
        AcceptedWorkflow accepted = await store.AcceptBinaryAsync(request, ct);
        long admitted = Stopwatch.GetTimestamp();
        HostRuntimeLog.PhaseTiming(logger, accepted.OperationId, "workspace_and_ledger_open", admissionStarted,
            storeOpened);
        HostRuntimeLog.PhaseTiming(logger, accepted.OperationId, "binary_admission", storeOpened, admitted);
        await RecoveryFaults.HitAsync("after-binary-admission", null, ct);
        BinaryWorkflowInput input = store.ReadBinaryInput(accepted.OperationId)
                                    ?? throw new InvalidDataException("Missing admitted binary workflow input.");
        if (store.UsesNativeWorkflowReports && accepted.State is "dispatch_authorized" or "cancel_requested" &&
            !IsActive(accepted.WorkspaceId, accepted.OperationId) &&
            await TryCommitPublishedReportAsync(canonical, store, accepted, ct))
        {
            accepted = store.Get(accepted.OperationId)!;
        }

        WorkflowStartRequest execution = new(accepted.ClientRequestId, input.ManifestPath, input.ManifestSha256,
            input.Jobs, input.ResultsDirectory)
        {
            HistoryPolicy = request.HistoryPolicy
        };
        return ScheduleWorkflow(canonical, store, accepted, execution);
    }

    private static async Task<bool> TryCommitPublishedReportAsync(string workspace, DurableAcceptanceStore store,
        AcceptedWorkflow accepted, CancellationToken ct)
    {
        WorkspaceReadPaths paths = new(workspace);
        string lockPath = paths.Require(Path.Combine(workspace, ".cmakeworkflow", "execution-locks",
            accepted.OperationId + ".lock"));
        if (!File.Exists(lockPath))
        {
            return false;
        }

        await using FileStream? lease = TryAcquireOperationLease(lockPath);
        return lease is not null && await store.CommitPublishedReportAsync(accepted, ct);
    }

    private static FileStream? TryAcquireOperationLease(string path)
    {
        try
        {
            return new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 or 35)
        {
            return null;
        }
    }

    private OperationReference ScheduleWorkflow(string workspace, DurableAcceptanceStore store,
        AcceptedWorkflow accepted,
        WorkflowStartRequest request)
    {
        OperationReference reference = new(accepted.WorkspaceId, accepted.OperationId,
            accepted.ClientRequestId, "workflow", accepted.State,
            accepted.ManifestSha256, accepted.ManifestBaseDirectory)
        {
            CanceledBeforeDispatch = accepted.CanceledBeforeDispatch
        };
        bool indexHistory = request.HistoryPolicy is { Mode: not HistoryPolicyMode.Disabled };
        if (accepted.State != "accepted_not_dispatched")
        {
            if (indexHistory && accepted.State is "succeeded" or "failed" or "canceled")
            {
                ScheduleHistoryRecovery(workspace, accepted.OperationId);
            }

            return reference;
        }

        ScheduleOperation(accepted.WorkspaceId, accepted.OperationId, "workflow",
            governor?.Demand(request.Jobs, exclusive: false) ?? 0,
            () => store.Get(accepted.OperationId)?.State == "cancel_requested", async token =>
            {
                try
                {
                    _ = await DurableWorkflowExecutor.ExecuteAcceptedAsync(workspace, accepted.OperationId,
                        request, accepted, null, token, governor?.BuildParallelism, workflowLogger, operations.WorkflowServices);
                }
                finally
                {
                    // A failure after terminal commit must not strand the History intent.
                    // The indexer checks the durable finalization row before claiming it.
                    if (indexHistory)
                    {
                        ScheduleHistoryRecovery(workspace, accepted.OperationId);
                    }
                }
            });
        return reference;
    }

    // A non-CMake domain shares durable requestId, cancellation, leases and
    // lost-reply recovery, but executes its own immutable snapshot and report.
    /// <summary>Accepts a process-domain request and schedules it under Host ownership.</summary>
    /// <remarks>
    /// Domain adapters validate immutable input; admission and lost-reply semantics match durable CMake execution.
    /// </remarks>
    public OperationReference StartProcess(string workspace, ExecutionStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Volatile.Read(ref disposed) != 0 || shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException("host_shutting_down");
        }

        // Reject oversized process manifests before SQLite snapshots their bytes.
        // Domain-specific resource limits must not alter legacy CMake admission.
        WorkspaceReadPaths paths = new(workspace);
        string manifestPath = paths.Require(request.Manifest);
        using FileStream lease = WorkspaceDeploymentLease.Open(paths.WorkspaceDirectory, exclusive: false);
        WorkflowLedgerPath.FenceFresh(paths.WorkspaceDirectory);
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, false,
            ProcessCheckpointEvidenceCodec.Instance);
        if (store.Find(request.ClientRequestId) is null)
        {
            _ = governor?.Demand(request.Jobs, exclusive: true);
            store.RequireNativeAdmission();
            if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > 2 * 1024 * 1024)
            {
                throw new InvalidDataException("Process execution manifest is missing or exceeds 2 MiB.");
            }
        }

        DurableImmutableRequest immutable = ProcessWorkflowDomain.Admission(request, paths);
        AcceptedWorkflow accepted = store.AcceptImmutable(immutable);
        OperationReference reference = new(accepted.WorkspaceId, accepted.OperationId,
            accepted.ClientRequestId, "process", accepted.State,
            accepted.ManifestSha256, accepted.ManifestBaseDirectory)
        {
            CanceledBeforeDispatch = accepted.CanceledBeforeDispatch
        };
        if (accepted.CanceledBeforeDispatch || (accepted.State != "accepted_not_dispatched" &&
                                                !(store.UsesNativeProcessCheckpoints &&
                                                  accepted.State is "dispatch_authorized" or "cancel_requested")))
        {
            if (immutable.HistoryDatabase is not null && accepted.State is "succeeded" or "failed" or "canceled")
            {
                ScheduleHistoryRecovery(workspace, accepted.OperationId);
            }

            return reference;
        }

        // Arbitrary process trees cannot be bounded by a CMake parallelism option.
        ScheduleOperation(accepted.WorkspaceId, accepted.OperationId, "process",
            governor?.Demand(request.Jobs, exclusive: true) ?? 0,
            () => store.Get(accepted.OperationId)?.State == "cancel_requested", async token =>
            {
                try
                {
                    _ = await DurableProcessWorkflowExecutor.ExecuteAcceptedAsync(workspace, accepted.OperationId,
                        immutable, request.Jobs, token, operations.ProcessLaunches);
                }
                finally
                {
                    // Recheck after the execution lease is released even when History is disabled.
                    _ = cleanupRetries.TryAdd(workspace, 0);
                    if (immutable.HistoryDatabase is not null)
                    {
                        ScheduleHistoryRecovery(workspace, accepted.OperationId);
                    }
                }
            });
        return reference;
    }

    /// <summary>Schedules an admitted recovery attempt without borrowing the caller RPC lifetime.</summary>
    /// <remarks>
    /// Requires recovery revision 2, needs_attention, no cancellation and no finalization. The executor owns the permanent one-shot claim.
    /// </remarks>
    public void Resume(string workspace, string operationId)
    {
        if (Volatile.Read(ref disposed) != 0 || shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException("host_shutting_down");
        }

        using DurableAcceptanceStore store = new(workspace);
        DurableAcceptanceStore.RecoveryInspection inspection = store.InspectRecovery(operationId);
        string domain = store.GetDomainKind(operationId);
        IHostOperationDomain adapter = operations.ResolveRecovery(domain);

        if (inspection.Revision != 2 || inspection.Decision != "needs_attention" ||
            inspection.TerminalState is not null || inspection.CancellationRequested)
        {
            throw new InvalidOperationException("resume_not_admitted_or_bound");
        }

        // Both existing resume executors run with jobs=1. Process resume remains exclusive.
        ScheduleOperation(store.WorkspaceId, operationId, domain,
            governor?.Demand(1, exclusive: adapter.ResumeExclusive) ?? 0,
            () => store.InspectRecovery(operationId).CancellationRequested, async token =>
            {
                try
                {
                    _ = await adapter.ResumeAsync(workspace, operationId, governor?.BuildParallelism, workflowLogger, token);
                }
                finally
                {
                    ScheduleHistoryRecovery(workspace, operationId);
                }
            });
    }

    // All three entry points use the same Host-owned reservation and execution lifetime.
    // The durable ledger is authoritative. A full queue is a scheduling refusal *after* acceptance;
    // callers may repeat the exact request ID later, never invent a new one to recover a lost reply.
    private void ScheduleOperation(string workspaceId, string operationId, string domain, int permits,
        Func<bool> cancellationRequested, Func<CancellationToken, Task> execute)
    {
        string key = workspaceId + ":" + operationId;
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        if (!active.TryAdd(key, completion.Task))
        {
            linked.Dispose();
            HostRuntimeLog.Duplicate(logger, operationId, workspaceId);
            return;
        }

        long reservationStarted = Stopwatch.GetTimestamp();
        Task<RateLimitLease>? reservation;
        try
        {
            HostRuntimeLog.ReservationRequested(logger, permits, operationId, workspaceId, domain);
            scheduled[key] = new(workspaceId, operationId, domain, permits, "waiting");
            cancellation[key] = linked;
            // Close the race between durable cancellation and worker registration.
            if (cancellationRequested())
            {
                linked.Cancel();
            }

            // Submit synchronously: FIFO order is the order of limiter requests, not Task.Run scheduling.
            reservation = governor?.AcquireAsync(permits, linked.Token);
            if (reservation is { IsCompletedSuccessfully: true } && !reservation.Result.IsAcquired)
            {
                reservation.Result.Dispose();
                HostRuntimeLog.QueueRefused(logger, operationId, workspaceId, permits);
                throw new InvalidOperationException("host_resource_queue_full");
            }
        }
        catch
        {
            ReleaseRegistration();
            _ = completion.TrySetResult();
            throw;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using RateLimitLease? lease = reservation is null ? null : await reservation;
                if (lease is { IsAcquired: false })
                {
                    throw new InvalidOperationException("host_resource_queue_full");
                }

                // A cancellation may race with a successful grant. Never enter the executor in that case.
                // Host shutdown can already be signaled while its linked-token callback is still pending.
                if (shutdown.IsCancellationRequested)
                {
                    await linked.CancelAsync();
                }

                linked.Token.ThrowIfCancellationRequested();
                using IDisposable? scope = HostRuntimeLog.BeginOperation(logger, workspaceId, operationId, domain);
                scheduled[key] = new(workspaceId, operationId, domain, permits, "executing");
                HostRuntimeLog.Executing(logger, operationId, workspaceId, domain, permits);
                HostRuntimeLog.PhaseTiming(logger, operationId, "reservation_to_executor", reservationStarted);
                await execute(linked.Token);
                _ = completion.TrySetResult();
                HostRuntimeLog.ExecutorReturned(logger, operationId, workspaceId);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                _ = completion.TrySetCanceled(linked.Token);
                HostRuntimeLog.ExecutionCanceled(logger, operationId, workspaceId);
            }
#pragma warning disable CA1031 // Background execution failures must be observed without fabricating terminal ledger evidence.
            catch (Exception error)
            {
                _ = completion.TrySetException(error);
                HostRuntimeLog.ExecutionFailed(logger, operationId, workspaceId, error);
            }
#pragma warning restore CA1031
            finally
            {
                ReleaseRegistration();
            }
        });
        _ = completion.Task.ContinueWith(task => _ = task.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        void ReleaseRegistration()
        {
            // Remove cancellation first; no subsequent registration can be removed by this worker.
            _ = scheduled.TryRemove(key, out _);
            _ = cancellation.TryRemove(key, out _);
            linked.Dispose();
            _ = active.TryRemove(key, out _);
        }
    }

    private void RetryCleanup()
    {
        foreach (string workspace in cleanupRetries.Keys)
        {
            if (cleanupRetries.TryRemove(workspace, out _))
            {
                ScheduleRecovery(workspace, null, cleanupOnly: true);
            }
        }
    }

    internal void ScheduleHistoryRecovery(string workspace, string? operationId = null)
    {
        if (operationId is null)
        {
            // Complete physical SQLite rollback before initialize returns. Leave
            // reconciliation and history indexing to the background sweep.
            DurableAcceptanceStore.RecoverInterruptedJournal(workspace);
        }

        ScheduleRecovery(workspace, operationId, cleanupOnly: false);
    }

    private void ScheduleRecovery(string workspace, string? operationId, bool cleanupOnly)
    {
        if (Volatile.Read(ref disposed) != 0 || shutdown.IsCancellationRequested)
        {
            return;
        }

        // Normal completion indexes only its own intent. Full sweeps are reserved for session initialization.
        // Coalesce repeated operation requests; a new session still triggers its own recovery sweep.
        string key = operationId is null
            ? "history:recovery:" + Guid.NewGuid().ToString("N")
            : "history:operation:" + workspace + ":" + operationId;
        if (cleanupOnly)
        {
            key = "docker:recovery:" + workspace;
        }

        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!active.TryAdd(key, done.Task))
        {
            if (cleanupOnly)
            {
                _ = cleanupRetries.TryAdd(workspace, 0);
            }

            return;
        }

        Task recovery = Task.Run(async () =>
        {
            try
            {
                WorkspaceReadPaths paths = new(workspace);
                if (operationId is null)
                {
                    if (!cleanupOnly)
                    {
                        ScheduleRecovery(workspace, null, cleanupOnly: true);
                        await DurableHistoryIndexer.RecoverAsync(paths, shutdown);
                    }
                    else if (await DockerMaintenance.RecoverAsync(paths, shutdown))
                    {
                        _ = cleanupRetries.TryAdd(workspace, 0);
                    }
                }
                else
                {
                    long started = Stopwatch.GetTimestamp();
                    _ = await DurableHistoryIndexer.IndexAsync(paths, operationId, retry: false, shutdown);
                    HostRuntimeLog.PhaseTiming(logger, operationId, "history_index_attempt", started);
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
            }
            catch (Exception error) when (error is IOException or InvalidOperationException
                                              or UnauthorizedAccessException
                                              or Microsoft.Data.Sqlite.SqliteException or ApplicationRefusal)
            {
                if (cleanupOnly)
                {
                    _ = cleanupRetries.TryAdd(workspace, 0);
                }

                HostRuntimeLog.HistoryDeferred(logger, error.GetType().Name);
            }
            finally
            {
                _ = active.TryRemove(key, out _);
                _ = done.TrySetResult();
            }
        });
        _ = recovery.ContinueWith(task =>
        {
            if (task.Exception?.InnerException is { } error)
            {
                HostRuntimeLog.HistoryDeferred(logger, error.GetType().Name);
            }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>Persists cancellation intent before signaling any registered worker token.</summary>
    /// <remarks>
    /// An executor may complete concurrently. A returned receipt is not proof of worker shutdown; terminal evidence is read separately.
    /// </remarks>
    public DurableAcceptanceStore.CancellationDecision Cancel(string workspace, string operationId,
        long expectedRevision)
    {
        if (Volatile.Read(ref disposed) != 0 || shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException("host_shutting_down");
        }

        using DurableAcceptanceStore store = new(workspace);
        DurableAcceptanceStore.CancellationDecision decision = store.RequestCancellation(operationId, expectedRevision);
        if (decision.Requested &&
            cancellation.TryGetValue(store.WorkspaceId + ":" + operationId, out CancellationTokenSource? token))
        {
            try
            {
                token.Cancel();
            }
            catch (ObjectDisposedException)
            {
                /* Executor completed while cancellation was committing. */
            }
        }

        return decision;
    }

    public bool IsActive(string workspaceId, string operationId) =>
        active.ContainsKey(workspaceId + ":" + operationId);

    internal HostDaemonStatus GetStatus() => new(1, Environment.ProcessId, DateTimeOffset.UtcNow,
        shutdown.IsCancellationRequested || Volatile.Read(ref disposed) != 0, governor?.Snapshot(),
        Array.AsReadOnly(scheduled.Values.OrderBy(x => x.WorkspaceId, StringComparer.Ordinal)
            .ThenBy(x => x.OperationId, StringComparer.Ordinal).ToArray()));

    /// <summary>Waits for registered execution tasks to leave the active map.</summary>
    /// <remarks>
    /// Does not initiate cancellation. The Host owner must signal its shutdown token before shutdown drain.
    /// </remarks>
    public async Task DrainAsync()
    {
        while (!active.IsEmpty)
        {
            await Task.WhenAll(active.Values.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
        }
    }

    /// <summary>Prevents new coordinator mutations.</summary>
    /// <remarks>
    /// Does not cancel or drain active tasks. The Host owner supplies shutdown cancellation and awaits DrainAsync first.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            cleanupTimer.Dispose();
        }
    }
}