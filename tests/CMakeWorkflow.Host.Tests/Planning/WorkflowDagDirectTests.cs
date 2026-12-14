using System.Collections;
using System.Diagnostics.CodeAnalysis;
using CMakeWorkflow.CMake.Planning;

namespace CMakeWorkflow.Host.Tests.Planning;

internal static class WorkflowDagDirectTests
{
    public static void Run()
    {
        OrderingAndClosure();
        ValidationAndFailures();
        ScaleAndPrerequisites();
        LateProducerPrunesPrefix();
        Console.WriteLine("Workflow DAG direct checks passed.");
    }

    private static void ScaleAndPrerequisites()
    {
        const int count = 20000;
        string[] ids =
        [
            .. Enumerable.Range(0, count).Select(i =>
                "node-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))
        ];
        Dictionary<string, string[]> dependencies = new(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            dependencies.Add(ids[i], i == 0 ? [] : [ids[i - 1]]);
        }

        string[] reversed = [.. ids.Reverse()];
        (List<string> OrderedIds, HashSet<string> SelectedIds) =
            WorkflowDag.Select(reversed, dependencies, [ids[^1]]);
        Equal(ids, OrderedIds, "deep reverse chain order");
        Check(SelectedIds.Count == count, "deep chain closure");
        Equal(ids, WorkflowDag.Select(ids, ids.ToDictionary(id => id, _ => Array.Empty<string>(),
            StringComparer.Ordinal), []).OrderedIds, "wide independent declaration order");

        WorkflowPrerequisiteIndex index = new(dependencies, ids);
        index.Record(ids[0], "configure", "tree", "Debug");
        index.Record(ids[1], "build", "tree", "Debug");
        Check(!index.HasConfigureAncestor(ids[0], "tree"), "strict ancestor excludes self");
        Check(index.HasConfigureAncestor(ids[^1], "tree"), "deep configure ancestor");
        Check(index.HasBuildAncestor(ids[^1], "tree", "Debug"), "deep build ancestor");
        Check(!index.HasBuildAncestor(ids[^1], "tree", "debug"), "configuration is ordinal");
        Check(!index.HasBuildAncestor(ids[^1], "tree", null), "null configuration differs");
        Check(!index.HasConfigureAncestor(ids[^1], "other"), "tree isolation");
        Check(index.HasConfigureAncestor(ids[^1], "TREE") == OperatingSystem.IsWindows(),
            "platform tree comparison");
        for (int i = 1; i < count; i++)
        {
            Check(index.HasConfigureAncestor(ids[i], "tree"), "cached configure ancestor");
        }

        // A later producer cannot change a cached answer about an earlier node.
        WorkflowPrerequisiteIndex incremental = new(dependencies, ids);
        incremental.Record(ids[0], "configure", "other", null);
        Check(!incremental.HasConfigureAncestor(ids[1], "tree"), "missing key");
        incremental.Record(ids[1], "configure", "tree", null);
        Check(!incremental.HasConfigureAncestor(ids[1], "tree"), "new producer is not its own ancestor");
        Check(incremental.HasConfigureAncestor(ids[2], "tree"), "later producer visible to descendants");

        Dictionary<string, string[]> diamond = new(StringComparer.Ordinal)
        {
            ["root"] = [],
            ["left"] = ["root"],
            ["right"] = ["root"],
            ["join"] = ["left", "right"],
            ["unrelated"] = []
        };
        WorkflowPrerequisiteIndex branchIndex = new(diamond, ["root", "left", "right", "join", "unrelated"]);
        branchIndex.Record("root", "configure", "tree", null);
        branchIndex.Record("left", "invoke", "tree", null);
        Check(!branchIndex.HasBuildAncestor("right", "tree", null), "cached false on sibling");
        Check(branchIndex.HasBuildAncestor("join", "tree", null), "fan-in invoke prerequisite");
        Check(branchIndex.HasConfigureAncestor("join", "tree"), "fan-in configure prerequisite");
        Check(!branchIndex.HasConfigureAncestor("unrelated", "tree"), "unrelated producer is not an ancestor");
        branchIndex.Record("unrelated", "invoke", "tree", null);
        Check(!branchIndex.HasBuildAncestor("right", "tree", null), "later unrelated producer preserves cached false");
    }

    private static void LateProducerPrunesPrefix()
    {
        const int count = 4096;
        const int keys = 256;
        string[] prefix =
        [
            .. Enumerable.Range(0, count).Select(i =>
                "prefix-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))
        ];
        Dictionary<string, string[]> graph = new(StringComparer.Ordinal);
        List<string> order = [.. prefix];
        for (int i = 0; i < count; i++)
        {
            graph.Add(prefix[i], i == 0 ? [] : [prefix[i - 1]]);
        }

        for (int i = 0; i < keys; i++)
        {
            string suffix = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string producer = "producer-" + suffix;
            string sibling = "sibling-" + suffix;
            string consumer = "consumer-" + suffix;
            graph.Add(producer, [prefix[^1]]);
            graph.Add(sibling, [prefix[^1]]);
            graph.Add(consumer, [sibling, producer]);
            order.AddRange([producer, sibling, consumer]);
        }

        CountingDependencies dependencies = new(graph);
        WorkflowPrerequisiteIndex index = new(dependencies, order);
        for (int i = 0; i < keys; i++)
        {
            string suffix = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            index.Record("producer-" + suffix, "configure", "tree-" + suffix, null);
            Check(!index.HasConfigureAncestor("sibling-" + suffix, "tree-" + suffix),
                "a shared earlier prefix cannot contain a late producer");
            Check(index.HasConfigureAncestor("consumer-" + suffix, "tree-" + suffix),
                "a late producer remains visible across fan-in");
        }

        Check(dependencies.Reads == keys * 2, "distinct late keys must not rescan the long prefix");
    }

    private sealed class CountingDependencies(Dictionary<string, string[]> graph)
        : IReadOnlyDictionary<string, string[]>
    {
        internal int Reads { get; private set; }

        public string[] this[string key]
        {
            get
            {
                Reads++;
                return graph[key];
            }
        }

        public int Count => graph.Count;
        public IEnumerable<string> Keys => graph.Keys;
        public IEnumerable<string[]> Values => graph.Values;
        public bool ContainsKey(string key) => graph.ContainsKey(key);

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string[] value) =>
            graph.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, string[]>> GetEnumerator() => graph.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void OrderingAndClosure()
    {
        (List<string>? OrderedIds, HashSet<string>? SelectedIds) = Select([("a", "b"), ("b", ""), ("c", "")], []);
        Equal(["b", "c", "a"], OrderedIds, "stable layer order");
        SetEqual(["a", "b", "c"], SelectedIds, "empty selection selects all");

        (List<string> OrderedIds, HashSet<string> SelectedIds) diamond =
            Select([("a", "b,c"), ("b", "d"), ("c", "d"), ("d", ""), ("e", "")], []);
        Equal(["d", "e", "b", "c", "a"], diamond.OrderedIds, "diamond and ready-root order");

        (List<string> OrderedIds, HashSet<string> SelectedIds) branches = Select([
            ("left", "left-root"), ("left-root", ""), ("right", "right-root"),
            ("right-root", "")
        ], []);
        Equal(["left-root", "right-root", "left", "right"], branches.OrderedIds,
            "independent branches");

        (List<string> OrderedIds, HashSet<string> SelectedIds) selected = Select([("a", "b"), ("b", ""), ("c", "")],
            ["a"]);
        Equal(["b", "c", "a"], selected.OrderedIds, "full ordering does not depend on selection");
        SetEqual(["a", "b"], selected.SelectedIds, "single transitive closure");

        (List<string> OrderedIds, HashSet<string> SelectedIds) repeated = Select([("a", "b"), ("b", ""), ("c", "")],
            ["a", "a", "c"]);
        SetEqual(["a", "b", "c"], repeated.SelectedIds, "multiple duplicate selection");

        (List<string> OrderedIds, HashSet<string> SelectedIds) deep =
            Select([("a", "b"), ("b", "c"), ("c", ""), ("unrelated", "")], ["a"]);
        SetEqual(["a", "b", "c"], deep.SelectedIds, "multi-level transitive closure");

        (List<string> OrderedIds, HashSet<string> SelectedIds) caseDistinct = Select([("Alpha", ""), ("alpha", "")],
            ["Alpha"]);
        SetEqual(["Alpha"], caseDistinct.SelectedIds, "ordinal selection IDs");
        Equal(["Alpha", "alpha"], caseDistinct.OrderedIds, "case-distinct node IDs");

        (List<string> OrderedIds, HashSet<string> SelectedIds) singleton = Select([("solo", "")], ["solo"]);
        Equal(["solo"], singleton.OrderedIds, "singleton order");
        SetEqual(["solo"], singleton.SelectedIds, "singleton selection");

        (List<string> OrderedIds, HashSet<string> SelectedIds) opaqueIds = Select(
            [("opaque node", "dependency / worker"), ("dependency / worker", "")],
            ["opaque node"]);
        Equal(["dependency / worker", "opaque node"], opaqueIds.OrderedIds,
            "graph IDs have no domain identifier validation");
    }

    private static void ValidationAndFailures()
    {
        WorkflowDag.ValidateDependencies("consumer", ["known"],
            new HashSet<string>(["known"], StringComparer.Ordinal));
        Throws<ArgumentException>(
            () => WorkflowDag.ValidateDependencies("consumer", ["missing", "also-missing"],
                new HashSet<string>(StringComparer.Ordinal)),
            "consumer: unknown dependency 'missing'.", "first unknown dependency wins");
        Throws<ArgumentException>(
            () => WorkflowDag.ValidateDependencies("consumer", ["Known"],
                new HashSet<string>(["known"], StringComparer.Ordinal)),
            "consumer: unknown dependency 'Known'.", "dependency validation is ordinal");

        Throws<ArgumentException>(() => Select([("self", "self")], []),
            "Workflow contains a dependency cycle: self", "self-cycle diagnostic");
        Throws<ArgumentException>(() => Select([("a", "b"), ("b", "a"), ("blocked", "a"), ("free", "")], ["free"]),
            "Workflow contains a dependency cycle: a, b, blocked", "cycle includes downstream blocked nodes");
        Throws<ArgumentException>(() => Select([("selected", ""), ("a", "b"), ("b", "a")], ["selected"]),
            "Workflow contains a dependency cycle: a, b", "unselected cycle precedes selection");
        Throws<ArgumentException>(() => Select([("a", "b"), ("b", "a")], ["missing"]),
            "Workflow contains a dependency cycle: a, b", "cycle precedes unknown selection");
        Throws<ArgumentException>(() => Select([("a", "")], ["missing"]),
            "Unknown selected node 'missing'.", "unknown selection diagnostic");
        Throws<ArgumentException>(() => Select([("Alpha", "")], ["alpha"]),
            "Unknown selected node 'alpha'.", "selection is ordinal");
        Throws<ArgumentException>(() => Select([("a", "")], ["first-missing", "last-missing"]),
            "Unknown selected node 'last-missing'.", "stack selection error precedence");
    }

    private static (List<string> OrderedIds, HashSet<string> SelectedIds) Select(
        (string Id, string Dependencies)[] entries, IReadOnlyList<string> only)
    {
        string[] ids = [.. entries.Select(entry => entry.Id)];
        Dictionary<string, string[]> dependencies = entries.ToDictionary(entry => entry.Id,
            entry => entry.Dependencies.Length == 0
                ? []
                : entry.Dependencies.Split(',', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.Ordinal);
        return WorkflowDag.Select(ids, dependencies, only);
    }

    private static void Throws<T>(Action action, string message, string name) where T : Exception
    {
        try
        {
            action();
        }
        catch (T error)
        {
            Check(error.GetType() == typeof(T), name + " exception type: " + error.GetType().FullName);
            Check(error.Message == message, name + " diagnostic: " + error.Message);
            return;
        }

        throw new System.Diagnostics.UnreachableException(name + " expected " + typeof(T).Name);
    }

    private static void Equal(IEnumerable<string> expected, IEnumerable<string> actual, string name)
    {
        string[] left = [.. expected];
        string[] right = [.. actual];
        Check(left.SequenceEqual(right), name + ": expected [" + string.Join(", ", left) + "] got [" +
                                         string.Join(", ", right) + "]");
    }

    private static void SetEqual(IEnumerable<string> expected, IReadOnlySet<string> actual, string name)
    {
        HashSet<string> expectedSet = new(expected, StringComparer.Ordinal);
        Check(expectedSet.SetEquals(actual), name + ": set did not match expected values");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new System.Diagnostics.UnreachableException(message);
        }
    }
}