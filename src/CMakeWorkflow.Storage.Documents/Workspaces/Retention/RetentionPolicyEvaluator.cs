using System.Collections.Immutable;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using Hash = CMakeWorkflow.Storage.Documents.Workspaces.Graph.ReferenceObservationIdentity.CanonicalHash;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public enum RetentionDecisionState
{
    None,
    Required,
    Elapsed,
    Inherited,
    Unmanaged,
    Indeterminate
}

public sealed record RetentionDecision(
    WorkspaceId Workspace,
    ResourceIdentity Resource,
    RetentionFamily Family,
    RetentionPolicyId Policy,
    RetentionPolicyRevision Revision,
    RetentionRule Rule,
    RetentionEvidenceReference Evidence,
    RetentionDecisionState State,
    RetentionClassification ObservedProtection,
    ResourceIdentity? LifecycleEvidence,
    string Reason);

public sealed record RetentionLeaseObservation(RetentionObligation Lease, RetentionExpiration Expiration);

public sealed record RetentionEvaluation(
    DateTimeOffset EvaluatedUtc,
    string ClockContract,
    string? AuthoritySha256,
    string? Generation,
    WorkspaceRetentionSnapshot? Inventory,
    ImmutableArray<RetentionLeaseObservation> Leases,
    ImmutableArray<RetentionDecision> Decisions,
    bool DecisionsTruncated,
    RetentionAnalysisResult Reachability);

public static class RetentionPolicyEvaluator
{
    private const string ClockContract = "local-utc-observation-v1;elapsed-leases-retain-native-holds";

    private sealed record PolicyRule(RetentionPolicyVersion Policy, RetentionRule Rule);

    public static RetentionEvaluation Evaluate(ResourceGraphResult graph, WorkspaceRetentionSnapshot? authority,
        DateTimeOffset evaluationUtc, ResourceIdentity? explain = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ct.ThrowIfCancellationRequested();
        DateTimeOffset utc = evaluationUtc.ToUniversalTime();
        bool bound = authority is null
            ? graph.Scope?.RetentionAuthoritySha256 is null
            : graph.Scope?.Catalog == authority.Catalog && graph.Scope.RetentionAuthoritySha256 == authority.Sha256 &&
              InventoryDigest(authority, ct) == authority.Sha256;
        ResourceGraphResult observed = bound
            ? graph
            : graph with
            {
                Complete = false,
                Generation = null,
                Diagnostics = graph.Diagnostics.Add(new(GraphProblem.InconsistentSnapshot,
                    "Retention inventory does not match the observed authority."))
            };
        RetentionAnalysisResult reachability = RetentionReachability.Analyze(observed, explain, ct: ct);
        string? digest = null;
        if (reachability.Generation is { } generation)
        {
            using Hash hash = new(ct);
            hash.Text("cmwf-retention-evaluation-v1");
            hash.Text(ClockContract);
            hash.Text(generation.Sha256);
            hash.Text(authority?.Sha256);
            hash.Number(utc.UtcTicks);
            digest = Convert.ToHexStringLower(hash.Finish());
        }

        ImmutableArray<RetentionLeaseObservation> leases = authority is null
            ? []
            : [.. authority.Leases.Select(lease => new RetentionLeaseObservation(lease, lease.ExpirationAt(utc)))];
        bool truncated = false;
        ImmutableArray<RetentionDecision> decisions = !bound || authority is null || graph.Scope is null
            ? []
            : Decide(observed, graph.Scope, authority, reachability, utc, out truncated, ct);
        if (reachability.Complete && authority is not null &&
            (truncated || HasUnverifiedHold(graph, authority) || decisions.Any(static item =>
                (item.State is RetentionDecisionState.Required or RetentionDecisionState.Indeterminate) &&
                IsNegative(item.ObservedProtection))))
        {
            reachability = reachability with
            {
                Complete = false,
                Resources =
                [
                    .. reachability.Resources.Select(static row =>
                        row with { Classification = KeepConservative(row.Classification) })
                ],
                Explanation = reachability.Explanation is { } explanation
                    ? explanation with { Classification = KeepConservative(explanation.Classification) }
                    : null,
                Diagnostics = reachability.Diagnostics.Add(new(GraphProblem.UnresolvedProtection,
                    "The evaluation could not corroborate every Workspace retention obligation with a native root."))
            };
            decisions =
            [
                .. decisions.Select(static row =>
                    row with { ObservedProtection = KeepConservative(row.ObservedProtection) })
            ];
        }

        return new(utc, ClockContract, reachability.Generation?.Sha256, digest, authority, leases, decisions, truncated,
            reachability);
    }

