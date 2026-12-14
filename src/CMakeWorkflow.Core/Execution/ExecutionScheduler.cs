// Preserve the established namespace; folders only group implementation.

using System.Threading.Channels;

namespace CMakeWorkflow.Core.Execution;

// The scheduler owns ready/active admission and bounded dispatch. A domain
// adapter owns authoritative state, durable commits and dispatch authorization.
/// <summary>Admits ready nodes with bounded parallelism using domain-owned state and hooks.</summary>
/// <remarks>
/// Requires a validated finite acyclic graph and positive jobs. Dependencies must succeed before admission.
/// The domain supplies conflict rules, durable running intents and optional dispatch authorization.
/// The scheduler does not serialize evidence or acquire domain leases. On interruption it signals stop and
/// awaits tracked workers; callers retain their lease/cleanup responsibilities if worker drain itself fails.
/// </remarks>
internal static class ExecutionScheduler
{
    /// <summary>Schedules validated nodes after committing every batch of running intents.</summary>
    /// <remarks>
    /// Invokes reservation/state callbacks serially; returned Execute tasks may overlap up to jobs. Persists the
    /// complete batch before optional ConfirmDispatch and any Execute call. A persistence/gate exception prevents
    /// that batch from launching, but reserved intent is not automatically rolled back.
    /// In finally, requests stop and awaits tracked tasks in sequence, then calls DrainInFlight. Exceptions from
    /// cancellation callbacks, tasks or drain hooks can interrupt this cleanup and propagate. Domain owners must
    /// retain their own resource/lease obligations and must not infer quiescence merely from an exception.
    /// </remarks>
    /// <param name="plan">Validated finite graph; borrowed definitions must remain stable throughout scheduling.</param>
    /// <param name="jobs">Positive maximum active/admitted workers; caller validates this precondition.</param>
    /// <param name="stop">Caller-owned worker stop source; canceled here even on normal completion, never disposed here.</param>
    /// <param name="hooks">Domain state, conflict, persistence and execution callbacks; no leases are acquired by the scheduler.</param>
    /// <param name="cancellation">Admission lifetime used for pending-node cancellation and callback checks; callers link stop as needed.</param>
    internal static async Task RunAsync<TPayload, TResult, TReservation>(
        ExecutionPlan<TPayload> plan, int jobs, CancellationTokenSource stop,
        ExecutionSchedulerHooks<TPayload, TResult, TReservation> hooks, CancellationToken cancellation)
    {
        if (hooks.ConfirmDispatch is not null && hooks.ConfirmDispatchBatch is not null)
        {
            throw new ArgumentException("Only one dispatch gate may be configured.", nameof(hooks));
        }

        IReadOnlyList<ExecutionNode<TPayload>> nodes = plan.Nodes;
        int count = nodes.Count;
        Dictionary<string, int> indices = new(count, StringComparer.Ordinal);
        ExecutionStatus[] statuses = new ExecutionStatus[count];
        bool[] pending = new bool[count];
        int[] unsatisfied = new int[count];
        List<int>?[] dependents = new List<int>?[count];
        SortedSet<int> ready = [];
        ResourceReadyQueue? resources = hooks.ResourceIds is { } resourceIds
            ? new ResourceReadyQueue(
                [.. nodes.Select(node => (int[])[.. resourceIds(node).Distinct()])],
                ready)
            : null;
        SortedSet<int> exclusiveReady = [];
        Queue<int> blocked = new();
        int remaining = 0;
        bool needsAttention = false;
        for (int i = 0; i < count; i++)
        {
            indices.Add(nodes[i].Id, i);
            ExecutionStatus status = hooks.GetStatus(nodes[i].Id);
            statuses[i] = status;
            needsAttention |= status == ExecutionStatus.NeedsAttention;
            if (status != ExecutionStatus.Succeeded)
            {
                pending[i] = true;
                remaining++;
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (!pending[i])
            {
                continue;
            }

            foreach (string dependency in nodes[i].Dependencies)
            {
                int parent = indices[dependency];
                if (statuses[parent] == ExecutionStatus.Succeeded)
                {
                    continue;
                }

                unsatisfied[i]++;
                (dependents[parent] ??= []).Add(i);
                if (Blocks(statuses[parent]))
                {
                    blocked.Enqueue(i);
                }
            }

            if (unsatisfied[i] == 0)
            {
                AddReady(i);
            }
        }

        void AddReady(int index)
        {
            if (nodes[index].Exclusive)
            {
                _ = exclusiveReady.Add(index);
            }
            else if (resources is not null)
            {
                resources.Enqueue(index);
            }
            else
            {
                _ = ready.Add(index);
            }
        }

        void RemovePending(int index)
        {
            pending[index] = false;
            remaining--;
            if (nodes[index].Exclusive)
            {
                _ = exclusiveReady.Remove(index);
            }
            else if (resources is not null)
            {
                resources.Remove(index);
            }
            else
            {
                _ = ready.Remove(index);
            }
        }

        void PublishOutcome(int index, ExecutionStatus status)
        {
            needsAttention |= status == ExecutionStatus.NeedsAttention;
            if (dependents[index] is not { } children)
            {
                return;
            }

            // Terminal dependency events visit only their outgoing edges.
            foreach (int child in children)
            {
                if (!pending[child])
                {
                    continue;
                }

                if (Blocks(status))
                {
                    blocked.Enqueue(child);
                }
                else if (status == ExecutionStatus.Succeeded && --unsatisfied[child] == 0)
                {
                    AddReady(child);
                }
            }
        }

        Dictionary<string, (ExecutionNode<TPayload> Node, Task<TResult> Task)> active = new(StringComparer.Ordinal);
        Channel<string> completions = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            AllowSynchronousContinuations = false
        });
        bool exclusiveActive = false;
        try
        {
            while (remaining > 0 || active.Count > 0)
            {
                if (needsAttention && active.Count == 0)
                {
                    break;
                }

                if (cancellation.IsCancellationRequested)
                {
                    // Cancellation performs one terminal sweep, never a scan per admission.
                    if (remaining > 0)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            if (pending[i])
                            {
                                hooks.MarkCanceled(nodes[i]);
                                pending[i] = false;
                            }
                        }

                        remaining = 0;
                        resources?.Clear();
                        ready.Clear();
                        exclusiveReady.Clear();
                        blocked.Clear();
                    }
                }
                else
                {
                    while (blocked.TryDequeue(out int index))
                    {
                        if (!pending[index])
                        {
                            continue;
                        }

                        hooks.MarkBlocked(nodes[index]);
                        RemovePending(index);
                        PublishOutcome(index, ExecutionStatus.Blocked);
                    }
                }

