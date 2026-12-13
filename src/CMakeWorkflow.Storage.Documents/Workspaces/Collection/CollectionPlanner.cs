using System.Collections.Immutable;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public enum CollectionBlocker
{
    IncompleteCoverage,
    Uncoordinated,
    OpenExternalAuthority,
    UnsupportedNativeSemantics,
    NativeReader,
    Retained,
    ActiveOrRecoveryProtection,
    RequiredByPolicy,
    PendingProtection,
    SurvivingReference,
    DependencyCycle,
    OutsideScope,
    ClockUncertain
}

public sealed record CollectionUnit(
    ResourceIdentity Blob,
    ImmutableArray<ResourceIdentity> Descriptors,
    long ByteLength,
    bool NativeReader);

public sealed record CollectionCandidate(CollectionUnit Unit, ImmutableArray<CollectionBlocker> Blockers);

public sealed record CollectionEffect(CollectionUnit Unit, ImmutableArray<ResourceIdentity> After);

public sealed record CollectionScope(
    ImmutableArray<WorkspaceId> Workspaces,
    StorageDomainId? Domain,
    ResourceKind? Family = null);

public sealed record CollectionPlanningResult(
    ImmutableArray<CollectionCandidate> Candidates,
    ImmutableArray<CollectionEffect> Effects,
    ImmutableArray<CollectionBlocker> Blockers,
    long EstimatedBytes);

public static class CollectionPlanner
{
    public const string Capability = "standalone-document-catalog-2/blob-with-descriptors/v1";

    public static bool Supports(WorkspaceStorageDomain? domain) =>
        domain is not null && domain.Kind == WorkspaceStorageKind.DocumentStore &&
        domain.Schema == "document-catalog-2" && domain.Capabilities == WorkspaceStorageCapabilities.Documents;

    /// <summary>Reviews proposed units against a verified graph and its matching retention inventory.</summary>
    public static CollectionPlanningResult Analyze(ResourceGraphResult graph, WorkspaceRetentionSnapshot? authority,
        CollectionScope scope,
        IEnumerable<CollectionUnit> nativeUnits, DateTimeOffset evaluatedUtc, int maxCandidates = 10_000,
        CancellationToken ct = default) =>
        Analyze(graph, RetentionPolicyEvaluator.Evaluate(graph, authority, evaluatedUtc, ct: ct), scope, nativeUnits,
            maxCandidates, ct);

    internal static CollectionPlanningResult Analyze(ResourceGraphResult graph, RetentionEvaluation retention,
        CollectionScope scope,
        IEnumerable<CollectionUnit> nativeUnits, int maxCandidates = 10_000, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(retention);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(nativeUnits);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCandidates, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxCandidates, 250_000);
        List<CollectionBlocker> global = [];
        if (graph.Consistency != GraphConsistency.Offline || !ReferenceObservationIdentity.Verify(graph, ct))
        {
            global.Add(CollectionBlocker.Uncoordinated);
        }

        if (!graph.Complete || !retention.Reachability.Complete || retention.DecisionsTruncated ||
            graph.Generation is null || graph.Generation.Sha256 != retention.AuthoritySha256)
        {
            global.Add(CollectionBlocker.IncompleteCoverage);
        }

        if (retention.Leases.Any(static lease => lease.Expiration == RetentionExpiration.ClockUncertain))
        {
            global.Add(CollectionBlocker.ClockUncertain);
        }

        if (graph.Scope?.HasOpenSharedAuthority == true)
        {
            global.Add(CollectionBlocker.OpenExternalAuthority);
        }

        if (graph.Scope is null || scope.Workspaces.IsDefaultOrEmpty ||
            !scope.Workspaces.ToHashSet().SetEquals(graph.Scope.Workspaces.Select(static workspace => workspace.Id)))
        {
            global.Add(CollectionBlocker.OutsideScope);
        }

        WorkspaceStorageDomain[] domains = graph.Scope is null
            ? []
            :
            [
                .. graph.Scope.Bindings.Select(static binding => binding.Domain)
                    .Where(domain => scope.Domain is null || scope.Domain == domain.Id)
                    .DistinctBy(static domain => domain.Id)
            ];
        HashSet<StorageDomainId> supported = [.. domains.Where(Supports).Select(static domain => domain.Id)];
        if (supported.Count == 0 || domains.Any(domain => !supported.Contains(domain.Id)) ||
            scope.Family is not (null or ResourceKind.Blob or ResourceKind.Document))
        {
            global.Add(CollectionBlocker.UnsupportedNativeSemantics);
        }

        CollectionUnit[] units =
        [
            .. nativeUnits.Where(unit => scope.Domain is null || scope.Domain == unit.Blob.Domain)
                .Take(maxCandidates + 1).OrderBy(static unit => unit.Blob, ResourceGraphResolver.IdentityOrder)
        ];
        if (units.Length > maxCandidates)
        {
            return new([], [], [.. global, CollectionBlocker.IncompleteCoverage], 0);
        }

