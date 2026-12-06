using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents.Tests;

internal static class WorkspaceCollectionExecutionTests
{
    internal static void Run(CancellationToken ct)
    {
        for (int seed = 0; seed < 80; seed++)
        {
            Compare(seed, ct);
        }
        Console.WriteLine("Workspace collection execution model, ordered effects, interruptions, fences and unexpected-state refusal passed.");
    }

    private static void Compare(int seed, CancellationToken ct)
    {
        Guid catalog = new("ddc7bc20-1b08-49ed-a2af-5c0e8db7f26e");
        StorageDomainId domain = new(catalog);
        ResourceIdentity keeper = new(domain, ResourceKind.Document, "independent");
        GraphInspectionScope scope = new(catalog, [], [], [domain], []);
        byte[] choice = SHA256.HashData(Encoding.ASCII.GetBytes(seed.ToString(CultureInfo.InvariantCulture)));
        int count = 2 + (choice[0] % 8);
        CollectionEffect[] effects = new CollectionEffect[count];
        for (int i = 0; i < count; i++)
        {
            CollectionUnit unit = new(Blob(i), i % 3 == 0 ? [Document(i), ExtraDocument(i)] : [Document(i)], i + 1, false);
            effects[i] = new(unit, i == 0 ? [] : [Blob(i - 1)]);
        }

        string digest = new('0', 64);
        CollectionPlan plan = new(catalog, new([], domain), [], digest, digest, digest, DateTimeOffset.UnixEpoch, digest,
            new(), count, [.. effects], []);
        CollectionGraphProgress baseline = CollectionGraphProgress.Observe(Snapshot(0, true, true), plan, ct);
        CollectionExecutionRequest request = new(new(catalog), digest, new(catalog, digest, catalog, new(catalog), digest));
        CollectionExecutionRecord execution = new(new(request, baseline.ToIntent()), digest,
            new(0, CollectionUnitProgress.Pending, CollectionExecutionState.Admitted), digest, plan);

        for (int position = 0; position < count; position++)
        {
            ct.ThrowIfCancellationRequested();
            for (int step = 0; step < 3; step++)
            {
                bool fenced = position != 0 || step != 0 || choice[position + 1] % 2 == 0;
                foreach ((bool descriptors, bool blob) in new[] { (true, true), (true, false), (false, true), (false, false) })
                {
                    bool expected = (descriptors, blob) switch
                    {
                        (true, true) => step < 2,
                        (false, true) => fenced && step is 1 or 2,
                        (false, false) => fenced && step == 2,
                        _ => false
                    };
                    CollectionExecutionProgress progress = new(position, (CollectionUnitProgress)step,
                        step % 2 == 0 ? CollectionExecutionState.Executing : CollectionExecutionState.Cancelled);
                    execution = execution with { Progress = progress };
                    CollectionGraphProgress actual = CollectionGraphProgress.Observe(Snapshot(position, descriptors, blob), plan, ct);
                    Check(actual.IsExpected(execution, fenced) == expected, "Expected-progress matcher disagrees with the independent crash-state matrix.");
                    if (expected)
                    {
                        CollectionGraphProgress drift = CollectionGraphProgress.Observe(Snapshot(position, descriptors, blob, newConsumer: true), plan, ct);
                        Check(!drift.IsExpected(execution, fenced), "An unapproved consumer was hidden by expected progress.");
                        if (descriptors && position % 3 == 0)
                        {
                            CollectionGraphProgress incompleteUnit = CollectionGraphProgress.Observe(Snapshot(position, true, true, skipOneDescriptor: true),
                                plan, ct);
                            Check(!incompleteUnit.IsExpected(execution, fenced), "A partial descriptor group was accepted as an atomic prune.");
                        }
                        if (position > 0)
                        {
                            CollectionGraphProgress republished = CollectionGraphProgress.Observe(Snapshot(position, descriptors, blob, republish: true),
                                plan, ct);
                            Check(!republished.IsExpected(execution, fenced), "A completed blob reappeared inside the approved projection.");
                        }
                    }
                }
            }
        }

        ResourceGraphResult Snapshot(int position, bool descriptors, bool blob, bool newConsumer = false, bool republish = false,
            bool skipOneDescriptor = false)
        {
            List<ResourceIdentity> nodes = [keeper];
            List<InspectedReference> edges = [];
            for (int i = 0; i < count; i++)
            {
                if (i > position || (i == position && blob) || (i == 0 && republish))
                {
                    nodes.Add(Blob(i));
                }
                if (i > position || (i == position && descriptors))
                {
                    nodes.Add(Document(i));
                    edges.Add(Edge(Document(i), Blob(i), true));
                    if (i % 3 == 0 && !(skipOneDescriptor && i == position))
                    {
                        nodes.Add(ExtraDocument(i));
                        edges.Add(Edge(ExtraDocument(i), Blob(i), true));
                    }
                    if (i + 1 < count)
                    {
                        edges.Add(Edge(Document(i), Blob(i + 1), true));
                    }
                }
            }
            edges.Add(Edge(keeper, Blob(0), false) with { Resolution = nodes.Contains(Blob(0)) ? TargetResolution.Resolved : TargetResolution.MissingOptional });
            if (newConsumer)
            {
                edges.Add(Edge(keeper, Blob(count - 1), true));
            }
            return new(GraphConsistency.Offline, true, [.. nodes], [.. edges], [], [], []) { Scope = scope };
        }

        ResourceIdentity Document(int i) => new(domain, ResourceKind.Document, i.ToString(CultureInfo.InvariantCulture));
        ResourceIdentity ExtraDocument(int i) => new(domain, ResourceKind.Document, FormattableString.Invariant($"extra-{i}"));
        ResourceIdentity Blob(int i) => new(domain, ResourceKind.Blob, i.ToString(CultureInfo.InvariantCulture));

        static InspectedReference Edge(ResourceIdentity source, ResourceIdentity target, bool required) =>
            new(new("fixture.execution"), new(source, ResourceTarget.From(target), "fixture-ref", ReferenceSemantics.NonRetaining,
                required ? TargetExistence.Required : TargetExistence.Optional, TargetRetention.Unretained), TargetResolution.Resolved);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
