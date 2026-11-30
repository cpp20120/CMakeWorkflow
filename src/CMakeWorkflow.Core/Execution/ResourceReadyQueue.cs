namespace CMakeWorkflow.Core.Execution;

/// <summary>Indexes ready nodes by resource; only queue heads can compete for admission.</summary>
/// <remarks>All queues share declaration order, so the earliest waiter cannot be blocked by another waiter.
/// Holding a resource never wakes every waiter. A multi-resource waiter may impose head-of-line blocking.
/// All access is serialized by the execution scheduler.</remarks>
internal sealed class ResourceReadyQueue(int[][] requirements, SortedSet<int> runnable)
{
    private readonly Dictionary<int, SortedSet<int>> queues = [];
    private readonly HashSet<int> occupied = [];
    private readonly HashSet<int> queued = [];
    private readonly int[] unavailable = new int[requirements.Length];

    internal void Enqueue(int index)
    {
        _ = queued.Add(index);
        unavailable[index] = requirements[index].Length;
        foreach (int resource in requirements[index])
        {
            if (!queues.TryGetValue(resource, out SortedSet<int>? queue))
            {
                queue = [];
                queues.Add(resource, queue);
            }

            int previous = queue.Count == 0 ? -1 : queue.Min;
            _ = queue.Add(index);
            if (queue.Min != index || occupied.Contains(resource))
            {
                continue;
            }

            if (previous >= 0)
            {
                unavailable[previous]++;
                _ = runnable.Remove(previous);
            }

            unavailable[index]--;
        }

        if (unavailable[index] == 0)
        {
            _ = runnable.Add(index);
        }
    }

    internal void Acquire(int index)
    {
        foreach (int resource in requirements[index])
        {
            if (!occupied.Add(resource))
            {
                throw new InvalidOperationException("Execution resource is already owned.");
            }

            unavailable[index]++;
        }

        _ = runnable.Remove(index);
    }

    internal void Remove(int index)
    {
        if (!queued.Remove(index))
        {
            return;
        }

        _ = runnable.Remove(index);
        foreach (int resource in requirements[index])
        {
            SortedSet<int> queue = queues[resource];
            bool wasHead = queue.Min == index;
            _ = queue.Remove(index);
            if (wasHead && queue.Count > 0 && !occupied.Contains(resource))
            {
                Unblock(queue.Min);
            }
        }
    }

    internal void Release(int index)
    {
        foreach (int resource in requirements[index])
        {
            _ = occupied.Remove(resource);
            if (queues.TryGetValue(resource, out SortedSet<int>? queue) && queue.Count > 0)
            {
                Unblock(queue.Min);
            }
        }
    }

    internal void Clear()
    {
        queues.Clear();
        queued.Clear();
        runnable.Clear();
    }

    private void Unblock(int index)
    {
        if (--unavailable[index] == 0)
        {
            _ = runnable.Add(index);
        }
    }
}

/// <summary>Interns domain resource namespaces without conflating path and named-resource equality.</summary>
internal sealed class ExecutionResourceCatalog
{
    private readonly Dictionary<string, Dictionary<string, int>> namespaces = new(StringComparer.Ordinal);
    private int next;

    internal int Intern(string scope, string key, StringComparer comparer)
    {
        if (!namespaces.TryGetValue(scope, out Dictionary<string, int>? keys))
        {
            keys = new(comparer);
            namespaces.Add(scope, keys);
        }

        if (!keys.TryGetValue(key, out int id))
        {
            id = next++;
            keys.Add(key, id);
        }

        return id;
    }
}
