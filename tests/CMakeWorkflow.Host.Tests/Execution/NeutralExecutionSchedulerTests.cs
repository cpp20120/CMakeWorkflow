using CMakeWorkflow.Core.Execution;

// An independent, in-memory consumer: there are no CMake objects, files,
// process launches, report models or Host RPC dependencies in this fixture.
namespace CMakeWorkflow.Host.Tests.Execution;

internal static class NeutralExecutionSchedulerTests
{
    private static readonly int[] SharedResourceIds = [0];

    public static async Task RunAsync()
    {
        IndexedResourceQueue();
        await IndexedResourceSchedulerAsync();
        await DependentGraphAndGateAsync();
        await ParallelBatchAsync();
        await ExactDispatchBatchesAsync();
        await FailedBatchGateBlocksDispatchAsync();
        await IndependentStatusReadsScaleLinearlyAsync();
        await DependentStatusReadsScaleLinearlyAsync();
        await DiamondAndRecoveredPrerequisiteAsync();
        await ReverseOrderedFailureCascadeAsync();
        await IndependentConflictOrderAsync();
        await InitiallyNeedsAttentionAsync();
        await InitiallyCanceledAsync();
        await ExclusiveAndConflictAsync();
        await FailureBlocksDependentAsync();
        await NeedsAttentionStopsAdmissionAsync();
        await FailedCheckpointBlocksDispatchAsync();
        await FaultDrainsActiveTasksAsync();
        Console.WriteLine("Neutral execution scheduler checks passed.");
    }

    private static void IndexedResourceQueue()
    {
        const int count = 4096;
        SortedSet<int> ready = [];
        ResourceReadyQueue queue = new([.. Enumerable.Repeat(SharedResourceIds, count)], ready);
        for (int i = 0; i < count; i++)
        {
            queue.Enqueue(i);
        }

        for (int i = 0; i < count; i++)
        {
            Check(ready.Count == 1 && ready.Min == i, "only the resource queue head may run");
            queue.Acquire(i);
            queue.Remove(i);
            Check(ready.Count == 0, "owned resource must suppress waiters");
            queue.Release(i);
        }

        Check(ready.Count == 0, "resource queue drained");
        ResourceReadyQueue multi = new([[0], [0, 1], [1]], ready);
        multi.Enqueue(2);
        multi.Enqueue(1);
        multi.Enqueue(0);
        Check(ready.SetEquals([0]), "earlier multi-resource waiter retains priority");
        multi.Acquire(0);
        multi.Remove(0);
        multi.Release(0);
        Check(ready.SetEquals([1]), "both resource heads become eligible");
        multi.Acquire(1);
        multi.Remove(1);
        multi.Release(1);
        Check(ready.SetEquals([2]), "next resource waiter becomes eligible");
    }

