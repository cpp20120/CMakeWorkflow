using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.RateLimiting;
using CMakeWorkflow.Host.Tests.Execution;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static class HostResourceGovernorTests
{
    internal static async Task RunAsync()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using HostResourceGovernor governor = new(new(8, 2, 8));
        Check(governor.Demand(3, exclusive: false) == 6, "weighted CMake demand");
        Check(governor.Demand(3, exclusive: true) == 8, "exclusive process demand");
        try
        {
            _ = governor.Demand(5, exclusive: false);
            throw new InvalidOperationException("oversized demand was admitted");
        }
        catch (InvalidOperationException error) when (error.Message == "host_resource_demand_exceeds_budget")
        {
        }

        using RateLimitLease first = await governor.AcquireAsync(6, deadline.Token);
        Check(first.IsAcquired, "first reservation");
        using CancellationTokenSource cancelHead = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        Task<RateLimitLease> head = governor.AcquireAsync(4, cancelHead.Token);
        Task<RateLimitLease> next = governor.AcquireAsync(2, deadline.Token);
        Check(!head.IsCompleted && !next.IsCompleted, "strict weighted FIFO");
        Check(governor.Snapshot() is { AvailablePermits: 2, QueuedPermits: 6 }, "weighted snapshot");
        using RateLimitLease refused = await governor.AcquireAsync(3, deadline.Token);
        Check(!refused.IsAcquired, "bounded pending permits");
        await cancelHead.CancelAsync();
        try
        {
            using RateLimitLease unexpected = await head;
            throw new InvalidOperationException("canceled waiter acquired a lease");
        }
        catch (OperationCanceledException) when (cancelHead.IsCancellationRequested)
        {
        }

        // Cancellation removes a waiter; a subsequent release drives the limiter queue.
        first.Dispose();
        using RateLimitLease granted = await next;
        Check(granted.IsAcquired, "next waiter admitted after cancellation and release");
        granted.Dispose();
        using RateLimitLease all = await governor.AcquireAsync(8, deadline.Token);
        Check(all.IsAcquired, "no leaked permits");
        await VerifyCoordinatorAsync();
        Console.WriteLine("PASS P10.B weighted FIFO, overflow, cancellation, duplicate admission and release");
    }

    private static async Task VerifyCoordinatorAsync()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(45));
        CancellationToken ct = deadline.Token;
        DirectoryInfo root = Directory.CreateTempSubdirectory("cmwf-governor-");
        using HostResourceGovernor governor = new(new(4, 1, 4));
        using DurableExecutionCoordinator coordinator = new(governor, ct);
        try
        {
            using RateLimitLease blocker = await governor.AcquireAsync(4, ct);
            Check(blocker.IsAcquired, "hold all permits before durable admission");
            ExecutionStartRequest a = await CreateRequestAsync(root.FullName, "queued-a", ct);
            ExecutionStartRequest b = await CreateRequestAsync(root.FullName, "queued-b", ct);
            OperationReference first = coordinator.StartProcess(root.FullName, a);
            OperationReference duplicate = coordinator.StartProcess(root.FullName, a);
            Check(
                first.OperationId == duplicate.OperationId &&
                coordinator.IsActive(first.WorkspaceId, first.OperationId),
                "duplicate queued request must share the same operation");
            HostDaemonStatus queued = coordinator.GetStatus();
            Check(queued.Resources is { AvailablePermits: 0, QueuedPermits: 4 } &&
                  queued.Operations is [{ State: "waiting", RequestedPermits: 4 }] &&
                  queued.Operations[0].OperationId == first.OperationId, "duplicate waiting status");
            try
            {
                _ = coordinator.StartProcess(root.FullName, b);
                throw new InvalidOperationException("full queue was not refused");
            }
            catch (InvalidOperationException error) when (error.Message == "host_resource_queue_full")
            {
            }

            string bId;
            using (DurableAcceptanceStore store = new(root.FullName, readOnly: true))
            {
                AcceptedWorkflow second = store.Find(b.ClientRequestId) ??
                                          throw new InvalidOperationException("lost durable admission");
                bId = second.OperationId;
                Check(second.State == "accepted_not_dispatched" && !coordinator.IsActive(second.WorkspaceId, bId),
                    "full queue must retain acceptance without scheduling");
                Check(store.GetDispatchCheckpoint(first.OperationId) is null && !Directory.Exists(a.ResultsDirectory),
                    "waiting for permits must precede runner dispatch");
            }

            DurableAcceptanceStore.CancellationDecision canceled =
                coordinator.Cancel(root.FullName, first.OperationId, 0);
            Check(canceled.Requested && canceled.State == "cancel_requested", "queued cancellation persisted");
            while (coordinator.IsActive(first.WorkspaceId, first.OperationId))
            {
                await Task.Delay(20, ct);
            }

            using (DurableAcceptanceStore store = new(root.FullName, readOnly: true))
            {
                Check(store.Get(first.OperationId)?.State == "cancel_requested" &&
                      store.GetDispatchCheckpoint(first.OperationId) is null && !Directory.Exists(a.ResultsDirectory),
                    "queued cancellation must not dispatch or invent terminal evidence");
            }

            Check(coordinator.GetStatus().Operations.Count == 0 && governor.Snapshot().QueuedPermits == 0,
                "canceled and refused work must disappear from status");
            // A replay of cancellation committed before authorization must not register
            // another worker or request permits, even on a different coordinator.
            using (DurableExecutionCoordinator restarted = new(governor, ct))
            {
                OperationReference replay = restarted.StartProcess(root.FullName, a);
                Check(replay.OperationId == first.OperationId && replay.State == "cancel_requested" &&
                      replay.CanceledBeforeDispatch &&
                      !restarted.IsActive(replay.WorkspaceId, replay.OperationId) &&
                      governor.Snapshot().QueuedPermits == 0,
                    "replayed pre-dispatch cancellation registered a worker");
                await restarted.DrainAsync().WaitAsync(ct);
            }

            OperationReference retry = coordinator.StartProcess(root.FullName, b);
            Check(retry.OperationId == bId && coordinator.IsActive(retry.WorkspaceId, bId),
                "exact retry after queue refusal must schedule the original operation");
            blocker.Dispose();
            await coordinator.DrainAsync().WaitAsync(ct);
            Check(coordinator.GetStatus().Operations.Count == 0 && governor.Snapshot().AvailablePermits == 4,
                "drain must clear status and restore budget");
            using (DurableAcceptanceStore store = new(root.FullName, readOnly: true))
            {
                Check(store.GetFinalization(bId) is { State: "succeeded", ExitCode: 0 }, "retried process completed");
            }

            Check(!File.Exists(Path.Combine(root.FullName, "queued-a.effect")) &&
                  (await File.ReadAllTextAsync(Path.Combine(root.FullName, "queued-b.effect"), ct)).Replace("\r", "",
                      StringComparison.Ordinal) == "started\nfinished\n",
                "queued cancellation had no effect and retried process executed once");
        }
        finally
        {
            await deadline.CancelAsync();
            await coordinator.DrainAsync();
            root.Delete(recursive: true);
        }
    }

    private static async Task<ExecutionStartRequest> CreateRequestAsync(string workspace, string name,
        CancellationToken ct)
    {
        string executable = Environment.ProcessPath ??
                            throw new InvalidOperationException("Missing test host executable.");
        string marker = Path.Combine(workspace, name + ".effect");
        string[] args = ["--workflow-process-worker", "append-delay", marker];
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            args = [typeof(WorkflowProcessTestWorker).Assembly.Location, .. args];
        }

        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            domain = "process",
            nodes = new[]
            {
                new
                {
                    id = "effect", executable, arguments = args, dependencies = Array.Empty<string>(),
                    timeoutSeconds = 15
                }
            }
        });
        string path = Path.Combine(workspace, name + ".json");
        await File.WriteAllBytesAsync(path, manifest, ct);
        return new("process", name, path, Convert.ToHexString(SHA256.HashData(manifest)), 1,
            Path.Combine(workspace, name + ".results"));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}