        Dictionary<ResourceIdentity, ResourceRetention> protection =
            retention.Reachability.Resources.ToDictionary(static row => row.Resource);
        HashSet<ResourceIdentity> policy =
        [
            .. retention.Decisions.Where(static row =>
                    row.State is RetentionDecisionState.Required or RetentionDecisionState.Indeterminate)
                .Select(static row => row.Resource)
        ];
        Dictionary<ResourceIdentity, int> ownership = [];
        HashSet<CollectionBlocker>[] reasons = new HashSet<CollectionBlocker>[units.Length];
        List<int>[] dependencies = new List<int>[units.Length];
        List<int>[] dependents = new List<int>[units.Length];
        for (int i = 0; i < units.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            CollectionUnit unit = units[i];
            reasons[i] = [.. global];
            dependencies[i] = [];
            dependents[i] = [];
            if (unit.NativeReader)
            {
                _ = reasons[i].Add(CollectionBlocker.NativeReader);
            }

            if (!supported.Contains(unit.Blob.Domain))
            {
                _ = reasons[i].Add(CollectionBlocker.UnsupportedNativeSemantics);
            }

            if (scope.Family == ResourceKind.Document && unit.Descriptors.IsEmpty)
            {
                _ = reasons[i].Add(CollectionBlocker.OutsideScope);
            }

            foreach (ResourceIdentity member in unit.Descriptors.Prepend(unit.Blob))
            {
                if (!ownership.TryAdd(member, i))
                {
                    throw new InvalidDataException("A native resource belongs to multiple collection units.");
                }

                if (!protection.TryGetValue(member, out ResourceRetention? known))
                {
                    _ = reasons[i].Add(CollectionBlocker.IncompleteCoverage);
                }
                else if (known.Classification == RetentionClassification.Retained)
                {
                    _ = reasons[i].Add(CollectionBlocker.Retained);
                }
                else if (known.Classification == RetentionClassification.Protected)
                {
                    _ = reasons[i].Add(CollectionBlocker.ActiveOrRecoveryProtection);
                }
                else if (known.Classification is not (RetentionClassification.UnreachableInVerifiedScope
                         or RetentionClassification.ReferencedOnly))
                {
                    _ = reasons[i].Add(CollectionBlocker.PendingProtection);
                }

                if (policy.Contains(member))
                {
                    _ = reasons[i].Add(CollectionBlocker.RequiredByPolicy);
                }
            }
        }

        HashSet<(int Source, int Target)> edges = [];
        foreach (InspectedReference entry in graph.References)
        {
            ct.ThrowIfCancellationRequested();
            ResourceReference reference = entry.Reference;
            if (entry.Resolution != TargetResolution.Resolved || reference.Existence != TargetExistence.Required ||
                reference.Target.Domain is not { } domain ||
                !ownership.TryGetValue(new(domain, reference.Target.Kind, reference.Target.NativeId), out int target))
            {
                continue;
            }

            if (!ownership.TryGetValue(reference.Source, out int source))
            {
                _ = reasons[target].Add(CollectionBlocker.SurvivingReference);
            }
            else if (source != target && edges.Add((source, target)))
            {
                dependencies[target].Add(source);
                dependents[source].Add(target);
            }
        }

        Queue<int> blocked = new(Enumerable.Range(0, units.Length).Where(index => reasons[index].Count != 0));
        while (blocked.TryDequeue(out int item))
        {
            ct.ThrowIfCancellationRequested();
            foreach (int dependent in dependents[item])
            {
                bool wasEligible = reasons[dependent].Count == 0;
                _ = reasons[dependent].Add(CollectionBlocker.SurvivingReference);
                if (wasEligible)
                {
                    blocked.Enqueue(dependent);
                }
            }
        }

        int[] remaining = [.. dependencies.Select(static group => group.Count)];
        PriorityQueue<int, int> ready = new();
        for (int i = 0; i < units.Length; i++)
        {
            if (reasons[i].Count == 0 && remaining[i] == 0)
            {
                ready.Enqueue(i, i);
            }
        }

        ImmutableArray<CollectionEffect>.Builder effects = ImmutableArray.CreateBuilder<CollectionEffect>();
        long bytes = 0;
        while (ready.TryDequeue(out int index, out _))
        {
            ct.ThrowIfCancellationRequested();
            effects.Add(new(units[index],
            [
                .. dependencies[index].Select(parent => units[parent].Blob).Order(ResourceGraphResolver.IdentityOrder)
            ]));
            bytes = checked(bytes + units[index].ByteLength);
            foreach (int next in dependents[index])
            {
                remaining[next]--;
                if (remaining[next] == 0 && reasons[next].Count == 0)
                {
                    ready.Enqueue(next, next);
                }
            }
        }

        for (int i = 0; i < units.Length; i++)
        {
            if (remaining[i] > 0 && reasons[i].Count == 0)
            {
                _ = reasons[i].Add(CollectionBlocker.DependencyCycle);
            }
        }

        return new([.. units.Select((unit, index) => new CollectionCandidate(unit, [.. reasons[index].Order()]))],
            effects.ToImmutable(), [.. global], bytes);
    }
}