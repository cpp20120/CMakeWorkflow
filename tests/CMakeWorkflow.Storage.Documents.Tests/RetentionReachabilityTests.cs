using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents.Tests;

internal static class RetentionReachabilityTests
{
    private static readonly StorageDomainId Left = new(new Guid("508e317a-b5eb-46b1-b039-bb0ace444385"));
    private static readonly StorageDomainId Right = new(new Guid("95b2a5fa-49b2-4c48-bdbd-01b433fe9113"));
    private static readonly ReferenceProviderId Provider = new("test.retention");
    private static readonly WorkspaceId First = new(new Guid("04e00fdc-8686-4a90-a5d1-80ce613a2a27"));
    private static readonly WorkspaceId Second = new(new Guid("03d2ba77-feb9-4ad0-a51f-e43dd65dc8a5"));

    internal static async Task RunAsync(bool measure, CancellationToken ct)
    {
        if (measure)
        {
            await MeasureAsync(ct);
            return;
        }

        for (int seed = 0; seed < 24; seed++)
        {
            await CompareAsync(seed, ct);
        }
        await VerifyBoundariesAsync(ct);
        Console.WriteLine("Retention stateful model, independent reachability, generations, gaps and explanations passed.");
    }

    private static async Task CompareAsync(int seed, CancellationToken ct)
    {
        ResourceIdentity[] nodes = [.. Enumerable.Range(0, 40).Select(Node)];
        List<ResourceReference> edges = [];
        List<RetentionRoot> roots = [];
        for (int command = 0; command < 72; command++)
        {
            byte[] choice = SHA256.HashData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{seed}/{command}")));
            int from = choice[0] % nodes.Length;
            int to = choice[1] % nodes.Length;
            if (seed % 2 == 0 && from > to)
            {
                (from, to) = (to, from);
            }
            if (from != to)
            {
                edges.Add(Edge(nodes[from], nodes[to], choice[2] % 3 != 0));
            }
            if (command % 4 == 0)
            {
                roots.Add(Root(nodes[from], command % 8 == 0 ? RetentionProtection.Authoritative : RetentionProtection.Recovery,
                    from % 2 == 0 ? First : Second));
            }
            if (command % 6 == 0 && roots.Count > 1)
            {
                roots.RemoveAt(choice[3] % roots.Count);
            }
            if (command % 7 == 0 && edges.Count > 1)
            {
                edges.RemoveAt(choice[4] % edges.Count);
            }
            if (command % 12 == 0 || command == 71)
            {
                ResourceIdentity target = nodes[to];
                ResourceGraphResult graph = await ObserveAsync(nodes, [.. edges], [.. roots], Scope(), ct);
                RetentionAnalysisResult actual = RetentionReachability.Analyze(graph, target, maxExplanations: 64, ct);
                HashSet<ResourceIdentity> retained = FixedPoint(roots.Where(static root => root.Protection == RetentionProtection.Authoritative));
                HashSet<ResourceIdentity> protectedNodes = FixedPoint(roots.Where(static root => root.Protection == RetentionProtection.Recovery));
                Check(actual.Complete && ReferenceObservationIdentity.Verify(graph, ct), "Complete test authorities lack a verified generation.");
                Check(actual.Resources.Where(static value => value.Classification == RetentionClassification.Retained)
                    .Select(static value => value.Resource).ToHashSet().SetEquals(retained), "Retaining closure differs from the independent model.");
                protectedNodes.ExceptWith(retained);
                Check(actual.Resources.Where(static value => value.Classification == RetentionClassification.Protected)
                    .Select(static value => value.Resource).ToHashSet().SetEquals(protectedNodes), "Protected closure differs from the independent model.");

                int expectedRoots = roots.Distinct().Count(root => FixedPoint([root]).Contains(target));
                RetentionExplanationResult explanation = actual.Explanation ?? throw new InvalidOperationException("Missing explanation.");
                Check(explanation.Explanations.Length == expectedRoots && !explanation.Truncated, "Independent roots were lost in the target explanation.");
                foreach (RetentionExplanation path in explanation.Explanations)
                {
                    ResourceIdentity previous = Identity(graph.Roots[path.RootIndex].Root.Target);
                    foreach (RetentionExplanationStep step in path.Path)
                    {
                        Check(step.Source == previous && edges.Any(edge => edge.Source == step.Source &&
                            Identity(edge.Target) == step.Target && edge.Semantics == ReferenceSemantics.StrongRetaining), "Witness crossed a non-retaining edge.");
                        previous = step.Target;
                    }
                    Check(previous == target, "Explanation did not lead to the requested target.");
                }

                HashSet<ResourceIdentity> FixedPoint(IEnumerable<RetentionRoot> seeds)
                {
                    HashSet<ResourceIdentity> closure = [.. seeds.Select(root => Identity(root.Target))];
                    int previous;
                    do
                    {
                        previous = closure.Count;
                        foreach (ResourceReference edge in edges)
                        {
                            if (edge.Semantics == ReferenceSemantics.StrongRetaining && closure.Contains(edge.Source))
                            {
                                _ = closure.Add(Identity(edge.Target));
                            }
                        }
                    } while (previous != closure.Count);
                    return closure;
                }
            }
        }
    }

