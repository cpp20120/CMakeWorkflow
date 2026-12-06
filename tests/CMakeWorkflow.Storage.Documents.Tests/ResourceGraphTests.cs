using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents.Tests;

internal static class ResourceGraphTests
{
    internal static async Task RunAsync(bool measure, CancellationToken ct)
    {
        if (measure)
        {
            await MeasureAsync(ct);
            return;
        }

        for (int seed = 0; seed < 24; seed++)
        {
            await CompareWithModelAsync(seed, ct);
        }
        await VerifyDiagnosticsAsync(ct);
        await VerifyOwnershipAsync(ct);
        Console.WriteLine("Workspace graph model, deterministic traversal, diagnostics, ownership and budgets passed.");
    }

    private static async Task CompareWithModelAsync(int seed, CancellationToken ct)
    {
        StorageDomainId left = new(new Guid("3dc153a2-7285-4bab-954a-3242e7d846c9"));
        StorageDomainId right = new(new Guid("22e2414c-e802-484a-9bfe-398fca07ca6b"));
        ResourceIdentity[] nodes = [.. Enumerable.Range(0, 48).Select(index => new ResourceIdentity(index % 2 == 0 ? left : right,
            index % 4 < 2 ? ResourceKind.Document : ResourceKind.Blob, (index / 4).ToString(CultureInfo.InvariantCulture)))];
        List<ResourceReference> edges = [];
        for (int mutation = 0; mutation < 96; mutation++)
        {
            byte[] choice = SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(FormattableString.Invariant($"{seed}/{mutation}")));
            int source = choice[0] % nodes.Length;
            int destination = choice[1] % nodes.Length;
            if (seed % 2 == 0)
            {
                (source, destination) = (Math.Min(source, destination), Math.Max(source, destination));
            }
            if (source != destination)
            {
                edges.Add(Edge(nodes[source], nodes[destination], mutation % 3 == 0));
            }
            if (mutation % 12 == 0)
            {
                await CompareAsync(nodes, edges, left, right, ct);
            }
            if (mutation % 7 == 0 && edges.Count > 0)
            {
                edges.RemoveAt(choice[2] % edges.Count);
            }
        }
        await CompareAsync(nodes, edges, left, right, ct);
    }

    private static async Task CompareAsync(ResourceIdentity[] nodes, List<ResourceReference> edges, StorageDomainId left, StorageDomainId right,
        CancellationToken ct)
    {
        Fixture[] providers = [Make(left, nodes, edges), Make(right, nodes, edges)];
        ResourceIdentity root = nodes[0];
        ResourceGraphResult actual = await ResourceGraphResolver.InspectAsync(root, providers, GraphConsistency.Offline, ct: ct);
        ResourceGraphResult reordered = await ResourceGraphResolver.InspectAsync(root,
            [Make(right, nodes.Reverse(), edges.AsEnumerable().Reverse()), Make(left, nodes.Reverse(), edges.AsEnumerable().Reverse())],
            GraphConsistency.Offline, ct: ct);
        HashSet<ResourceIdentity> expected = [root];
        int previous;
        do
        {
            previous = expected.Count;
            foreach (ResourceReference edge in edges)
            {
                if (expected.Contains(edge.Source))
                {
                    _ = expected.Add(new(edge.Target.Domain!.Value, edge.Target.Kind, edge.Target.NativeId));
                }
            }
        } while (previous != expected.Count);

        Check(actual.Complete && expected.SetEquals(actual.Resources) &&
            edges.Where(edge => expected.Contains(edge.Source)).ToHashSet().SetEquals(actual.References.Select(static item => item.Reference)),
            "Graph resolver diverged from the fixed-point reference model.");
        Check(actual.Resources.SequenceEqual(reordered.Resources) && actual.References.SequenceEqual(reordered.References),
            "Projection depends on input order.");
    }

    private static async Task VerifyDiagnosticsAsync(CancellationToken ct)
    {
        StorageDomainId local = new(Guid.NewGuid());
        StorageDomainId remote = new(Guid.NewGuid());
        ResourceIdentity source = new(local, ResourceKind.Document, "equal-digest");
        ResourceIdentity target = new(remote, ResourceKind.Blob, "equal-digest");
        ResourceIdentity unavailable = target with { NativeId = "provider-gap" };
        Fixture provider = new(local, writer =>
        {
            writer.AddResource(source);
            writer.AddReference(Edge(source, target, retain: true));
            writer.AddReference(Edge(source, unavailable, retain: false) with { Semantics = (ReferenceSemantics)91 });
            writer.AddReference(new(source, new(null, ResourceKind.Operation, "opaque-native-id", "external ledger"), "external",
                ReferenceSemantics.ExternalUnresolved, TargetExistence.Required, TargetRetention.Unknown));
        });
        Fixture inspected = new(remote, writer => writer.CompleteKind(ResourceKind.Blob));
        ResourceGraphResult missing = await ResourceGraphResolver.InspectAsync(source, [provider, inspected], GraphConsistency.Offline, ct: ct);
        Check(!missing.Complete && missing.Diagnostics.Any(static issue => issue.Problem == GraphProblem.MissingRequired) &&
            missing.Diagnostics.Any(static issue => issue.Problem == GraphProblem.UnresolvedExternal) &&
            missing.Diagnostics.Any(static issue => issue.Problem == GraphProblem.UnknownSemantics) &&
            missing.References.Any(static item => item.Resolution == TargetResolution.MissingOptional),
            "Missing targets or unknown semantics lost their diagnostic distinction.");

        ResourceGraphResult partial = await ResourceGraphResolver.InspectAsync(source, [provider, new Fixture(remote, _ =>
            throw new NotSupportedException("historical fixture"))], GraphConsistency.Offline, ct: ct);
        Check(!partial.Complete && partial.Providers.Any(static item => item.Coverage == ReferenceCoverage.Unsupported) &&
            !partial.Diagnostics.Any(static issue => issue.Problem == GraphProblem.MissingRequired) &&
            partial.References.Any(static item => item.Resolution == TargetResolution.Unverified),
            "Unsupported provider was interpreted as proof of absence.");

        ResourceGraphResult absent = await ResourceGraphResolver.InspectAsync(source, [provider], GraphConsistency.Offline, ct: ct);
        Check(!absent.Complete && absent.References.Count(static item => item.Resolution == TargetResolution.Unverified) == 2,
            "An absent provider certified completeness.");
        ResourceGraphResult online = await ResourceGraphResolver.InspectAsync(source, [provider, inspected], GraphConsistency.BestEffort,
            new(MaxReferences: 1), ct);
        Check(!online.Complete && online.Diagnostics.Any(static issue => issue.Problem == GraphProblem.Limit), "Graph limits were ignored.");
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        try
        {
            _ = await ResourceGraphResolver.InspectAsync(source, [provider], GraphConsistency.Offline, ct: canceled.Token);
            throw new InvalidOperationException("Canceled inspection succeeded.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
        }
    }

    private static async Task VerifyOwnershipAsync(CancellationToken ct)
    {
        StorageDomainId first = new(Guid.NewGuid());
        StorageDomainId second = new(Guid.NewGuid());
        WorkspaceId left = new(Guid.NewGuid());
        WorkspaceId right = new(Guid.NewGuid());
        ResourceIdentity root = new(first, ResourceKind.Workspace, left.Value.ToString("D"));
        ResourceIdentity shared = new(second, ResourceKind.Document, "shared");
        Fixture owners = new(first, writer =>
        {
            writer.AddResource(root);
            writer.AddReference(Edge(root, shared, retain: false));
        });

        foreach (bool exclusive in new[] { false, true })
        {
            Fixture target = new(second, writer =>
            {
                writer.AddResource(shared);
                writer.AddOwnership(new(shared, left, exclusive ? ResourceOwnershipMode.Exclusive : ResourceOwnershipMode.Shared, Fixture.Authority));
                writer.AddOwnership(new(shared, right, ResourceOwnershipMode.Shared, Fixture.Authority));
            });
            ResourceGraphResult graph = await ResourceGraphResolver.InspectAsync(root, [owners, target], GraphConsistency.Offline, ct: ct);
            Check(graph.Complete != exclusive && graph.Ownership.Length == 2 &&
                graph.References.Single().Reference.Retention == TargetRetention.Unretained, "Shared use or ownership was reinterpreted.");
        }
    }

    private static async Task MeasureAsync(CancellationToken ct)
    {
        StorageDomainId domain = new(Guid.NewGuid());
        foreach ((int size, int degree) in new[] { (1_000, 2), (10_000, 2), (10_000, 8), (40_000, 4) })
        {
            ResourceIdentity[] nodes = [.. Enumerable.Range(0, size).Select(index => new ResourceIdentity(domain, ResourceKind.Document,
                index.ToString(CultureInfo.InvariantCulture)))];
            ResourceGraphOptions options = new(MaxResources: size, MaxReferences: size * degree);
            Fixture provider = new(domain, writer =>
            {
                foreach (ResourceIdentity node in nodes)
                {
                    writer.AddResource(node);
                }
                for (int index = 0; index < nodes.Length; index++)
                {
                    for (int offset = 1; offset <= degree; offset++)
                    {
                        writer.AddReference(Edge(nodes[index], nodes[(index + offset) % nodes.Length], retain: false));
                    }
                }
            });
            _ = await ResourceGraphResolver.InspectAsync(nodes[0], [provider], GraphConsistency.Offline, options, ct);
            for (int pass = 0; pass < 3; pass++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                long started = Stopwatch.GetTimestamp();
                ResourceGraphResult result = await ResourceGraphResolver.InspectAsync(nodes[0], [provider], GraphConsistency.Offline, options, ct);
                TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                Check(result.Complete && result.Resources.Length == size && result.References.Length == size * degree,
                    "Large graph traversal was incomplete.");
                Console.WriteLine(FormattableString.Invariant($"{size},{size * degree},{elapsed.TotalMilliseconds:F3},{allocated}"));
            }
        }
    }

    private static Fixture Make(StorageDomainId domain, IEnumerable<ResourceIdentity> nodes, IEnumerable<ResourceReference> edges) =>
        new(domain, writer =>
        {
            foreach (ResourceIdentity node in nodes.Where(node => node.Domain == domain))
            {
                writer.AddResource(node);
            }
            foreach (ResourceReference edge in edges.Where(edge => edge.Source.Domain == domain))
            {
                writer.AddReference(edge);
            }
        });

    private static ResourceReference Edge(ResourceIdentity from, ResourceIdentity to, bool retain) =>
        new(from, ResourceTarget.From(to), "fixture", retain ? ReferenceSemantics.StrongRetaining : ReferenceSemantics.NonRetaining,
            retain ? TargetExistence.Required : TargetExistence.Optional, retain ? TargetRetention.Retained : TargetRetention.Unretained);

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class Fixture(StorageDomainId domain, Action<ResourceGraphWriter> read) : IResourceReferenceProvider
    {
        internal static ReferenceProviderId Authority { get; } = new("fixture");
        public ReferenceProviderId Id => Authority;
        public StorageDomainId Domain => domain;
        public string Schema => "fixture-1";
        public string ConsistencyBoundary => "immutable fixture";
        public ValueTask EnumerateAsync(ResourceGraphWriter writer, CancellationToken cancellationToken)
        {
            read(writer);
            writer.CompleteReferences();
            return ValueTask.CompletedTask;
        }
    }
}
