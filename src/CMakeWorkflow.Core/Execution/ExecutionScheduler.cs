// Preserve the established namespace; folders only group implementation.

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
        IReadOnlyList<ExecutionNode<TPayload>> nodes = plan.Nodes;
        int count = nodes.Count;
        Dictionary<string, int> indices = new(count, StringComparer.Ordinal);
        ExecutionStatus[] statuses = new ExecutionStatus[count];
        bool[] pending = new bool[count];
        int[] unsatisfied = new int[count];
        List<int>?[] dependents = new List<int>?[count];
        SortedSet<int> ready = [];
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

        void AddReady(int index) => _ = (nodes[index].Exclusive ? exclusiveReady : ready).Add(index);

        void RemovePending(int index)
        {
            pending[index] = false;
            remaining--;
            _ = (nodes[index].Exclusive ? exclusiveReady : ready).Remove(index);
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

                // Original plan order and exclusive priority remain authoritative.
                // Conflicted candidates stay ready until another completion event.
                IEnumerable<int> candidates = exclusiveReady.Count > 0
                    ? new[] { exclusiveReady.Min }
                    : ready;
                List<(ExecutionNode<TPayload> Node, TReservation Reservation)> dispatch = [];
                foreach (int index in candidates)
                {
                    if (cancellation.IsCancellationRequested || active.Count + dispatch.Count >= jobs ||
                        needsAttention)
                    {
                        break;
                    }

                    ExecutionNode<TPayload> node = nodes[index];
                    if (active.Values.Any(a => hooks.Conflicts(node, a.Node)) ||
                        dispatch.Any(a => hooks.Conflicts(node, a.Node)))
                    {
                        continue;
                    }

                    await hooks.BeforeReserve(node, cancellation);
                    TReservation? reservation = hooks.Reserve(node);
                    needsAttention |= hooks.GetStatus(node.Id) == ExecutionStatus.NeedsAttention;
                    dispatch.Add((node, reservation));
                }

                // The ordered set must not be mutated during enumeration.
                foreach ((ExecutionNode<TPayload> Node, TReservation Reservation) in dispatch)
                {
                    RemovePending(indices[Node.Id]);
                }

                // The domain must commit the complete batch of 'running' intents
                // before authorization and before invoking *any* executor.
                await hooks.PersistCheckpoint();
                if (dispatch.Count != 0 && hooks.ConfirmDispatch is not null)
                {
                    await hooks.ConfirmDispatch(stop.Token);
                }

                foreach ((ExecutionNode<TPayload>? node, TReservation? reservation) in dispatch)
                {
                    await hooks.BeforeExecute(node, cancellation);
                    active.Add(node.Id, (node, hooks.Execute(node, reservation, stop.Token)));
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

                _ = await Task.WhenAny(active.Values.Select(a => a.Task));
                foreach (KeyValuePair<string, (ExecutionNode<TPayload> Node, Task<TResult> Task)> pair in active.Where(p => p.Value.Task.IsCompleted).ToArray())
                {
                    TResult? result = await pair.Value.Task;
                    await hooks.AfterExecute(pair.Value.Node, cancellation);
                    hooks.Complete(pair.Value.Node, result);
                    PublishOutcome(indices[pair.Key], hooks.GetStatus(pair.Key));
                    _ = active.Remove(pair.Key);
                }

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