                List<(ExecutionNode<TPayload> Node, TReservation Reservation)> dispatch = [];

                bool CanAdmit() => !cancellation.IsCancellationRequested &&
                                   active.Count + dispatch.Count < jobs && !needsAttention;

                async Task ReserveAsync(int index)
                {
                    ExecutionNode<TPayload> node = nodes[index];
                    await hooks.BeforeReserve(node, cancellation);
                    TReservation? reservation = hooks.Reserve(node);
                    needsAttention |= hooks.GetStatus(node.Id) == ExecutionStatus.NeedsAttention;
                    dispatch.Add((node, reservation));
                }

                if (resources is not null)
                {
                    // An exclusive-ready node retains priority and drains active work.
                    if (exclusiveReady.Count > 0)
                    {
                        if (active.Count == 0 && CanAdmit())
                        {
                            int index = exclusiveReady.Min;
                            await ReserveAsync(index);
                            RemovePending(index);
                            exclusiveActive = true;
                        }
                    }
                    else if (!exclusiveActive)
                    {
                        while (ready.Count > 0 && CanAdmit())
                        {
                            int index = ready.Min;
                            await ReserveAsync(index);
                            resources.Acquire(index);
                            RemovePending(index);
                        }
                    }
                }
                else
                {
                    // Compatibility path for callers with arbitrary conflict predicates.
                    IEnumerable<int> candidates = exclusiveReady.Count > 0
                        ? new[] { exclusiveReady.Min }
                        : ready;
                    foreach (int index in candidates)
                    {
                        if (!CanAdmit())
                        {
                            break;
                        }

                        ExecutionNode<TPayload> node = nodes[index];
                        if (active.Values.Any(a => hooks.Conflicts(node, a.Node)) ||
                            dispatch.Any(a => hooks.Conflicts(node, a.Node)))
                        {
                            continue;
                        }

                        await ReserveAsync(index);
                    }

                    foreach ((ExecutionNode<TPayload> Node, TReservation Reservation) in dispatch)
                    {
                        RemovePending(indices[Node.Id]);
                    }
                }

