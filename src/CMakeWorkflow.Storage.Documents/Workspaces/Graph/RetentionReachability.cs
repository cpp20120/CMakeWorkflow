using System.Collections.Immutable;
using System.Diagnostics;

namespace CMakeWorkflow.Storage.Documents.Workspaces.Graph;

/// <summary>Read-only reachability evidence over a federated inventory. A result cannot authorize retention mutations.</summary>
public static class RetentionReachability
{
    private readonly record struct Arc(ResourceIdentity Resource, string Family);

    private readonly record struct Witness(int RootIndex, ResourceIdentity? Previous, string? Family);

    public static RetentionAnalysisResult Analyze(ResourceGraphResult observation, ResourceIdentity? explain = null,
        int maxExplanations = 16, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxExplanations, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxExplanations, 64);
        long verifying = Stopwatch.GetTimestamp();
        bool sealedObservation = ReferenceObservationIdentity.Verify(observation, ct);
        TimeSpan verification = Stopwatch.GetElapsedTime(verifying);
        long started = Stopwatch.GetTimestamp();
        List<GraphDiagnostic> diagnostics = [.. observation.Diagnostics];
        if (!sealedObservation)
        {
            diagnostics.Add(new(
                observation.Generation is null ? GraphProblem.Uncoordinated : GraphProblem.InconsistentSnapshot,
                "No valid coordinated inventory generation is available."));
        }

        if (observation.Scope?.HasOpenSharedAuthority == true)
        {
            diagnostics.Add(new(GraphProblem.ScopeBoundary,
                "A shared authority can have consumers outside this catalog. Negative reachability is indeterminate."));
        }

        bool complete = sealedObservation && observation.Complete && diagnostics.Count == 0;

        HashSet<ResourceIdentity> nodes = [.. observation.Resources];
        HashSet<StorageDomainId> domains = [.. observation.Scope?.RequiredDomains ?? []];
        Dictionary<ResourceIdentity, List<Arc>> forward = [];
        Dictionary<ResourceIdentity, List<Arc>>? reverse = explain is not null ? [] : null;
        HashSet<ResourceIdentity> nonRetaining = [];
        foreach (InspectedReference item in observation.References)
        {
            ct.ThrowIfCancellationRequested();
            ResourceReference edge = item.Reference;
            if (item.Resolution != TargetResolution.Resolved || edge.Target.Domain is not { } domain)
            {
                continue;
            }

            ResourceIdentity target = new(domain, edge.Target.Kind, edge.Target.NativeId);
            if (!nodes.Contains(edge.Source) || !nodes.Contains(target))
            {
                continue;
            }

            if (edge.Semantics == ReferenceSemantics.StrongRetaining && edge.Retention == TargetRetention.Retained &&
                edge.Existence is TargetExistence.Required or TargetExistence.Optional)
            {
                AddArc(forward, edge.Source, new(target, edge.Family));
                if (reverse is not null)
                {
                    AddArc(reverse, target, new(edge.Source, edge.Family));
                }
            }
            else if (edge.Retention == TargetRetention.Unretained &&
                     edge.Semantics is ReferenceSemantics.NonRetaining or ReferenceSemantics.DerivedIndex &&
                     edge.Family is not ("domain-inventory" or "workspace-storage-binding" or "document-root"))
            {
                _ = nonRetaining.Add(target);
            }
        }

        Dictionary<ResourceIdentity, Witness> witnesses = [];
        Queue<ResourceIdentity> pending = new();
        Dictionary<ResourceIdentity, List<int>>? rootsByTarget = explain is not null ? [] : null;
        Seed(RetentionProtection.Authoritative);
        Traverse();
        Seed(RetentionProtection.ActiveUsage);
        Seed(RetentionProtection.Recovery);
        Traverse();

