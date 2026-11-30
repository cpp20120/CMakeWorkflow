namespace CMakeWorkflow.CMake.Planning;

/// <summary>Validates graph selection without performing CMake inspection or execution.</summary>
internal static class WorkflowDag
{
    internal static void ValidateDependencies(string nodeId, IEnumerable<string> dependencies,
        IReadOnlySet<string> nodeIds)
    {
        foreach (string dependency in dependencies)
        {
            if (!nodeIds.Contains(dependency))
            {
                throw new ArgumentException($"{nodeId}: unknown dependency '{dependency}'.");
            }
        }
    }

    /// <summary>Validates the entire graph before returning topological order and selected prerequisite closure.</summary>
    /// <remarks>
    /// Caller supplies unique IDs and known dependency references. Cycles in unselected branches still fail.
    /// An empty only list selects every node; explicit selections include all transitive prerequisites.
    /// Ready nodes preserve declaration order, which does not guarantee parallel execution order.
    /// </remarks>
    /// <param name="orderedNodeIds">Stable declaration order for the complete graph.</param>
    /// <param name="dependencies">Complete dependency map indexed by every declared ID.</param>
    /// <param name="only">Optional selection expressed as a non-null list; unknown selected IDs fail.</param>
    internal static (List<string> OrderedIds, HashSet<string> SelectedIds) Select(
        IReadOnlyList<string> orderedNodeIds,
        IReadOnlyDictionary<string, string[]> dependencies,
        IReadOnlyList<string> only)
    {
        // Validate the whole graph, including unselected branches, before selection.
        int count = orderedNodeIds.Count;
        Dictionary<string, int> indices = new(count, StringComparer.Ordinal);
        int[] indegree = new int[count];
        int[] layers = new int[count];
        List<int>?[] children = new List<int>?[count];
        Queue<int> ready = new();
        for (int i = 0; i < count; i++)
        {
            indices.Add(orderedNodeIds[i], i);
        }

        for (int i = 0; i < count; i++)
        {
            string[] parents = dependencies[orderedNodeIds[i]];
            indegree[i] = parents.Length;
            foreach (string parent in parents)
            {
                (children[indices[parent]] ??= []).Add(i);
            }

            if (indegree[i] == 0)
            {
                ready.Enqueue(i);
            }
        }

        int visited = 0;
        int maxLayer = 0;
        while (ready.TryDequeue(out int index))
        {
            visited++;
            maxLayer = Math.Max(maxLayer, layers[index]);
            if (children[index] is not { } dependents)
            {
                continue;
            }

            foreach (int child in dependents)
            {
                layers[child] = Math.Max(layers[child], layers[index] + 1);
                if (--indegree[child] == 0)
                {
                    ready.Enqueue(child);
                }
            }
        }

        if (visited != count)
        {
            IEnumerable<string> remaining = orderedNodeIds.Where((_, i) => indegree[i] != 0);
            throw new ArgumentException(
                $"Workflow contains a dependency cycle: {string.Join(", ", remaining)}");
        }

        // The previous algorithm emitted whole ready layers in declaration order.
        // Bucket by longest prerequisite distance to preserve exactly that order.
        List<string>?[] buckets = new List<string>?[maxLayer + 1];
        for (int i = 0; i < count; i++)
        {
            (buckets[layers[i]] ??= []).Add(orderedNodeIds[i]);
        }

        List<string> orderedIds = new(count);
        foreach (List<string>? bucket in buckets)
        {
            if (bucket is not null)
            {
                orderedIds.AddRange(bucket);
            }
        }

        HashSet<string> knownIds = new(orderedNodeIds, StringComparer.Ordinal);
        HashSet<string> selectedIds = new(StringComparer.Ordinal);
        Stack<string> pending = new(only.Count == 0 ? orderedNodeIds : only);
        while (pending.TryPop(out string? id))
        {
            if (!knownIds.Contains(id))
            {
                throw new ArgumentException($"Unknown selected node '{id}'.");
            }

            if (!selectedIds.Add(id))
            {
                continue;
            }

            foreach (string dependency in dependencies[id])
            {
                pending.Push(dependency);
            }
        }

        return (orderedIds, selectedIds);
    }
}