    private static bool HasUnverifiedHold(ResourceGraphResult graph, WorkspaceRetentionSnapshot inventory)
    {
        HashSet<(string, ResourceTarget, ResourceIdentity?)> verified =
        [
            .. graph.Roots.Where(static item =>
                    item.Resolution == TargetResolution.Resolved &&
                    item.Root.Protection == RetentionProtection.Authoritative &&
                    item.Root.Kind is RetentionRootKind.WorkspacePin or RetentionRootKind.WorkspaceLease)
                .Select(static item => (item.Root.Evidence.NativeId, item.Root.Target, item.Root.NativeHold))
        ];
        return inventory.Pins.Concat(inventory.Leases).Any(hold => hold.State != RetentionObligationState.Released &&
                                                                   (hold.State != RetentionObligationState.Effective ||
                                                                    hold.NativeHoldName is not { } native ||
                                                                    !verified.Contains((hold.Mutation.Evidence.Sha256,
                                                                        ResourceTarget.From(hold.Subject.Resource),
                                                                        new ResourceIdentity(
                                                                            hold.Subject.Resource.Domain,
                                                                            ResourceKind.DocumentRetention,
                                                                            "2/" + native)))));
    }

    private static RetentionClassification KeepConservative(RetentionClassification classification) =>
        IsNegative(classification) ? RetentionClassification.Indeterminate : classification;

    private static bool IsNegative(RetentionClassification classification) =>
        classification is RetentionClassification.UnreachableInVerifiedScope or RetentionClassification.ReferencedOnly;