    private static async Task VerifyBoundariesAsync(CancellationToken ct)
    {
        ResourceIdentity a = new(Left, ResourceKind.Document, "same-digest");
        ResourceIdentity b = new(Right, ResourceKind.Document, "same-digest");
        ResourceIdentity free = new(Right, ResourceKind.Blob, "same-digest");
        ResourceIdentity[] nodes = [a, b, free];
        ResourceReference[] edges = [Edge(a, b, retain: true), Edge(b, a, retain: true)];
        RetentionRoot[] roots = [Root(a, RetentionProtection.Authoritative, First), Root(b, RetentionProtection.Recovery, Second)];
        GraphInspectionScope scope = Scope();
        ResourceGraphResult graph = await ObserveAsync(nodes, edges, roots, scope, ct);
        ResourceGraphResult reordered = await ObserveAsync([.. nodes.Reverse()], [.. edges.Reverse()], [.. roots.Reverse()], scope, ct);
        Check(graph.Generation == reordered.Generation && graph.Generation is not null, "Canonical generation varies with enumeration order.");
        Check(RetentionReachability.Analyze(graph, free, ct: ct).Explanation?.Classification ==
            RetentionClassification.UnreachableInVerifiedScope, "Closed unreferenced target was not classified.");
        ResourceGraphResult provenance = await ObserveAsync(nodes, [.. edges, Edge(a, free, retain: false)], roots, scope, ct);
        Check(RetentionReachability.Analyze(provenance, free, ct: ct).Explanation?.Classification ==
            RetentionClassification.ReferencedOnly, "Non-retaining provenance changed retention.");
        ResourceGraphResult revised = await ObserveAsync(nodes, edges, roots,
            scope with { Workspaces = scope.Workspaces.SetItem(0, scope.Workspaces[0] with { Revision = new(2) }) }, ct);
        Check(graph.Generation != revised.Generation, "Catalog revisions were not bound to the generation.");
        ResourceGraphResult tampered = graph with { References = graph.References.RemoveAt(0) };
        Check(!ReferenceObservationIdentity.Verify(tampered, ct) && !RetentionReachability.Analyze(tampered, ct: ct).Complete,
            "Altered inventory passed generation verification.");

        ResourceReference unknown = Edge(a, free, retain: false) with { Semantics = ReferenceSemantics.Unknown, Retention = TargetRetention.Unknown };
        ResourceReference external = new(a, new(null, ResourceKind.Blob, "external", "another catalog"), "external", ReferenceSemantics.ExternalUnresolved,
            TargetExistence.Required, TargetRetention.Unknown);
        ResourceReference missing = Edge(a, free with { NativeId = "missing" }, retain: true);
        foreach (ReferenceCoverage gap in new[] { ReferenceCoverage.Partial, ReferenceCoverage.Unsupported, ReferenceCoverage.Unavailable,
            ReferenceCoverage.Inconsistent, ReferenceCoverage.Corrupt })
        {
            ResourceGraphResult incomplete = await ResourceGraphResolver.ObserveAsync(scope,
                [Fixture(Left, nodes, [.. edges, unknown, external, missing], roots),
                 Fixture(Right, nodes, edges, roots, writer => writer.ReportGap("fixture-gap", gap, "Known observation boundary"))],
                GraphConsistency.Offline, ct: ct);
            AssertIndeterminate(incomplete);
            Check(incomplete.Diagnostics.Any(static issue => issue.Problem == GraphProblem.UnknownSemantics) &&
                incomplete.Diagnostics.Any(static issue => issue.Problem == GraphProblem.UnknownRetention) &&
                incomplete.Diagnostics.Any(static issue => issue.Problem == GraphProblem.UnresolvedExternal) &&
                incomplete.Diagnostics.Any(static issue => issue.Problem == GraphProblem.MissingRequired), "Distinct failure states were collapsed.");
        }
        AssertIndeterminate(await ObserveAsync(nodes, edges, roots, scope with { HasOpenSharedAuthority = true }, ct));
        AssertIndeterminate(await ResourceGraphResolver.ObserveAsync(scope, [Fixture(Left, nodes, edges, roots),
            Fixture(Right, nodes, edges, roots)], GraphConsistency.BestEffort, ct: ct));
        AssertIndeterminate(await ResourceGraphResolver.ObserveAsync(scope, [Fixture(Left, nodes, edges, roots),
            Fixture(Right, nodes, edges, roots)], GraphConsistency.Offline, new(MaxReferences: 1), ct));
        AssertIndeterminate(await ResourceGraphResolver.ObserveAsync(scope, [Fixture(Left, nodes, edges, roots),
            new FixtureProvider(Right, writer => writer.AddResource(free))], GraphConsistency.Offline, ct: ct));
        ResourceGraphResult failed = await ResourceGraphResolver.ObserveAsync(scope, [Fixture(Left, nodes, edges, roots),
            new FixtureProvider(Right, writer =>
            {
                writer.AddResource(free);
                writer.CompleteKind(ResourceKind.Blob);
                throw new IOException("provider interrupted");
            })], GraphConsistency.Offline, ct: ct);
        AssertIndeterminate(failed);
        Check(failed.Providers.Single(item => item.Domain == Right).CompleteResourceKinds.IsEmpty,
            "An interrupted provider preserved a negative lookup certificate.");
        ResourceGraphResult saturated = await ResourceGraphResolver.ObserveAsync(scope, [
            Fixture(Left, nodes, edges, roots),
            Fixture(Right, nodes, edges, roots, writer =>
            {
                for (int i = 0; i < 32; i++)
                {
                    writer.ReportGap("fixture-gap", ReferenceCoverage.Partial, i.ToString(CultureInfo.InvariantCulture));
                }
                writer.ReportGap("fixture-corruption", ReferenceCoverage.Corrupt, "Additional corrupt evidence");
            })], GraphConsistency.Offline, ct: ct);
        AssertIndeterminate(saturated);
        Check(saturated.Generation is null && saturated.Diagnostics.Any(static issue => issue.Problem == GraphProblem.CorruptEvidence),
            "The diagnostics cap hid corroborating evidence of corruption.");
        AssertIndeterminate(await ObserveAsync(nodes, edges, [.. roots, Root(free, RetentionProtection.Recovery,
            new(Guid.Parse("7d7a232e-f849-45f2-9dd8-a125e6ffb749")))], scope, ct));

        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        try
        {
            _ = RetentionReachability.Analyze(graph, ct: canceled.Token);
            throw new InvalidOperationException("Canceled reachability succeeded.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
        }

        void AssertIndeterminate(ResourceGraphResult observation)
        {
            RetentionAnalysisResult analysis = RetentionReachability.Analyze(observation, free, ct: ct);
            Check(!analysis.Complete && analysis.Explanation?.Classification == RetentionClassification.Indeterminate &&
                analysis.Resources.All(static row => row.Classification is not RetentionClassification.UnreachableInVerifiedScope),
                "Incomplete coverage produced a negative reachability proof.");
        }
    }

    internal static async Task MeasureAsync(CancellationToken ct, bool policies = false)
    {
        using Process process = Process.GetCurrentProcess();
        Console.WriteLine("resources,edges,roots,totalMs,providerMs,graphMs,rootMs,traversalMs,explanationMs,sealMs,verifyMs,allocatedBytes,peakWorkingSetBytes,policyMs,pins,leases,policies,decisions,workingSetBytes");
        foreach ((int size, int degree, int rootCount, int workspaceCount, int sharedStride, int cycleStride, int retainingStride) in new[]
        {
            (1_000, 2, 4, 1, 8, 0, 3),
            (10_000, 2, 16, 2, 4, 32, 2),
            (10_000, 8, 24, 2, 2, 8, 3),
            (40_000, 4, 32, 3, 5, 4, 2),
            (100_000, 4, 48, 4, 2, 2, 1)
        })
        {
            if (policies && size == 10_000 && degree == 8)
            {
                continue;
            }
            ResourceIdentity[] nodes = [.. Enumerable.Range(0, size).Select(index =>
                Node(index) with { Domain = index % sharedStride == 0 ? Right : Left, NativeId = index.ToString(CultureInfo.InvariantCulture) })];
            WorkspaceId[] workspaces = [.. Enumerable.Range(1, workspaceCount).Select(index =>
                new WorkspaceId(new Guid(index, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)))];
            GraphInspectionScope scope = Scope() with { Workspaces = [.. workspaces.Select(Descriptor)] };
            WorkspaceRetentionSnapshot? inventory = policies ? MeasureInventory(scope, nodes, rootCount, ct) : null;
            if (inventory is not null)
            {
                scope = scope with
                {
                    Bindings = [.. scope.Workspaces.SelectMany(workspace => new[] { Left, Right }.Select(domain =>
                        new WorkspaceStorageBinding(new(Guid.NewGuid()), workspace.Id,
                            new(domain, WorkspaceStorageKind.DocumentStore, "/synthetic/" + domain.Value.ToString("D"), "fixture-1",
                                WorkspaceStorageCapabilities.Documents, workspace.Tenant, workspace.Owner, WorkspaceStorageMode.Shared, "synthetic"))))],
                    RetentionAuthoritySha256 = inventory.Sha256,
                    HasOpenSharedAuthority = workspaceCount > 1
                };
            }
            ResourceGraphOptions budget = new(MaxResources: size, MaxReferences: Math.Max(size * degree, rootCount * 8));
            FixtureProvider[] providers = [Create(Left), Create(Right)];
            _ = await RunAsync();
            for (int pass = 0; pass < 3; pass++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                long started = Stopwatch.GetTimestamp();
                (ResourceGraphResult graph, RetentionAnalysisResult analysis, TimeSpan policyTime, int decisionCount) = await RunAsync();
                TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                GraphObservationTimings parts = graph.Timings ?? throw new InvalidOperationException("Missing phase measurements.");
                process.Refresh();
                Console.WriteLine(FormattableString.Invariant($"{size},{size * degree},{graph.Roots.Length},{elapsed.TotalMilliseconds:F3},{parts.ProviderEnumeration.TotalMilliseconds:F3},{parts.GraphConstruction.TotalMilliseconds:F3},{parts.RootCollection.TotalMilliseconds:F3},{analysis.Traversal.TotalMilliseconds:F3},{analysis.ExplanationConstruction.TotalMilliseconds:F3},{parts.GenerationConstruction.TotalMilliseconds:F3},{analysis.GenerationVerification.TotalMilliseconds:F3},{allocated},{process.PeakWorkingSet64},{policyTime.TotalMilliseconds:F3},{inventory?.Pins.Length ?? 0},{inventory?.Leases.Length ?? 0},{inventory?.Policies.Length ?? 0},{decisionCount},{process.WorkingSet64}"));
            }

            async Task<(ResourceGraphResult, RetentionAnalysisResult, TimeSpan, int)> RunAsync()
            {
                ResourceGraphResult graph = await ResourceGraphResolver.ObserveAsync(scope, providers, GraphConsistency.Offline, budget, ct);
                if (inventory is not null)
                {
                    long evaluationStarted = Stopwatch.GetTimestamp();
                    RetentionEvaluation evaluation = RetentionPolicyEvaluator.Evaluate(graph, inventory,
                        new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero), nodes[17], ct);
                    RetentionAnalysisResult composed = evaluation.Reachability;
                    TimeSpan overhead = Stopwatch.GetElapsedTime(evaluationStarted) - composed.Traversal -
                        composed.ExplanationConstruction - composed.GenerationVerification;
                    Check(evaluation.Generation is not null && evaluation.Decisions.Length > 0 &&
                        composed.Resources.All(static row => row.Classification is RetentionClassification.Retained or RetentionClassification.Protected),
                        "Combined policy evaluation weakened an independent root.");
                    return (graph, composed, overhead, evaluation.Decisions.Length);
                }
                RetentionAnalysisResult analysis = RetentionReachability.Analyze(graph, nodes[17], ct: ct);
                Check(analysis.Complete && analysis.Resources.All(static row => row.Classification == RetentionClassification.Retained),
                    "Large graph lost its retained closure.");
                return (graph, analysis, TimeSpan.Zero, 0);
            }

            FixtureProvider Create(StorageDomainId domain) => new(domain, writer =>
            {
                foreach (ResourceIdentity node in nodes.Where(node => node.Domain == domain))
                {
                    writer.AddResource(node);
                    if (inventory is not null)
                    {
                        writer.AddRetentionFact(new(node, RetentionFamily.OperationEvidence));
                    }
                }
                for (int i = 0; i < nodes.Length; i++)
                {
                    if (nodes[i].Domain != domain)
                    {
                        continue;
                    }
                    for (int offset = 1; offset <= degree; offset++)
                    {
                        bool backEdge = offset > 1 && cycleStride > 0 && i >= degree && i % cycleStride == 0;
                        int target = backEdge ? i - offset : (i + offset) % size;
                        bool retains = (offset == 1 || offset % retainingStride == 0) && (backEdge || i + offset < size);
                        writer.AddReference(Edge(nodes[i], nodes[target], retains));
                    }
                }
                for (int i = 0; i < rootCount; i++)
                {
                    ResourceIdentity node = nodes[i * size / rootCount];
                    if (node.Domain == domain)
                    {
                        writer.DeclareRoot(Root(node, inventory is not null && i % retainingStride == 0 ? RetentionProtection.Recovery :
                            RetentionProtection.Authoritative, workspaces[i % workspaces.Length]));
                    }
                }
                if (inventory is not null)
                {
                    foreach (RetentionObligation hold in inventory.Pins.Concat(inventory.Leases).Where(item => item.Subject.Resource.Domain == domain))
                    {
                        writer.DeclareRoot(Root(hold.Subject.Resource, RetentionProtection.Authoritative, hold.Workspace) with
                        {
                            Kind = hold.Pin is not null ? RetentionRootKind.WorkspacePin : RetentionRootKind.WorkspaceLease,
                            Reason = hold.Mutation.Evidence.Sha256
                        });
                    }
                }
                Complete(writer);
            });
        }
    }

