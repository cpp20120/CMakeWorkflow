using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents.Tests;

internal static class WorkspaceCollectionTests
{
    private static readonly StorageDomainId Domain = new(new Guid("829db36c-8a46-43eb-add3-d8dcd351f853"));
    private static readonly WorkspaceId Workspace = new(new Guid("229db36c-8a46-43eb-add3-d8dcd351f853"));
    private static readonly Guid Catalog = new("429db36c-8a46-43eb-add3-d8dcd351f853");
    private static readonly Guid Owner = new("529db36c-8a46-43eb-add3-d8dcd351f853");
    private static readonly DateTimeOffset Now = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static async Task RunAsync(bool measure, CancellationToken ct)
    {
        if (measure)
        {
            await MeasureAsync(ct);
            return;
        }
        for (int seed = 0; seed < 32; seed++)
        {
            await CompareAsync(seed, ct);
        }
        Console.WriteLine("Workspace collection state model, closure, retention monotonicity, gaps and budgets passed.");
    }

    private static async Task CompareAsync(int seed, CancellationToken ct)
    {
        CollectionUnit[] units = Units(5 + (Choice(seed, -1)[0] % 23));
        ResourceIdentity[] resources = [.. units.SelectMany(static item => item.Descriptors.Prepend(item.Blob)),
            Id(ResourceKind.Operation, units.Length * 4)];
        List<ResourceReference> edges = NativeEdges(units);
        List<RetentionRoot> roots = [];
        for (int state = 0; state < 24; state++)
        {
            byte[] choice = Choice(seed, state);
            ResourceIdentity source = resources[choice[0] % resources.Length];
            ResourceIdentity target = resources[choice[1] % (resources.Length - 1)];
            if (source != target)
            {
                edges.Add(new(source, ResourceTarget.From(target), "required-or-optional", ReferenceSemantics.NonRetaining,
                    choice[2] % 3 == 0 ? TargetExistence.Optional : TargetExistence.Required, TargetRetention.Unretained));
            }
            if (state % 4 == 0)
            {
                roots.Add(Root(target, state % 8 == 0 ? RetentionProtection.Authoritative : RetentionProtection.Recovery));
            }
            if (state % 7 == 0 && roots.Count > 1)
            {
                roots.RemoveAt(0);
            }
            if (state % 5 == 0 && edges.Count > units.Sum(static unit => unit.Descriptors.Length) + 1)
            {
                edges.RemoveAt(edges.Count - 2);
            }
            if (state % 3 != 0 && state != 23)
            {
                continue;
            }

            ResourceGraphResult graph = await ObserveAsync(resources, edges, roots, Scope(), false, ct);
            CollectionPlanningResult actual = Analyze(graph, units, 100, ct);
            HashSet<ResourceIdentity> expected = Independent(units, edges, roots);
            Check(graph.Complete && actual.Blockers.IsEmpty, "Closed model input was refused.");
            Check(expected.SetEquals(actual.Effects.Select(static effect => effect.Unit.Blob)), "Collection effects differ from the independent model.");
            Check(actual.EstimatedBytes == units.Where(unit => expected.Contains(unit.Blob)).Sum(static unit => unit.ByteLength),
                "Physical bytes were counted more than once.");
            CheckOrder(actual, edges);
            ResourceGraphResult reordered = await ObserveAsync(resources.Reverse(), edges.AsEnumerable().Reverse(), roots.AsEnumerable().Reverse(), Scope(), false, ct);
            Check(CollectionPlan.CandidateDigest(actual, ct) == CollectionPlan.CandidateDigest(Analyze(reordered, units.Reverse(), 100, ct), ct),
                "Candidate proof digest depends on provider or adapter enumeration order.");
            if (state != 23)
            {
                continue;
            }
            ResourceGraphResult protectedGraph = await ObserveAsync(resources, edges, roots.Append(Root(target, RetentionProtection.Authoritative)),
                Scope(), false, ct);
            Check(Analyze(protectedGraph, units, 100, ct).Effects.All(effect => expected.Contains(effect.Unit.Blob)),
                "Adding an independent retention root expanded eligibility.");
            ResourceGraphResult incomplete = await ObserveAsync(resources, edges, roots, Scope(), true, ct);
            ResourceGraphResult open = await ObserveAsync(resources, edges, roots, Scope() with { HasOpenSharedAuthority = true }, false, ct);
            ResourceGraphResult unknown = await ObserveAsync(resources, edges.Append(new(resources[^1], new(null, ResourceKind.Document, "foreign"),
                "external", ReferenceSemantics.ExternalUnresolved, TargetExistence.Required, TargetRetention.Unknown)), roots, Scope(), false, ct);
            Check(Analyze(incomplete, units, 100, ct).Effects.IsEmpty && Analyze(open, units, 100, ct).Effects.IsEmpty &&
                Analyze(unknown, units, 100, ct).Effects.IsEmpty && Analyze(graph, units, 1, ct).Effects.IsEmpty,
                "Incomplete inventory, external authority or budget overflow admitted effects.");
        }
    }

