namespace CMakeWorkflow.CMake.Planning;

/// <summary>Answers only the prerequisite predicates needed by planning.</summary>
/// <remarks>
/// Record producers in topological order; queries may only target nodes whose
/// prerequisites have been recorded. Cached ancestor answers remain valid when
/// later producers are registered. No per-node transitive ancestor set is built.
/// </remarks>
internal sealed class WorkflowPrerequisiteIndex(IReadOnlyDictionary<string, string[]> dependencies)
{
    private readonly Dictionary<string, Dictionary<(bool Build, string? Configuration), Reachability>> trees =
        new(WorkflowPlanner.PathComparer);

    internal void Record(string id, string kind, string tree, string? configuration)
    {
        bool build = kind is "build" or "invoke";
        if (!build && kind != "configure")
        {
            return;
        }

        if (!trees.TryGetValue(tree, out Dictionary<(bool Build, string? Configuration), Reachability>? keys))
        {
            keys = [];
            trees.Add(tree, keys);
        }

        (bool Build, string? Configuration) key = (build, build ? configuration : null);
        if (!keys.TryGetValue(key, out Reachability? reachability))
        {
            reachability = new(dependencies);
            keys.Add(key, reachability);
        }

        reachability.Record(id);
    }

    internal bool HasConfigureAncestor(string id, string tree) => HasAncestor(id, tree, (false, null));

    internal bool HasBuildAncestor(string id, string tree, string? configuration) =>
        HasAncestor(id, tree, (true, configuration));

    private bool HasAncestor(string id, string tree, (bool Build, string? Configuration) key) =>
        trees.TryGetValue(tree, out Dictionary<(bool Build, string? Configuration), Reachability>? keys) &&
        keys.TryGetValue(key, out Reachability? reachability) && reachability.HasAncestor(id);

    // Memoize a strict-ancestor predicate, independently of whether a node is
    // itself a producer. Each visited node/edge is processed at most once per key.
    // Missing keys allocate nothing. Explicit frames avoid recursion on deep DAGs.
    private sealed class Reachability(IReadOnlyDictionary<string, string[]> dependencies)
    {
        private readonly HashSet<string> producers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> ancestors = new(StringComparer.Ordinal);

        internal void Record(string id) => _ = producers.Add(id);

        internal bool HasAncestor(string id)
        {
            if (ancestors.TryGetValue(id, out bool cached))
            {
                return cached;
            }

            Stack<(string Id, string[] Parents, int Next)> pending = new();
            pending.Push((id, dependencies[id], 0));
            while (pending.TryPop(out (string Id, string[] Parents, int Next) frame))
            {
                if (frame.Next == frame.Parents.Length)
                {
                    ancestors.Add(frame.Id, false);
                    continue;
                }

                string parent = frame.Parents[frame.Next];
                if (producers.Contains(parent))
                {
                    ancestors.Add(frame.Id, true);
                }
                else if (ancestors.TryGetValue(parent, out bool found))
                {
                    if (found)
                    {
                        ancestors.Add(frame.Id, true);
                    }
                    else
                    {
                        pending.Push((frame.Id, frame.Parents, frame.Next + 1));
                    }
                }
                else
                {
                    // Revisit this edge after its parent's answer is available.
                    pending.Push(frame);
                    pending.Push((parent, dependencies[parent], 0));
                }
            }

            return ancestors[id];
        }
    }
}
