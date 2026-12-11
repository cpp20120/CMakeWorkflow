using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Performance;

internal enum Topology
{
    Independent, Chain, FanOut, FanIn, Diamond, Layered, Tree, Sparse, Dense, Mixed, Disconnected, Selective
}

internal sealed record Workload(Topology Topology, int Nodes, int Seed = 42, int Jobs = 1,
    int? Edges = null, double? Density = null, int Depth = 8, int MaxFanIn = int.MaxValue,
    int MaxFanOut = int.MaxValue, int DurationMs = 0, int PayloadBytes = 0, int FailEvery = 0,
    int? CancelAfter = null, int Artifacts = 0, int ArtifactBytes = 0, int EdgeBudget = 2_000_000,
    bool AllowLarge = false, bool ResourceContention = false)
{
    internal void Validate()
    {
        if (Nodes < 1 || Nodes > (AllowLarge ? 500_000 : 100_000) || Jobs is < 1 or > 64 ||
            Depth < 1 || MaxFanIn < 0 || MaxFanOut < 0 || DurationMs is < 0 or > 60_000 ||
            PayloadBytes is < 0 or > 1_048_576 || FailEvery < 0 || CancelAfter < 1 ||
            CancelAfter > Nodes || Artifacts is < 0 or > 100 || ArtifactBytes is < 0 or > 16_777_216 ||
            EdgeBudget is < 0 or > 10_000_000 || Edges < 0 ||
            (Density is double density && (!double.IsFinite(density) || density is < 0 or > 1)) ||
            (Edges.HasValue && Density.HasValue) ||
            ((Edges.HasValue || Density.HasValue) && Topology is not (Topology.Sparse or Topology.Dense)))
        {
            throw new ArgumentException("Invalid workload configuration.");
        }

        if (Nodes * ((2L * PayloadBytes) + ((long)Artifacts * ArtifactBytes)) > 1_073_741_824)
        {
            throw new ArgumentException("The workload exceeds the 1 GiB requested output budget.");
        }
    }

    internal bool Fails(int index) => FailEvery > 0 && (index + 1) % FailEvery == 0;
}

internal sealed class SyntheticDag
{
    private SyntheticDag(Workload spec, int[][] parents, int edges, int[] selection)
    {
        Spec = spec;
        Parents = parents;
        EdgeCount = edges;
        Selection = selection;
        Ids = [.. Enumerable.Range(0, spec.Nodes).Select(index => FormattableString.Invariant($"node-{index:D6}"))];
        Dependencies = Ids.Select((id, index) => (id, index)).ToDictionary(entry => entry.id,
            entry => parents[entry.index].Select(parent => Ids[parent]).ToArray(), StringComparer.Ordinal);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(spec));
        foreach (int[] row in parents)
        {
            hash.AppendData(Encoding.UTF8.GetBytes("\n" + string.Join(',', row.Select(parent =>
                parent.ToString(CultureInfo.InvariantCulture)))));
        }

        hash.AppendData(Encoding.UTF8.GetBytes("\nselect:" + string.Join(',', selection.Select(index => Ids[index]))));
        Identity = Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal Workload Spec { get; }
    internal int[][] Parents { get; }
    internal string[] Ids { get; }
    internal Dictionary<string, string[]> Dependencies { get; }
    internal int EdgeCount { get; }
    internal int[] Selection { get; }
    internal string Identity { get; }