    private static ImmutableArray<RetentionDecision> Decide(ResourceGraphResult graph, GraphInspectionScope scope,
        WorkspaceRetentionSnapshot authority, RetentionAnalysisResult reachability, DateTimeOffset utc,
        out bool truncated, CancellationToken ct)
    {
        truncated = false;
        Dictionary<WorkspaceId, ILookup<(RetentionFamily, ResourceIdentity?), PolicyRule>> rules = authority.Policies
            .Where(static policy => policy.Revision == policy.ActiveRevision)
            .GroupBy(static policy => policy.Workspace)
            .ToDictionary(static group => group.Key, static group => group
                .SelectMany(policy => policy.Rules.Select(rule => new PolicyRule(policy, rule)))
                .ToLookup(static item => (item.Rule.Family, item.Rule.Target)));
        if (rules.Count == 0)
        {
            return [];
        }

        ILookup<StorageDomainId, WorkspaceId> placements =
            scope.Bindings.ToLookup(static binding => binding.Domain.Id, static binding => binding.Workspace);
        Dictionary<ResourceIdentity, ResourceRetentionFact> facts =
            graph.RetentionFacts.ToDictionary(static fact => fact.Resource);
        Dictionary<ResourceIdentity, ResourceIdentity> reportOrigins = [];
        HashSet<ResourceIdentity> artifactPayloads = [];
        foreach (InspectedReference entry in graph.References)
        {
            ct.ThrowIfCancellationRequested();
            ResourceReference edge = entry.Reference;
            if (entry.Resolution != TargetResolution.Resolved || edge.Target.Domain is not { } domain)
            {
                continue;
            }

            ResourceIdentity target = new(domain, edge.Target.Kind, edge.Target.NativeId);
            if (edge.Family == "report-origin-operation")
            {
                _ = reportOrigins.TryAdd(edge.Source, target);
            }
            else if (edge.Family == "artifact-payload")
            {
                _ = artifactPayloads.Add(target);
            }
        }

        Dictionary<ResourceIdentity, ResourceRetentionFact> terminal = [];
        foreach (InspectedReference entry in graph.References)
        {
            ct.ThrowIfCancellationRequested();
            ResourceReference edge = entry.Reference;
            if (entry.Resolution == TargetResolution.Resolved && edge.Family == "terminal-report" &&
                edge.Target.Domain is { } domain)
            {
                ResourceIdentity report = new(domain, edge.Target.Kind, edge.Target.NativeId);
                if (reportOrigins.TryGetValue(report, out ResourceIdentity origin) && origin == edge.Source &&
                    facts.TryGetValue(report, out ResourceRetentionFact? fact) && fact.CompletedUtc is not null)
                {
                    _ = terminal.TryAdd(edge.Source, fact);
                    _ = terminal.TryAdd(report, fact);
                }
            }
        }

        ImmutableArray<RetentionDecision>.Builder decisions = ImmutableArray.CreateBuilder<RetentionDecision>();
        HashSet<RetentionPolicyId> seen = [];
        foreach (ResourceRetention row in reachability.Resources)
        {
            ct.ThrowIfCancellationRequested();
            RetentionFamily family = facts.TryGetValue(row.Resource, out ResourceRetentionFact? fact) ? fact.Family :
                artifactPayloads.Contains(row.Resource) ? RetentionFamily.Artifact : KindFamily(row.Resource.Kind);
            if (family == RetentionFamily.None)
            {
                continue;
            }

            int familyCount = family == RetentionFamily.Profiling && artifactPayloads.Contains(row.Resource) ? 2 : 1;
            ResourceRetentionFact? lifecycle = reachability.Generation is not null &&
                                               terminal.TryGetValue(row.Resource,
                                                   out ResourceRetentionFact? terminalFact)
                ? terminalFact
                : null;
            for (int i = 0; i < familyCount; i++)
            {
                RetentionFamily applicable = i == 0 ? family : RetentionFamily.Artifact;
                foreach (WorkspaceId workspace in placements[row.Resource.Domain])
                {
                    if (!rules.TryGetValue(workspace,
                            out ILookup<(RetentionFamily, ResourceIdentity?), PolicyRule>? workspaceRules))
                    {
                        continue;
                    }

                    seen.Clear();
                    foreach (PolicyRule item in workspaceRules[(applicable, row.Resource)]
                                 .Concat(workspaceRules[(applicable, null)])
                                 .Concat(workspaceRules[(RetentionFamily.None, null)]))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!seen.Add(item.Policy.Id))
                        {
                            continue;
                        }

                        if (decisions.Count == 1_000_000)
                        {
                            truncated = true;
                            return decisions.ToImmutable();
                        }

                        (RetentionDecisionState state, string reason) = Interpret(item.Rule, row, lifecycle, utc);
                        decisions.Add(new(workspace, row.Resource, applicable, item.Policy.Id, item.Policy.Revision,
                            item.Rule,
                            item.Policy.Publication.Evidence, state, row.Classification, lifecycle?.Resource, reason));
                    }
                }
            }
        }

        return decisions.ToImmutable();
    }

    private static (RetentionDecisionState State, string Reason) Interpret(RetentionRule rule, ResourceRetention row,
        ResourceRetentionFact? lifecycle, DateTimeOffset utc)
    {
        return rule.Mode switch
        {
            RetentionMode.Indefinite => (RetentionDecisionState.Required,
                "The active policy requires indefinite protection."),
            RetentionMode.Duration when lifecycle?.CompletedUtc is not { } completed || utc < completed =>
                (RetentionDecisionState.Indeterminate,
                    "No coordinated terminal event supplies a usable retention start time."),
            RetentionMode.Duration when utc - lifecycle.CompletedUtc.Value < rule.Duration =>
                (RetentionDecisionState.Required, "The terminal window remains in effect."),
            RetentionMode.Duration => (RetentionDecisionState.Elapsed,
                "The policy window elapsed. Independent roots still apply."),
            RetentionMode.ActiveAndRecoverable when row.Classification == RetentionClassification.Indeterminate =>
                (RetentionDecisionState.Indeterminate, "Active and recovery protection could not be fully observed."),
            RetentionMode.ActiveAndRecoverable or RetentionMode.PinnedOnly or RetentionMode.InheritDomain =>
                (RetentionDecisionState.Inherited, "Protection follows the effective roots in the reference graph."),
            RetentionMode.Unmanaged => (RetentionDecisionState.Unmanaged,
                "This policy adds no obligation. Independent roots still apply."),
            RetentionMode.None => (RetentionDecisionState.Indeterminate, "Unknown policy semantics."),
            _ => (RetentionDecisionState.Indeterminate, "Unknown policy semantics.")
        };
    }

    private static RetentionFamily KindFamily(ResourceKind kind)
    {
        return kind switch
        {
            ResourceKind.Operation or ResourceKind.AdmissionSnapshot or ResourceKind.Checkpoint
                or ResourceKind.DispatchReceipt => RetentionFamily.OperationEvidence,
            ResourceKind.PipelineRun or ResourceKind.PipelineStage or ResourceKind.Experiment => RetentionFamily
                .Pipeline,
            ResourceKind.SourceSnapshot or ResourceKind.LoreObject or ResourceKind.SourceBundle => RetentionFamily
                .Source,
            ResourceKind.CampaignDefinition or ResourceKind.CampaignResult or ResourceKind.CampaignCorpus =>
                RetentionFamily.Campaign,
            ResourceKind.ProcessReport => RetentionFamily.TerminalResult,
            ResourceKind.ArtifactManifest => RetentionFamily.Artifact,
            ResourceKind.EnvironmentLock => RetentionFamily.Environment,
            ResourceKind.ActionKey => RetentionFamily.ActionCache,
            ResourceKind.ToolPackage or ResourceKind.ToolInstallation or ResourceKind.ProvisioningReceipt =>
                RetentionFamily.Tooling,
            ResourceKind.HistoryRun => RetentionFamily.HistoricalMeasurement,
            ResourceKind.None or ResourceKind.Workspace or ResourceKind.StorageDomain or ResourceKind.WorkspaceMutation
                or
                ResourceKind.Document or ResourceKind.Blob or ResourceKind.HostIdentity
                or ResourceKind.DocumentRetention or
                ResourceKind.WorkspaceRetentionDeclaration => RetentionFamily.None,
            _ => RetentionFamily.None
        };
    }

    internal static bool MatchesKind(RetentionFamily family, ResourceKind kind) =>
        kind == ResourceKind.Blob ? family is RetentionFamily.Artifact or RetentionFamily.Profiling :
        kind == ResourceKind.Document ? family is RetentionFamily.OperationEvidence or RetentionFamily.TerminalResult
            or RetentionFamily.Pipeline or
            RetentionFamily.Campaign or RetentionFamily.HistoricalMeasurement : KindFamily(kind) == family;

    internal static string InventoryDigest(WorkspaceRetentionSnapshot inventory, CancellationToken ct)
    {
        using Hash hash = new(ct);
        hash.Text("cmwf-retention-inventory-v1");
        hash.Guid(inventory.Catalog);
        hash.Text(inventory.EvidenceSha256);
        hash.Sequence(inventory.Policies, static (writer, policy) =>
        {
            writer.Guid(policy.Workspace.Value);
            writer.Guid(policy.Id.Value);
            writer.Number(policy.Revision.Value);
            writer.Number(policy.ActiveRevision.Value);
            writer.Text(policy.Reason);
            WriteReceipt(writer, policy.Publication);
            writer.Number(policy.Activation is null ? 0 : 1);
            if (policy.Activation is { } activation)
            {
                WriteReceipt(writer, activation);
            }

            writer.Sequence(policy.Rules, static (item, rule) =>
            {
                item.Number((int)rule.Family);
                item.Number((int)rule.Mode);
                item.Number(rule.Duration?.Ticks ?? 0);
                WriteResource(item, rule.Target);
            });
        });
        hash.Sequence(inventory.Pins, WriteHold);
        hash.Sequence(inventory.Leases, WriteHold);
        return Convert.ToHexStringLower(hash.Finish());
    }

    private static void WriteHold(Hash writer, RetentionObligation hold)
    {
        writer.Guid(hold.Workspace.Value);
        writer.Guid(hold.Pin?.Value ?? Guid.Empty);
        writer.Guid(hold.Lease?.Value ?? Guid.Empty);
        writer.Guid(hold.Owner.Value);
        writer.Identity(hold.Subject.Resource);
        WriteResource(writer, hold.Subject.ExecutionBinding);
        writer.Text(hold.Reason);
        writer.Number(hold.Revision);
        writer.Number((int)hold.State);
        writer.Number(hold.Created.UtcTicks);
        writer.Number(hold.Observed.UtcTicks);
        writer.Number(hold.Expires?.UtcTicks ?? 0);
        writer.Guid(hold.Acquisition.Value);
        writer.Text(hold.NativeHoldName);
        WriteReceipt(writer, hold.Mutation);
    }

    private static void WriteReceipt(Hash writer, RetentionMutationReceipt receipt)
    {
        writer.Guid(receipt.Operation.Value);
        writer.Guid(receipt.Workspace.Value);
        writer.Guid(receipt.SubjectId);
        writer.Number((int)receipt.Kind);
        writer.Number((int)receipt.State);
        writer.Number(receipt.Revision);
        writer.Number(receipt.ActiveRevision.Value);
        writer.Text(receipt.Intent.Sha256);
        writer.Text(receipt.Evidence.Sha256);
        writer.Text(receipt.Detail);
    }

    private static void WriteResource(Hash writer, ResourceIdentity? resource)
    {
        writer.Number(resource.HasValue ? 1 : 0);
        if (resource is { } value)
        {
            writer.Identity(value);
        }
    }
}