                // The domain must commit the complete batch of 'running' intents
                // before authorization and before invoking *any* executor.
                await hooks.PersistCheckpoint();
                if (dispatch.Count != 0)
                {
                    if (hooks.ConfirmDispatchBatch is { } confirmBatch)
                    {
                        string[] selected = new string[dispatch.Count];
                        for (int i = 0; i < selected.Length; i++)
                        {
                            selected[i] = dispatch[i].Node.Id;
                        }

                        await confirmBatch(Array.AsReadOnly(selected), stop.Token);
                    }
                    else if (hooks.ConfirmDispatch is { } confirm)
                    {
                        await confirm(stop.Token);
                    }
                }

                foreach ((ExecutionNode<TPayload>? node, TReservation? reservation) in dispatch)
                {
                    await hooks.BeforeExecute(node, cancellation);
                    Task<TResult> task = hooks.Execute(node, reservation, stop.Token);
                    active.Add(node.Id, (node, task));
                    if (task.IsCompleted)
                    {
                        _ = completions.Writer.TryWrite(node.Id);
                    }
                    else
                    {
                        // Notification only: the scheduler still observes the original task/result.
                        task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() =>
                        {
                            _ = completions.Writer.TryWrite(node.Id);
                        });
                    }
                }

                if (active.Count == 0)
                {
                    if (needsAttention)
                    {
                        break;
                    }

                    if (remaining > 0)
                    {
                        if (cancellation.IsCancellationRequested)
                        {
                            continue;
                        }

                        throw new InvalidOperationException("No schedulable workflow node.");
                    }

                    break;
                }

                string completedId = await completions.Reader.ReadAsync(CancellationToken.None);
                // Bound each drain by the currently admitted set. No active scan or WhenAny.
                int completedBudget = active.Count;
                do
                {
                    (ExecutionNode<TPayload> node, Task<TResult> task) = active[completedId];
                    TResult? result = await task;
                    await hooks.AfterExecute(node, cancellation);
                    hooks.Complete(node, result);
                    int index = indices[completedId];
                    PublishOutcome(index, hooks.GetStatus(completedId));
                    _ = active.Remove(completedId);
                    if (resources is not null)
                    {
                        if (node.Exclusive)
                        {
                            exclusiveActive = false;
                        }
                        else
                        {
                            resources.Release(index);
                        }
                    }
                } while (--completedBudget > 0 && completions.Reader.TryRead(out completedId!));

                await hooks.PersistCheckpoint();
            }
        }
        finally
        {
            // An interrupted scheduler must not release domain leases while
            // an admitted worker may still be producing external effects.
            await stop.CancelAsync();
            foreach (KeyValuePair<string, (ExecutionNode<TPayload> Node, Task<TResult> Task)> pair in active)
            {
                TResult? result = await pair.Value.Task;
                hooks.DrainInFlight(pair.Value.Node, result);
            }
        }
    }

    private static bool Blocks(ExecutionStatus status) =>
        status is ExecutionStatus.Failed or ExecutionStatus.Blocked or ExecutionStatus.Canceled;
}