    private static async Task IndexedResourceSchedulerAsync()
    {
        List<string> events = [];
        ExecutionNode<string>[] nodes = [Node("a"), Node("b"), Node("c"), Node("exclusive", exclusive: true)];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync(nodes, events, _ => ExecutionStatus.Succeeded,
            jobs: 4, resourceIds: node => node.Id == "c" ? [1] : [0]);
        Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "indexed resources must complete");
        Equal(["reserve:exclusive", "reserve:a", "reserve:c", "reserve:b"],
            events.Where(e => e.StartsWith("reserve:", StringComparison.Ordinal)), "exclusive and indexed admission");
        Check(events.Count(e => e == "gate") == 3, "resource conflicts must not share a batch");
    }

    private static async Task DependentGraphAndGateAsync()
    {
        List<string> events = [];
        ExecutionNode<string>[] nodes =
        [
            Node("prepare"), Node("run", "prepare"), Node("verify", "run")
        ];
        Dictionary<string, ExecutionStatus> states =
            await ExecuteAsync(nodes, events, _ => ExecutionStatus.Succeeded, jobs: 2);
        Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "dependent graph must succeed");
        Equal(["reserve:prepare", "reserve:run", "reserve:verify"],
            events.Where(e => e.StartsWith("reserve:", StringComparison.Ordinal)),
            "dependency admission order");
        Check(events.Count(e => e == "gate") == 3, "each nonempty batch is confirmed once");
        Check(events.IndexOf("save") < events.IndexOf("gate") &&
              events.IndexOf("gate") < events.IndexOf("execute:prepare"),
            "durable save must precede gate and external dispatch");
    }

    private static async Task ParallelBatchAsync()
    {
        List<string> events = [];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync([Node("first"), Node("second")], events,
            _ => ExecutionStatus.Succeeded, jobs: 2);
        Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "independent batch must succeed");
        Equal(["reserve:first", "reserve:second"],
            events.Where(e => e.StartsWith("reserve:", StringComparison.Ordinal)),
            "two ready nodes admitted to the same batch");
        Check(events.Count(e => e == "gate") == 1, "one confirmation covers the complete batch");
        Check(events.IndexOf("reserve:second") < events.IndexOf("save") &&
              events.IndexOf("save") < events.IndexOf("execute:first") &&
              events.IndexOf("save") < events.IndexOf("execute:second"),
            "the batch must commit both running states before either executor starts");
    }

    private static async Task ExactDispatchBatchesAsync()
    {
        List<string> events = [];
        List<IReadOnlyList<string>> batches = [];
        TaskCompletionSource<ExecutionStatus> held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync([Node("first"), Node("held"), Node("next")],
            events,
            _ => ExecutionStatus.Succeeded, jobs: 2, observeBatch: ids =>
            {
                batches.Add(ids);
                if (batches.Count == 2)
                {
                    // The older worker remains active in the scheduler at the gate.
                    held.SetResult(ExecutionStatus.Succeeded);
                }
            },
            executeAsync: id =>
                id == "held"
                    ? held.Task.WaitAsync(TimeSpan.FromSeconds(10))
                    : Task.FromResult(ExecutionStatus.Succeeded));
        Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "batch-aware graph must succeed");
        Check(batches.Count == 2, "exactly two nonempty batches expected");
        Equal(["first", "held"], batches[0], "first batch remains an immutable selection");
        Equal(["next"], batches[1], "already active worker must not be in the next batch");
    }

    private static async Task FailedBatchGateBlocksDispatchAsync()
    {
        List<string> events = [];
        try
        {
            _ = await ExecuteAsync([Node("unsafe")], events, _ => ExecutionStatus.Succeeded, jobs: 1,
                observeBatch: _ => throw new IOException("injected batch gate failure"));
            throw new System.Diagnostics.UnreachableException("Expected batch gate failure.");
        }
        catch (IOException error) when (error.Message == "injected batch gate failure")
        {
            Check(events.Contains("save") && !events.Contains("execute:unsafe"),
                "failed batch authorization must prevent execution");
        }

        events.Clear();
        try
        {
            _ = await ExecuteAsync([Node("unsafe")], events, _ => ExecutionStatus.Succeeded, jobs: 1,
                failOnCheckpoint: true,
                observeBatch: _ => throw new System.Diagnostics.UnreachableException("Gate before commit."));
            throw new System.Diagnostics.UnreachableException("Expected checkpoint failure.");
        }
        catch (IOException error) when (error.Message == "injected checkpoint failure")
        {
            Check(!events.Contains("execute:unsafe"), "failed persistence must prevent batch dispatch");
        }
    }

    private static async Task IndependentStatusReadsScaleLinearlyAsync()
    {
        const int count = 2048;
        int[] workerCounts = [1, 4, 64];
        foreach (int jobs in workerCounts)
        {
            ExecutionNode<string>[] nodes =
            [
                .. Enumerable.Range(0, count)
                    .Select(i => Node("node-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            ];
            List<string> events = [];
            int reads = 0;
            Dictionary<string, ExecutionStatus> states = await ExecuteAsync(nodes, events,
                _ => ExecutionStatus.Succeeded, jobs, observeStatusRead: () => reads++);
            Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "independent scale graph must succeed");
            Check(reads <= count * 4, "independent scheduling must not scan all statuses per admission");
            Equal(nodes.Select(n => "reserve:" + n.Id),
                events.Where(e => e.StartsWith("reserve:", StringComparison.Ordinal)), "independent plan order");
        }
    }

    private static async Task DependentStatusReadsScaleLinearlyAsync()
    {
        const int count = 2048;
        string[] ids =
        [
            .. Enumerable.Range(0, count).Select(i =>
                "chain-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))
        ];
        ExecutionNode<string>[] nodes =
        [
            .. Enumerable.Range(0, count).Reverse()
                .Select(i => Node(ids[i], i == 0 ? null : ids[i - 1]))
        ];
        foreach (int jobs in new[] { 1, 4, 64 })
        {
            List<string> events = [];
            int reads = 0;
            Dictionary<string, ExecutionStatus> states = await ExecuteAsync(nodes, events,
                _ => ExecutionStatus.Succeeded, jobs, observeStatusRead: () => reads++);
            Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "chain must succeed");
            Check(reads <= count * 4, "dependent scheduling must not rescan pending statuses");
            Equal(ids.Select(id => "reserve:" + id),
                events.Where(e => e.StartsWith("reserve:", StringComparison.Ordinal)), "chain dependency order");
        }
    }

    private static async Task DiamondAndRecoveredPrerequisiteAsync()
    {
        List<string> events = [];
        ExecutionNode<string>[] nodes =
        [
            new("join", ["left", "right"], false, "join"),
            Node("right", "root"), Node("left", "root"), Node("root")
        ];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync(nodes, events,
            _ => ExecutionStatus.Succeeded, jobs: 2,
            initialStatus: id => id == "root" ? ExecutionStatus.Succeeded : ExecutionStatus.Pending);
        Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "recovered diamond must succeed");
        Equal(["reserve:right", "reserve:left", "reserve:join"],
            events.Where(e => e.StartsWith("reserve:", StringComparison.Ordinal)), "fan-in and plan order");
        Check(events.Count(e => e == "gate") == 2, "diamond must dispatch in two batches");
    }

    private static async Task ReverseOrderedFailureCascadeAsync()
    {
        const int count = 2048;
        string[] ids =
        [
            .. Enumerable.Range(0, count).Select(i =>
                "failure-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))
        ];
        ExecutionNode<string>[] nodes =
        [
            .. Enumerable.Range(0, count).Reverse()
                .Select(i => Node(ids[i], i == 0 ? null : ids[i - 1]))
        ];
        List<string> events = [];
        int reads = 0;
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync(nodes, events,
            _ => ExecutionStatus.Failed, jobs: 4, observeStatusRead: () => reads++);
        Check(states[ids[0]] == ExecutionStatus.Failed &&
              ids.Skip(1).All(id => states[id] == ExecutionStatus.Blocked),
            "failure must transitively block the chain");
        Check(events.Count(e => e.StartsWith("execute:", StringComparison.Ordinal)) == 1,
            "blocked descendants must not execute");
        Check(reads <= count * 4, "failure propagation must not rescan pending statuses");
    }

    private static async Task IndependentConflictOrderAsync()
    {
        List<string> events = [];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync([Node("a"), Node("b"), Node("c")], events,
            _ => ExecutionStatus.Succeeded, jobs: 2, conflict: (left, right) => left == "b" && right == "a");
        Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "independent conflict graph must succeed");
        Equal(["reserve:a", "reserve:c", "reserve:b"],
            events.Where(e => e.StartsWith("reserve:", StringComparison.Ordinal)), "conflicted node stays pending");
    }

    private static async Task InitiallyNeedsAttentionAsync()
    {
        List<string> events = [];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync(
            [Node("done"), Node("missing"), Node("pending")],
            events, _ => ExecutionStatus.Succeeded, jobs: 2, initialStatus: id => id switch
            {
                "done" => ExecutionStatus.Succeeded,
                "missing" => ExecutionStatus.NeedsAttention,
                _ => ExecutionStatus.Pending
            });
        Check(events.Count == 0 && states["pending"] == ExecutionStatus.Pending &&
              states["done"] == ExecutionStatus.Succeeded, "existing needs_attention must prevent admission");
    }

    private static async Task InitiallyCanceledAsync()
    {
        List<string> events = [];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync([Node("a"), Node("b")], events,
            _ => ExecutionStatus.Succeeded, jobs: 2, cancellation: new CancellationToken(canceled: true));
        Check(states.Values.All(s => s == ExecutionStatus.Canceled) && !events.Contains("gate"),
            "canceled independent graph must not authorize dispatch");
    }

    private static async Task ExclusiveAndConflictAsync()
    {
        List<string> events = [];
        ExecutionNode<string>[] nodes = [Node("alpha"), Node("beta"), Node("exclusive", exclusive: true)];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync(nodes, events, _ => ExecutionStatus.Succeeded,
            jobs: 2,
            conflict: (left, right) => (left == "alpha" && right == "beta") ||
                                       (left == "beta" && right == "alpha"));
        Check(states.Values.All(s => s == ExecutionStatus.Succeeded), "resource-conflict graph must succeed");
        Equal(["reserve:exclusive", "reserve:alpha", "reserve:beta"],
            events.Where(e => e.StartsWith("reserve:", StringComparison.Ordinal)),
            "exclusive drains ahead of ready work; conflicts serialize");
    }

    private static async Task FailureBlocksDependentAsync()
    {
        List<string> events = [];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync(
            [Node("fail"), Node("blocked", "fail"), Node("unrelated")],
            events, id => id == "fail" ? ExecutionStatus.Failed : ExecutionStatus.Succeeded, jobs: 2);
        Check(states["fail"] == ExecutionStatus.Failed &&
              states["blocked"] == ExecutionStatus.Blocked &&
              states["unrelated"] == ExecutionStatus.Succeeded, "failure propagation");
        Check(!events.Contains("execute:blocked"), "blocked dependent must not dispatch");
    }

    private static async Task NeedsAttentionStopsAdmissionAsync()
    {
        List<string> events = [];
        Dictionary<string, ExecutionStatus> states = await ExecuteAsync(
            [Node("missing"), Node("independent"), Node("downstream", "independent")],
            events, id => id == "missing" ? ExecutionStatus.NeedsAttention : ExecutionStatus.Succeeded,
            jobs: 2);
        Check(states["missing"] == ExecutionStatus.NeedsAttention &&
              states["independent"] == ExecutionStatus.Succeeded &&
              states["downstream"] == ExecutionStatus.Pending,
            "needs_attention halts new admissions after already-started tasks finish");
        Check(!events.Contains("execute:downstream"), "no new effects after needs_attention");
    }

    private static async Task FailedCheckpointBlocksDispatchAsync()
    {
        List<string> events = [];
        try
        {
            _ = await ExecuteAsync([Node("unsafe")], events, _ => ExecutionStatus.Succeeded,
                jobs: 1, failOnCheckpoint: true);
            throw new System.Diagnostics.UnreachableException("Expected checkpoint failure.");
        }
        catch (IOException error) when (error.Message == "injected checkpoint failure")
        {
            Check(events.Contains("reserve:unsafe") && events.Contains("save"),
                "reservation must precede failed checkpoint");
            Check(!events.Contains("gate") && !events.Contains("execute:unsafe"),
                "checkpoint failure must prevent confirmation and dispatch");
        }
    }

    private static async Task FaultDrainsActiveTasksAsync()
    {
        List<string> events = [];
        try
        {
            _ = await ExecuteAsync([Node("left"), Node("right")], events,
                _ => ExecutionStatus.Succeeded, jobs: 2, failAfterExecution: true);
            throw new System.Diagnostics.UnreachableException("Expected injected post-execution failure.");
        }
        catch (InvalidOperationException error) when (error.Message == "injected post-execution failure")
        {
            Check(events.Contains("drain:left") && events.Contains("drain:right"),
                "a failed completion callback must drain all admitted workers");
        }
    }

    private static ExecutionNode<string> Node(string id, string? dependency = null, bool exclusive = false) =>
        new(id, dependency is null ? [] : [dependency], exclusive, id);

    private static async Task<Dictionary<string, ExecutionStatus>> ExecuteAsync(
        ExecutionNode<string>[] nodes, List<string> events,
        Func<string, ExecutionStatus> outcome, int jobs,
        Func<string, string, bool>? conflict = null, bool failOnCheckpoint = false,
        bool failAfterExecution = false, Action? observeStatusRead = null,
        Func<string, ExecutionStatus>? initialStatus = null,
        Func<ExecutionNode<string>, IEnumerable<int>>? resourceIds = null,
        Action<IReadOnlyList<string>>? observeBatch = null,
        Func<string, Task<ExecutionStatus>>? executeAsync = null,
        CancellationToken cancellation = default)
    {
        Dictionary<string, ExecutionStatus> states = nodes.ToDictionary(n => n.Id,
            n => initialStatus?.Invoke(n.Id) ?? ExecutionStatus.Pending, StringComparer.Ordinal);
        bool committed = false;
        bool authorized = false;
        using CancellationTokenSource stop = new();

        Task Confirm()
        {
            Check(committed, "dispatch authorization without a completed checkpoint");
            events.Add("gate");
            authorized = true;
            return Task.CompletedTask;
        }

        await ExecutionScheduler.RunAsync(new ExecutionPlan<string>(nodes), jobs,
            stop,
            new ExecutionSchedulerHooks<string, ExecutionStatus, string>
            {
                GetStatus = id =>
                {
                    observeStatusRead?.Invoke();
                    return states[id];
                },
                Conflicts = (a, b) => a.Exclusive || b.Exclusive ||
                                      (conflict?.Invoke(a.Id, b.Id) ?? false),
                ResourceIds = resourceIds,
                MarkCanceled = node => states[node.Id] = ExecutionStatus.Canceled,
                MarkBlocked = node => states[node.Id] = ExecutionStatus.Blocked,
                BeforeReserve = (_, _) => Task.CompletedTask,
                Reserve = node =>
                {
                    events.Add("reserve:" + node.Id);
                    states[node.Id] = ExecutionStatus.Running;
                    return node.Id;
                },
                PersistCheckpoint = () =>
                {
                    events.Add("save");
                    committed = false;
                    authorized = false;
                    if (failOnCheckpoint)
                    {
                        throw new IOException("injected checkpoint failure");
                    }

                    committed = true;
                    return Task.CompletedTask;
                },
                ConfirmDispatch = observeBatch is null ? _ => Confirm() : null,
                ConfirmDispatchBatch = observeBatch is null
                    ? null
                    : (ids, _) =>
                    {
                        Check(committed, "batch gate invoked before persistence");
                        observeBatch(ids);
                        return Confirm();
                    },
                BeforeExecute = (_, _) => Task.CompletedTask,
                Execute = (node, _, _) =>
                {
                    Check(committed && authorized && states[node.Id] == ExecutionStatus.Running,
                        "executor ran before checkpoint and gate");
                    events.Add("execute:" + node.Id);
                    return executeAsync?.Invoke(node.Id) ?? Task.FromResult(outcome(node.Id));
                },
                AfterExecute = (_, _) => failAfterExecution
                    ? Task.FromException(new InvalidOperationException("injected post-execution failure"))
                    : Task.CompletedTask,
                Complete = (node, result) => states[node.Id] = result,
                DrainInFlight = (node, result) =>
                {
                    events.Add("drain:" + node.Id);
                    states[node.Id] = result;
                }
            }, cancellation: cancellation);
        return states;
    }

    private static void Equal(IEnumerable<string> expected, IEnumerable<string> actual, string message)
    {
        if (!expected.SequenceEqual(actual))
        {
            throw new System.Diagnostics.UnreachableException(
                $"{message}: expected {string.Join(",", expected)}, got {string.Join(",", actual)}");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new System.Diagnostics.UnreachableException("Neutral Execution Engine: " + message);
        }
    }
}