        ImmutableArray<ResourceRetention>.Builder rows =
            ImmutableArray.CreateBuilder<ResourceRetention>(observation.Resources.Length);
        foreach (ResourceIdentity node in observation.Resources)
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(Classify(node));
        }

        TimeSpan traversal = Stopwatch.GetElapsedTime(started);
        long explaining = Stopwatch.GetTimestamp();
        RetentionExplanationResult? explanation = explain is { } selected
            ? Explain(selected, Classify(selected).Classification, reverse!, rootsByTarget!, maxExplanations, ct)
            : null;
        return new(complete, sealedObservation ? observation.Generation : null, rows.MoveToImmutable(), explanation,
            [.. diagnostics],
            traversal, Stopwatch.GetElapsedTime(explaining))
        {
            GenerationVerification = verification
        };

        void Seed(RetentionProtection protection)
        {
            for (int i = 0; i < observation.Roots.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                ObservedRetentionRoot root = observation.Roots[i];
                if (root.Resolution != TargetResolution.Resolved || root.Root.Protection != protection ||
                    root.Root.Target.Domain is not { } domain)
                {
                    continue;
                }

                ResourceIdentity target = new(domain, root.Root.Target.Kind, root.Root.Target.NativeId);
                if (!nodes.Contains(target))
                {
                    continue;
                }

                if (rootsByTarget is not null)
                {
                    if (!rootsByTarget.TryGetValue(target, out List<int>? rootIndices))
                    {
                        rootIndices = [];
                        rootsByTarget.Add(target, rootIndices);
                    }

                    rootIndices.Add(i);
                }

                if (witnesses.TryAdd(target, new(i, null, null)))
                {
                    pending.Enqueue(target);
                }
            }
        }

        void Traverse()
        {
            while (pending.TryDequeue(out ResourceIdentity source))
            {
                ct.ThrowIfCancellationRequested();
                if (!forward.TryGetValue(source, out List<Arc>? outgoing))
                {
                    continue;
                }

                int index = witnesses[source].RootIndex;
                foreach (Arc edge in outgoing)
                {
                    ct.ThrowIfCancellationRequested();
                    if (witnesses.TryAdd(edge.Resource, new(index, source, edge.Family)))
                    {
                        pending.Enqueue(edge.Resource);
                    }
                }
            }
        }

        ResourceRetention Classify(ResourceIdentity node)
        {
            if (witnesses.TryGetValue(node, out Witness witness))
            {
                RetentionClassification classification =
                    observation.Roots[witness.RootIndex].Root.Protection == RetentionProtection.Authoritative
                        ? RetentionClassification.Retained
                        : RetentionClassification.Protected;
                return new(node, classification, witness.RootIndex, witness.Previous, witness.Family);
            }

            return observation.Scope is not null && !domains.Contains(node.Domain)
                ?
                new(node, RetentionClassification.OutsideScope)
                :
                !complete || !nodes.Contains(node)
                    ? new(node, RetentionClassification.Indeterminate)
                    :
                    new(node,
                        nonRetaining.Contains(node)
                            ? RetentionClassification.ReferencedOnly
                            : RetentionClassification.UnreachableInVerifiedScope);
        }
    }

    private static void AddArc(Dictionary<ResourceIdentity, List<Arc>> arcs, ResourceIdentity node, Arc edge)
    {
        if (!arcs.TryGetValue(node, out List<Arc>? entries))
        {
            entries = [];
            arcs.Add(node, entries);
        }

        entries.Add(edge);
    }

    private static RetentionExplanationResult Explain(ResourceIdentity target, RetentionClassification classification,
        Dictionary<ResourceIdentity, List<Arc>> reverse, Dictionary<ResourceIdentity, List<int>> rootsByTarget,
        int maxExplanations,
        CancellationToken ct)
    {
        if (classification is not (RetentionClassification.Retained or RetentionClassification.Protected))
        {
            return new(target, classification, [], false);
        }

        const int maxSteps = 8192;
        Queue<ResourceIdentity> pending = new();
        Dictionary<ResourceIdentity, Arc> next = new() { [target] = default };
        List<RetentionExplanation> explanations = [];
        pending.Enqueue(target);
        int emittedSteps = 0;
        bool truncated = false;
        while (pending.TryDequeue(out ResourceIdentity resource) && !truncated)
        {
            ct.ThrowIfCancellationRequested();
            if (rootsByTarget.TryGetValue(resource, out List<int>? roots))
            {
                foreach (int index in roots)
                {
                    if (explanations.Count == maxExplanations || !AddPath(resource, index))
                    {
                        truncated = true;
                        break;
                    }
                }
            }

            if (reverse.TryGetValue(resource, out List<Arc>? incoming))
            {
                foreach (Arc edge in incoming)
                {
                    ct.ThrowIfCancellationRequested();
                    if (next.TryAdd(edge.Resource, new(resource, edge.Family)))
                    {
                        pending.Enqueue(edge.Resource);
                    }
                }
            }
        }

        return new(target, classification, [.. explanations.OrderBy(static value => value.RootIndex)], truncated);

        bool AddPath(ResourceIdentity start, int index)
        {
            ImmutableArray<RetentionExplanationStep>.Builder path =
                ImmutableArray.CreateBuilder<RetentionExplanationStep>();
            ResourceIdentity from = start;
            while (from != target)
            {
                ct.ThrowIfCancellationRequested();
                if (emittedSteps + path.Count == maxSteps)
                {
                    return false;
                }

                Arc edge = next[from];
                path.Add(new(from, edge.Resource, edge.Family));
                from = edge.Resource;
            }

            emittedSteps += path.Count;
            explanations.Add(new(index, path.ToImmutable()));
            return true;
        }
    }
}