    private static WorkspaceRetentionSnapshot MeasureInventory(GraphInspectionScope scope, ResourceIdentity[] resources, int count,
        CancellationToken ct)
    {
        DateTimeOffset utc = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        WorkspaceRetentionSnapshot snapshot = new(scope.Catalog,
            [.. scope.Workspaces.SelectMany(workspace => Enumerable.Range(0, Math.Max(1, count / 16)).Select(index =>
            {
                RetentionMutationReceipt receipt = CreateReceipt(workspace.Id, RetentionMutationKind.PublishPolicy, RetentionObligationState.Published);
                return new RetentionPolicyVersion(workspace.Id, new(receipt.SubjectId), new(1), new(1),
                    [new(RetentionFamily.OperationEvidence, index == 0 ? RetentionMode.Indefinite : RetentionMode.InheritDomain)],
                    "synthetic policy", receipt, null);
            }))],
            [.. Enumerable.Range(0, count * 2).Select(index => Hold(index, pin: true))],
            [.. Enumerable.Range(0, count * 5).Select(index => Hold(index, pin: false))], new string('0', 64), "");
        return snapshot with { Sha256 = RetentionPolicyEvaluator.InventoryDigest(snapshot, ct) };

        RetentionObligation Hold(int index, bool pin)
        {
            WorkspaceDescriptor workspace = scope.Workspaces[index % scope.Workspaces.Length];
            RetentionMutationReceipt receipt = CreateReceipt(workspace.Id,
                pin ? RetentionMutationKind.AddPin : RetentionMutationKind.AcquireLease, RetentionObligationState.Effective);
            return new(workspace.Id, pin ? new(receipt.SubjectId) : null, pin ? null : new(receipt.SubjectId), workspace.Owner,
                new(resources[index * 29 % resources.Length]), "synthetic independent root", 1, RetentionObligationState.Effective,
                utc.AddHours(-2), utc.AddHours(-2), pin ? null : utc.AddMinutes(((index % 7) - 3) * count), receipt.Operation, receipt, null);
        }

        static RetentionMutationReceipt CreateReceipt(WorkspaceId workspace, RetentionMutationKind kind, RetentionObligationState state)
        {
            Guid id = Guid.NewGuid();
            RetentionEvidenceReference evidence = new(Convert.ToHexStringLower(SHA256.HashData(id.ToByteArray())));
            return new(new(Guid.NewGuid()), workspace, kind, id, state, 1, new(0), evidence, evidence, "synthetic");
        }
    }