    private static HashSet<ResourceIdentity> Independent(CollectionUnit[] units, List<ResourceReference> edges, List<RetentionRoot> roots)
    {
        HashSet<ResourceIdentity> retained = [.. roots.Select(static root => Identity(root.Target))];
        int previous;
        do
        {
            previous = retained.Count;
            retained.UnionWith(edges.Where(edge => edge.Retention == TargetRetention.Retained && retained.Contains(edge.Source))
                .Select(static edge => Identity(edge.Target)).ToArray());
        } while (previous != retained.Count);

        HashSet<ResourceIdentity> removed = [];
        HashSet<ResourceIdentity> eligible = [];
        bool changed;
        do
        {
            changed = false;
            foreach (CollectionUnit unit in units)
            {
                ResourceIdentity[] group = [.. unit.Descriptors.Prepend(unit.Blob)];
                if (unit.NativeReader || removed.Contains(unit.Blob) || group.Any(retained.Contains) ||
                    edges.Any(edge => edge.Existence == TargetExistence.Required && group.Contains(Identity(edge.Target)) &&
                        !group.Contains(edge.Source) && !removed.Contains(edge.Source)))
                {
                    continue;
                }
                removed.UnionWith(group);
                _ = eligible.Add(unit.Blob);
                changed = true;
            }
        } while (changed);
        return eligible;
    }

    private static void CheckOrder(CollectionPlanningResult result, List<ResourceReference> edges)
    {
        HashSet<ResourceIdentity> removed = [];
        foreach (CollectionEffect effect in result.Effects)
        {
            ResourceIdentity[] group = [.. effect.Unit.Descriptors.Prepend(effect.Unit.Blob)];
            Check(effect.After.All(removed.Contains) && edges.All(edge => edge.Existence != TargetExistence.Required ||
                !group.Contains(Identity(edge.Target)) || removed.Contains(edge.Source) || group.Contains(edge.Source)),
                "Scheduled effect would leave a mandatory reference from a surviving source.");
            removed.UnionWith(group);
        }
    }

    private static async Task MeasureAsync(CancellationToken ct)
    {
        foreach ((int resourceCount, int referenceCount) in new (int, int)[] { (1_000, 2_000), (10_000, 20_000), (40_000, 160_000), (100_000, 400_000) })
        {
            int unitCount = Math.Min(resourceCount / 3, CollectionPlan.MaximumCandidates);
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            CollectionUnit[] units = Units(unitCount);
            ResourceIdentity[] native = [.. units.SelectMany(static item => item.Descriptors.Prepend(item.Blob))];
            ResourceIdentity[] resources = [.. native, .. Enumerable.Range(0, resourceCount - native.Length).Select(i => Id(ResourceKind.Operation, i))];
            TimeSpan enumeration = Stopwatch.GetElapsedTime(start);
            List<ResourceReference> edges = NativeEdges(units);
            for (int i = 1; i < units.Length; i++)
            {
                edges.Add(new(units[i - 1].Blob, ResourceTarget.From(units[i].Blob), "before", ReferenceSemantics.NonRetaining,
                    TargetExistence.Required, TargetRetention.Unretained));
            }
            int padding = referenceCount - edges.Count;
            for (int i = 0; i < padding; i++)
            {
                edges.Add(new(resources[i % resources.Length], ResourceTarget.From(resources[((i / resources.Length) + i + 1) % resources.Length]),
                    "optional", ReferenceSemantics.NonRetaining, TargetExistence.Optional, TargetRetention.Unretained));
            }
            ResourceGraphOptions budget = new(resourceCount, referenceCount);
            using Process process = Process.GetCurrentProcess();
            start = Stopwatch.GetTimestamp();
            ResourceGraphResult graph = await ResourceGraphResolver.ObserveAsync(Scope(), [new Provider(resources, edges, [], false)],
                GraphConsistency.Offline, budget, ct);
            TimeSpan observation = Stopwatch.GetElapsedTime(start);
            start = Stopwatch.GetTimestamp();
            RetentionEvaluation assessment = RetentionPolicyEvaluator.Evaluate(graph, null, Now, ct: ct);
            TimeSpan retention = Stopwatch.GetElapsedTime(start);
            start = Stopwatch.GetTimestamp();
            CollectionPlanningResult result = CollectionPlanner.Analyze(graph, assessment, new([Workspace], Domain), units, ct: ct);
            TimeSpan closure = Stopwatch.GetElapsedTime(start);
            start = Stopwatch.GetTimestamp();
            string sha = CollectionPlan.CandidateDigest(result, ct);
            TimeSpan digest = Stopwatch.GetElapsedTime(start);
            start = Stopwatch.GetTimestamp();
            CollectionPlan plan = new(Catalog, new([Workspace], Domain), [new(Workspace, new(1))], graph.Generation!.Sha256,
                new string('0', 64), assessment.Generation!, Now, sha, budget, CollectionPlan.MaximumCandidates, result.Effects,
                CollectionPlan.ObserveBindings(graph.Scope!, new([Workspace], Domain)));
            byte[] frame = plan.Encode();
            _ = CollectionPlan.Decode(frame);
            TimeSpan wire = Stopwatch.GetElapsedTime(start);
            Check(result.Effects.Length == unitCount, "Measurement lost eligible units.");
            process.Refresh();
            Console.WriteLine(FormattableString.Invariant(
                $"units={unitCount} resources={resources.Length} references={edges.Count} unit_ms={enumeration.TotalMilliseconds:F2} observation_ms={observation.TotalMilliseconds:F2} retention_ms={retention.TotalMilliseconds:F2} closure_ms={closure.TotalMilliseconds:F2} digest_ms={digest.TotalMilliseconds:F2} wire_ms={wire.TotalMilliseconds:F2} plan_bytes={frame.Length} allocated_bytes={GC.GetTotalAllocatedBytes(precise: true) - allocated} peak_rss_bytes={process.PeakWorkingSet64}"));
        }
    }

