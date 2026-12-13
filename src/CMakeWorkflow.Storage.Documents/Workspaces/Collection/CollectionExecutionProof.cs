using System.Collections.Immutable;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

internal sealed record CollectionGraphProgress(string UnchangedGraph, ImmutableArray<CollectionMemberProof> Units)
{
    internal CollectionExecutionProof ToIntent() =>
        new(UnchangedGraph,
            [.. Units.Select(static unit => new CollectionUnitProof(unit.Descriptors ?? Empty, unit.Blob ?? Empty))]);

    private const string Empty = "0000000000000000000000000000000000000000000000000000000000000000";

    internal bool IsExpected(CollectionExecutionRecord execution, bool fenced)
    {
        CollectionExecutionProof proof = execution.Intent.Proof;
        CollectionExecutionProgress progress = execution.Progress;
        if (UnchangedGraph != proof.UnchangedGraph || Units.Length != proof.Units.Length)
        {
            return false;
        }

        for (int i = 0; i < Units.Length; i++)
        {
            CollectionMemberProof actual = Units[i];
            CollectionUnitProof original = proof.Units[i];
            bool full = (actual.Descriptors ?? Empty) == original.Descriptors && actual.Blob == original.Blob;
            bool absent = actual.Descriptors is null && actual.Blob is null;
            bool descriptorOnlyProgress = actual.Descriptors is null && actual.Blob == original.Blob;
            bool valid = i < progress.Position ? absent :
                !fenced || i > progress.Position ? full :
                progress.Phase switch
                {
                    CollectionUnitProgress.Pending => full,
                    CollectionUnitProgress.IntentCommitted => full || descriptorOnlyProgress,
                    CollectionUnitProgress.DescriptorsPruned => descriptorOnlyProgress || absent,
                    _ => false
                };
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    internal static CollectionGraphProgress Observe(ResourceGraphResult graph, CollectionPlan plan,
        CancellationToken ct)
    {
        GraphInspectionScope scope =
            graph.Scope ?? throw new InvalidDataException("A coordinated graph scope is required.");
        GraphInspectionScope groupScope = new(scope.Catalog, [], [], [], []);
        Dictionary<ResourceIdentity, int> groups = [];
        for (int i = 0; i < plan.Effects.Length; i++)
        {
            CollectionUnit unit = plan.Effects[i].Unit;
            groups.Add(unit.Blob, (i * 2) + 2);
            foreach (ResourceIdentity member in unit.Descriptors)
            {
                groups.Add(member, (i * 2) + 1);
            }
        }

        // Source ownership preserves every surviving incoming edge. Its resolution may change from
        // resolved to missing-optional as an approved target disappears. Live graph completeness
        // still checks every required edge and the digest binds target identity and edge semantics.
        ILookup<int, ResourceIdentity> nodes = graph.Resources.ToLookup(Group);
        ILookup<int, InspectedReference> edges = graph.References
            .Select(static edge => edge with { Resolution = TargetResolution.None })
            .ToLookup(edge => Group(edge.Reference.Source));
        ILookup<int, ResourceOwnership> owners = graph.Ownership.ToLookup(owner => Group(owner.Resource));
        ILookup<int, ObservedRetentionRoot> roots = graph.Roots.ToLookup(root => Group(root.Root.Evidence));
        ILookup<int, ResourceRetentionFact> facts = graph.RetentionFacts.ToLookup(fact => Group(fact.Resource));

        ImmutableArray<CollectionMemberProof>.Builder proof =
            ImmutableArray.CreateBuilder<CollectionMemberProof>(plan.Effects.Length);
        for (int i = 0; i < plan.Effects.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            proof.Add(new(Digest((i * 2) + 1), Digest((i * 2) + 2)));
        }

        return new(Digest(0)!, proof.MoveToImmutable());

        int Group(ResourceIdentity resource) => groups.GetValueOrDefault(resource);

        string? Digest(int index)
        {
            if (index != 0 && !nodes.Contains(index) && !edges.Contains(index) && !roots.Contains(index) &&
                !owners.Contains(index) && !facts.Contains(index))
            {
                return null;
            }

            ResourceGraphResult part = new(GraphConsistency.Offline, graph.Complete, [.. nodes[index]],
                [.. edges[index]],
                [.. owners[index]], index == 0 ? graph.Providers : [], index == 0 ? graph.Diagnostics : [])
            {
                Scope = index == 0 ? scope : groupScope,
                Roots = [.. roots[index]],
                RetentionFacts = [.. facts[index]]
            };
            return ReferenceObservationIdentity.Seal(part, ct).Generation!.Sha256;
        }
    }
}

internal sealed record CollectionMemberProof(string? Descriptors, string? Blob);