    private static GraphInspectionScope Scope() => new(new Guid("a658ce96-7809-4f4e-9f4b-94c799bd2ebe"),
        [Descriptor(First), Descriptor(Second)], [], [Left, Right], []);

    private static WorkspaceDescriptor Descriptor(WorkspaceId id) => new(id, new(new Guid("b2227204-88b6-49f5-91fb-e296323c55a2")),
        new(new Guid("8fd2772a-c7d3-48fe-bc82-3fd4214bdc4b")), "retention-fixture", new(1));

    private static Task<ResourceGraphResult> ObserveAsync(ResourceIdentity[] nodes, ResourceReference[] edges, RetentionRoot[] roots,
        GraphInspectionScope scope, CancellationToken ct) => ResourceGraphResolver.ObserveAsync(scope,
            [Fixture(Left, nodes, edges, roots), Fixture(Right, nodes, edges, roots)], GraphConsistency.Offline, ct: ct);

    private static FixtureProvider Fixture(StorageDomainId domain, IEnumerable<ResourceIdentity> nodes, IEnumerable<ResourceReference> edges,
        IEnumerable<RetentionRoot> roots, Action<ResourceGraphWriter>? extra = null) => new(domain, writer =>
        {
            foreach (ResourceIdentity node in nodes.Where(node => node.Domain == domain))
            {
                writer.AddResource(node);
            }
            foreach (ResourceReference edge in edges.Where(edge => edge.Source.Domain == domain))
            {
                writer.AddReference(edge);
            }
            foreach (RetentionRoot root in roots.Where(root => root.Evidence.Domain == domain))
            {
                writer.DeclareRoot(root);
            }
            extra?.Invoke(writer);
            Complete(writer);
        });