    [SuppressMessage("Security", "CA5394", Justification = "A seeded pseudo-random source generates reproducible non-security benchmark graphs.")]
    internal static SyntheticDag Generate(Workload spec)
    {
        spec.Validate();
        int count = spec.Nodes;
        List<int>[] rows = [.. Enumerable.Range(0, count).Select(_ => new List<int>())];
        int[] outgoing = new int[count];
        int edges = 0;

        void Add(int parent, int child)
        {
            if (rows[child].Count >= spec.MaxFanIn || outgoing[parent] >= spec.MaxFanOut || edges >= spec.EdgeBudget)
            {
                throw new ArgumentException("Topology exceeds a configured fan or edge limit.", nameof(spec));
            }

            rows[child].Add(parent);
            outgoing[parent]++;
            edges++;
        }

        if (spec.Topology is Topology.Sparse or Topology.Dense)
        {
            long possible = (long)count * (count - 1) / 2;
            long requested = spec.Edges ?? (spec.Density.HasValue
                ? (long)Math.Round(possible * spec.Density.Value)
                : spec.Topology == Topology.Sparse ? Math.Min(possible, 3L * count) : possible);
            if (requested > possible || requested > spec.EdgeBudget)
            {
                throw new ArgumentException("Requested edge count exceeds DAG capacity or edge budget.", nameof(spec));
            }

            // Floyd sampling without replacement. The rank space is implicit, even for 100,000 nodes.
            Random random = new(spec.Seed);
            HashSet<long> ranks = new((int)requested);
            for (long rank = possible - requested; rank < possible; rank++)
            {
                if (!ranks.Add(random.NextInt64(rank + 1)))
                {
                    _ = ranks.Add(rank);
                }
            }

            int child = 1;
            foreach (long rank in ranks.Order())
            {
                while ((long)child * (child + 1) / 2 <= rank)
                {
                    child++;
                }

                Add((int)(rank - ((long)child * (child - 1) / 2)), child);
            }
        }
        else
        {
            int width = ((count - 1) / spec.Depth) + 1;
            for (int i = 1; i < count; i++)
            {
                switch (spec.Topology)
                {
                    case Topology.Independent: break;
                    case Topology.Chain: Add(i - 1, i); break;
                    case Topology.FanOut: Add(0, i); break;
                    case Topology.FanIn:
                        if (i == count - 1)
                        {
                            for (int parent = 0; parent < i; parent++)
                            {
                                Add(parent, i);
                            }
                        }
                        break;
                    case Topology.Diamond:
                        int phase = i % 3;
                        if (phase == 0)
                        {
                            Add(i - 2, i);
                            Add(i - 1, i);
                        }
                        else
                        {
                            Add(i - phase, i);
                        }
                        break;
                    case Topology.Layered:
                        if (i >= width)
                        {
                            Add(i - width, i);
                        }

                        if (width > 1 && i >= width)
                        {
                            Add(i - width + ((i % width == 0) ? 1 : -1), i);
                        }

                        break;
                    case Topology.Tree: Add((i - 1) / 2, i); break;
                    case Topology.Mixed:
                        if (i % 5 != 0)
                        {
                            Add(i - 1, i);
                        }

                        if (i > 7)
                        {
                            Add(i / 3, i);
                        }

                        break;
                    case Topology.Disconnected:
                    case Topology.Selective:
                        if (i % width != 0)
                        {
                            Add(i - 1, i);
                        }

                        break;
                    case Topology.Sparse:
                    case Topology.Dense:
                    default: throw new ArgumentOutOfRangeException(nameof(spec));
                }
            }
        }

        int[][] parents = [.. rows.Select(row => row.ToArray())];
        ValidateGraph(parents, edges);
        return new(spec, parents, edges, spec.Topology == Topology.Selective ? [count - 1] : []);
    }

    internal static void ValidateGraph(int[][] parents, int expectedEdges)
    {
        int[] indegree = new int[parents.Length];
        List<int>?[] children = new List<int>?[parents.Length];
        Queue<int> ready = new();
        int edges = 0;
        for (int node = 0; node < parents.Length; node++)
        {
            int[] row = parents[node];
            if (row.Length == 0)
            {
                ready.Enqueue(node);
            }

            HashSet<int>? unique = row.Length > 1 ? [] : null;
            foreach (int parent in row)
            {
                if ((uint)parent >= (uint)parents.Length || parent == node || unique?.Add(parent) == false)
                {
                    throw new InvalidDataException("Invalid DAG edge.");
                }

                (children[parent] ??= []).Add(node);
                edges++;
            }

            indegree[node] = row.Length;
        }

        int visited = 0;
        while (ready.TryDequeue(out int node))
        {
            visited++;
            foreach (int child in children[node] ?? [])
            {
                if (--indegree[child] == 0)
                {
                    ready.Enqueue(child);
                }
            }
        }

        if (visited != parents.Length || edges != expectedEdges)
        {
            throw new InvalidDataException("DAG failed independent cycle or edge-count validation.");
        }
    }

    internal WorkflowDocument Document(string buildDirectory) => new()
    {
        SchemaVersion = 2,
        Contexts = new(StringComparer.Ordinal) { ["build"] = new() { BuildDirectory = buildDirectory } },
        Nodes = [.. Ids.Select((id, index) => new WorkflowNode
        {
            Id = id, Kind = "inspect", Context = "build", DependsOn = [.. Dependencies[id]],
            Exclusive = IsExclusive(index),
            Resources = Resource(index) is int resource ? [FormattableString.Invariant($"resource-{resource}")] : []
        })]
    };

    internal bool IsExclusive(int index) => Spec.ResourceContention && index % 17 == 0;
    internal int? Resource(int index) => Spec.ResourceContention && index % 5 != 0 ? index % 4 : null;
}