    private static CollectionPlanningResult Analyze(ResourceGraphResult graph, IEnumerable<CollectionUnit> units, int limit, CancellationToken ct) =>
        CollectionPlanner.Analyze(graph, RetentionPolicyEvaluator.Evaluate(graph, null, Now, ct: ct), new([Workspace], Domain), units, limit, ct);

    private static byte[] Choice(int seed, int command) =>
        SHA256.HashData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{seed}/{command}")));

    private static CollectionUnit[] Units(int count) => [.. Enumerable.Range(0, count).Select(i =>
    {
        int firstIndex = i * 2;
        ResourceIdentity first = Id(ResourceKind.Document, firstIndex);
        bool hasReader = count < 100 && i % 19 == 17;
        return new CollectionUnit(Id(ResourceKind.Blob, i), i % 4 == 0 ? [first, Id(ResourceKind.Document, firstIndex + 1)] : [first], i + 1, hasReader);
    })];

    private static List<ResourceReference> NativeEdges(CollectionUnit[] units) => [.. units.SelectMany(unit => unit.Descriptors.Select(document =>
        new ResourceReference(document, ResourceTarget.From(unit.Blob), "physical", ReferenceSemantics.StrongRetaining,
            TargetExistence.Required, TargetRetention.Retained)))];

    private static RetentionRoot Root(ResourceIdentity target, RetentionProtection protection) =>
        new(ResourceTarget.From(target), target, new("fixture.collection"),
            protection == RetentionProtection.Recovery ? RetentionRootKind.RecoveryEvidence : RetentionRootKind.DocumentPin,
            protection, "fixture protection", "fixture", Workspace);

    private static ResourceIdentity Identity(ResourceTarget identity) => new(identity.Domain!.Value, identity.Kind, identity.NativeId);

    private static ResourceIdentity Id(ResourceKind kind, int value) => new(Domain, kind, value.ToString("x64", System.Globalization.CultureInfo.InvariantCulture));

    private static GraphInspectionScope Scope() => new(Catalog, [new(Workspace, new(Owner), new(Owner), "test", new(1))],
        [new(new(Owner), Workspace, new(Domain, WorkspaceStorageKind.DocumentStore, Path.GetFullPath("fixture"), "document-catalog-2",
            WorkspaceStorageCapabilities.Documents, new(Owner), new(Owner), WorkspaceStorageMode.Dedicated, null))], [Domain], []);

    private static Task<ResourceGraphResult> ObserveAsync(IEnumerable<ResourceIdentity> resources, IEnumerable<ResourceReference> edges,
        IEnumerable<RetentionRoot> roots, GraphInspectionScope scope, bool incomplete, CancellationToken ct) =>
        ResourceGraphResolver.ObserveAsync(scope, [new Provider(resources, edges, roots, incomplete)], GraphConsistency.Offline,
            new(40_000, 60_000), ct);

    private sealed class Provider(IEnumerable<ResourceIdentity> resources, IEnumerable<ResourceReference> edges, IEnumerable<RetentionRoot> roots,
        bool incomplete) : IResourceReferenceProvider
    {
        public ReferenceProviderId Id => new("fixture.collection");
        public StorageDomainId Domain => WorkspaceCollectionTests.Domain;
        public string Schema => "document-catalog-2";
        public string ConsistencyBoundary => "immutable fixture";

        public ValueTask EnumerateAsync(ResourceGraphWriter writer, CancellationToken cancellationToken)
        {
            foreach (ResourceIdentity node in resources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.AddResource(node);
            }
            foreach (ResourceReference edge in edges)
            {
                writer.AddReference(edge);
            }
            foreach (RetentionRoot root in roots.Distinct())
            {
                writer.DeclareRoot(root);
            }
            writer.CompleteKind(ResourceKind.Document);
            writer.CompleteKind(ResourceKind.Blob);
            writer.CompleteKind(ResourceKind.Operation);
            writer.CompleteRoots();
            writer.CompleteReferences();
            if (incomplete)
            {
                writer.ReportGap("fixture-gap", ReferenceCoverage.Partial, "Unenumerated consumer");
            }
            return ValueTask.CompletedTask;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