    private static void Complete(ResourceGraphWriter writer)
    {
        writer.CompleteKind(ResourceKind.Document);
        writer.CompleteKind(ResourceKind.Blob);
        writer.CompleteReferences();
        writer.CompleteRoots();
    }

    private static ResourceIdentity Node(int index) => new(index % 2 == 0 ? Left : Right,
        index % 4 < 2 ? ResourceKind.Document : ResourceKind.Blob, (index / 4).ToString(CultureInfo.InvariantCulture));

    private static ResourceIdentity Identity(ResourceTarget target) => new(target.Domain!.Value, target.Kind, target.NativeId);

    private static RetentionRoot Root(ResourceIdentity resource, RetentionProtection protection, WorkspaceId workspace) =>
        new(ResourceTarget.From(resource), resource, Provider, RetentionRootKind.DocumentPin, protection, "fixture-root", "present", workspace);

    private static ResourceReference Edge(ResourceIdentity from, ResourceIdentity to, bool retain) =>
        new(from, ResourceTarget.From(to), "fixture-edge", retain ? ReferenceSemantics.StrongRetaining : ReferenceSemantics.NonRetaining,
            retain ? TargetExistence.Required : TargetExistence.Optional, retain ? TargetRetention.Retained : TargetRetention.Unretained);

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class FixtureProvider(StorageDomainId domain, Action<ResourceGraphWriter> read) : IResourceReferenceProvider
    {
        public ReferenceProviderId Id => Provider;
        public StorageDomainId Domain => domain;
        public string Schema => "fixture-1";
        public string ConsistencyBoundary => "immutable fixture";
        public ValueTask EnumerateAsync(ResourceGraphWriter writer, CancellationToken cancellationToken)
        {
            read(writer);
            return ValueTask.CompletedTask;
        }
    }
}
