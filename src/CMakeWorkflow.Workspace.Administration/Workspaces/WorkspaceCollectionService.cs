using System.Collections.Immutable;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Developer.Workspaces;

internal static partial class WorkspaceCollectionService
{
    internal static async Task<CollectionInspection> InspectAsync(WorkspaceCatalog catalog,
        CollectionObservationOptions options, bool showCandidates,
        ResourceIdentity? focus, CancellationToken ct)
    {
        Observation observed = await ObserveAsync(catalog, options, ct);
        ImmutableArray<CollectionCandidate> candidates = !showCandidates
            ? []
            :
            [
                .. observed.Planning.Candidates.Where(item =>
                    focus is null || item.Unit.Blob == focus.Value || item.Unit.Descriptors.Contains(focus.Value))
            ];
        int unresolved = observed.Graph.References.Count(static item =>
            item.Resolution is not (TargetResolution.Resolved or TargetResolution.MissingOptional));
        CollectionInspection projection = new(1, options.Scope, observed.Graph.Generation, observed.Readiness,
            observed.Planning.Blockers, observed.NativeIssue, observed.Graph.Providers, observed.Graph.Diagnostics,
            candidates,
            new(observed.Graph.Resources.Length, observed.Planning.Candidates.Length, observed.Planning.Effects.Length,
                observed.Planning.Candidates.Length - observed.Planning.Effects.Length,
                observed.Planning.Effects.Sum(static effect => effect.Unit.Descriptors.Length),
                observed.Planning.Candidates.Where(static item => item.Unit.Descriptors.Length > 1)
                    .Sum(static item => item.Unit.ByteLength),
                observed.Evaluation.Reachability.Resources.Count(static item =>
                    item.Classification is RetentionClassification.Protected or RetentionClassification.Retained),
                unresolved, observed.Planning.EstimatedBytes));
        return projection;
    }

    internal static async Task<CollectionPublication> PlanAsync(WorkspaceCatalog catalog,
        CollectionObservationOptions options, string destination, Guid operation, CancellationToken ct)
    {
        string path = WorkspaceStorageProbe.Canonical(destination);
        CollectionReceipt? previous = catalog.FindCollectionPublicationForReplay(operation);
        byte[] frame;
        CollectionReceipt receipt;
        if (previous is null)
        {
            Observation observed = await ObserveAsync(catalog, options, ct);
            if (observed.Readiness != CollectionReadiness.Ready)
            {
                return new(1, path, null, null, observed.Readiness, observed.Planning.Blockers, observed.NativeIssue);
            }

            CollectionPlan plan = observed.ToPlan(options, ct);
            frame = plan.Encode();
            await catalog.WithCollectionExportBoundaryAsync(path, () => RequireExistingFileMatchAsync(path, frame, ct));
            receipt = await catalog.PublishCollectionPlanAsync(frame, operation, ct);
        }
        else
        {
            frame = catalog.ReadCollectionPlan(previous.PlanSha256);
            CollectionPlan plan = CollectionPlan.Decode(frame);
            if (previous.Principal is not null || !plan.Scope.Workspaces.SequenceEqual(options.Scope.Workspaces) ||
                plan.Scope.Domain != options.Scope.Domain || plan.Scope.Family != options.Scope.Family ||
                plan.Budget != options.Budget || plan.MaxCandidates != options.MaxCandidates)
            {
                throw new InvalidOperationException(
                    "Collection operation identity already records a different request.");
            }

            receipt = previous;
        }

        await catalog.WithCollectionExportBoundaryAsync(path, async () =>
        {
            if (!await RequireExistingFileMatchAsync(path, frame, ct))
            {
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await DurableByteWriter.WriteAsync(temporary, frame, ct);
                    DurableByteWriter.PublishNewFile(temporary, path);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
        });
        return new(1, path, receipt.PlanSha256, receipt, CollectionReadiness.Ready, [], null);
    }

    private static async Task<bool> RequireExistingFileMatchAsync(string path, byte[] frame, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        byte[] existing = await ReadAsync(path, ct);
        return frame.AsSpan().SequenceEqual(existing)
            ? true
            : throw new IOException("Collection plan destination already contains different bytes.");
    }

    internal static async Task<CollectionReview> ShowAsync(string path, CancellationToken ct)
    {
        byte[] frame = await ReadAsync(path, ct);
        return new(1, WorkspaceIdentity.Digest(frame), CollectionPlanner.Capability, CollectionPlan.Decode(frame),
            null);
    }

    internal static async Task<CollectionReceipt> ApproveAsync(WorkspaceCatalog catalog, string path, string sha,
        Guid operation, PrincipalId principal,
        CancellationToken ct)
    {
        CollectionReceipt receipt =
            await catalog.ApproveCollectionPlanAsync(await ReadAsync(path, ct), sha, operation, principal, ct);
        return receipt;
    }

    internal static CollectionReview Status(WorkspaceCatalog catalog, WorkspaceId id, string sha)
    {
        CollectionPlan plan = CollectionPlan.Decode(catalog.ReadCollectionPlan(sha));
        return plan.Scope.Workspaces.Contains(id) && plan.Catalog == catalog.CatalogIdentity()
            ? new(1, sha, CollectionPlanner.Capability, plan, catalog.FindCollectionApproval(sha))
            : throw new InvalidDataException("Collection plan belongs to another authority scope.");
    }

    internal static async Task<CollectionValidation> VerifyAsync(WorkspaceCatalog catalog, string path,
        CancellationToken ct)
    {
        byte[] frame = await ReadAsync(path, ct);
        string sha = WorkspaceIdentity.Digest(frame);
        CollectionPlan plan = CollectionPlan.Decode(frame);
        CollectionReceipt? approval =
            plan.Catalog == catalog.CatalogIdentity() ? catalog.FindCollectionApproval(sha) : null;
        if (approval is null)
        {
            return new(1, sha, CollectionValidationState.ApprovalMismatch, null, null);
        }

        CollectionObservationOptions options = new(plan.Scope, plan.Budget, plan.MaxCandidates);
        Observation observed = await ObserveAsync(catalog, options, ct);
        return new(1, sha, ValidateObservation(plan, frame, observed, ct), observed.Graph.Generation,
            observed.Evaluation.EvaluatedUtc);
    }

    private static CollectionValidationState ValidateObservation(CollectionPlan plan, byte[] frame,
        Observation observed, CancellationToken ct)
    {
        CollectionValidationState state;
        if (observed.Graph.Scope is not { } scope || !plan.Workspaces.SequenceEqual(Revisions(scope)))
        {
            state = CollectionValidationState.WorkspaceRevisionChanged;
        }
        else if (!plan.Bindings.SequenceEqual(CollectionPlan.ObserveBindings(scope, plan.Scope)))
        {
            state = CollectionValidationState.DomainBindingChanged;
        }
        else if (observed.Evaluation.EvaluatedUtc < plan.EvaluatedUtc ||
                 observed.Planning.Blockers.Contains(CollectionBlocker.ClockUncertain))
        {
            state = CollectionValidationState.ClockUncertain;
        }
        else if (observed.Planning.Blockers.Contains(CollectionBlocker.Uncoordinated))
        {
            state = CollectionValidationState.OfflineLeaseUnavailable;
        }
        else if (observed.Planning.Blockers.Contains(CollectionBlocker.OpenExternalAuthority))
        {
            state = CollectionValidationState.ExternalAuthorityUnresolved;
        }
        else if (observed.Readiness != CollectionReadiness.Ready)
        {
            state = CollectionValidationState.IncompleteObservation;
        }
        else if (observed.Evaluation.Inventory?.Sha256 != plan.RetentionSha256)
        {
            state = CollectionValidationState.RetentionAuthorityChanged;
        }
        else if (observed.Graph.Generation?.Sha256 != plan.GraphSha256)
        {
            state = CollectionValidationState.ReferenceAuthorityChanged;
        }
        else if (CollectionPlan.CandidateDigest(observed.Planning, ct) != plan.CandidateSha256)
        {
            state = CollectionValidationState.NativePreconditionsChanged;
        }
        else
        {
            byte[] recomputed = (plan with { Effects = observed.Planning.Effects }).Encode();
            state = frame.AsSpan().SequenceEqual(recomputed)
                ? CollectionValidationState.Valid
                : CollectionValidationState.ClosureChanged;
        }

        return state;
    }

    private static async Task<Observation> ObserveAsync(WorkspaceCatalog catalog, CollectionObservationOptions options,
        CancellationToken ct)
    {
        Observation? coordinated = null;
        WorkspaceGraphInspectionResult inspected = await WorkspaceGraphInspection.InspectInventoryAsync(catalog,
            options.Scope.Workspaces,
            offline: true, options.Budget, ct, snapshot => coordinated = ObserveCoordinated(snapshot, options, ct));
        if (coordinated is not null)
        {
            return coordinated;
        }

        RetentionEvaluation assessment = RetentionPolicyEvaluator.Evaluate(inspected.Graph, inspected.Retention,
            TimeProvider.System.GetUtcNow(), ct: ct);
        CollectionPlanningResult blocked =
            CollectionPlanner.Analyze(inspected.Graph, assessment, options.Scope, [], options.MaxCandidates, ct);
        return new(inspected.Graph, assessment, blocked, CollectionReadiness.Incomplete, null);
    }

    private static Observation ObserveCoordinated(WorkspaceGraphInspectionResult snapshot,
        CollectionObservationOptions options, CancellationToken ct)
    {
        ResourceGraphResult graph = snapshot.Graph;
        RetentionEvaluation assessment =
            RetentionPolicyEvaluator.Evaluate(graph, snapshot.Retention, TimeProvider.System.GetUtcNow(), ct: ct);
        ImmutableArray<CollectionUnit>.Builder units = ImmutableArray.CreateBuilder<CollectionUnit>();
        string? nativeIssue = null;
        if (graph.Complete && assessment.Reachability.Complete && snapshot.Retention is not null &&
            graph.Scope is { } scope)
        {
            WorkspaceStorageDomain[] domains =
            [
                .. scope.Bindings.Select(static binding => binding.Domain)
                    .Where(domain =>
                        (options.Scope.Domain is null || domain.Id == options.Scope.Domain) &&
                        CollectionPlanner.Supports(domain))
                    .DistinctBy(static domain => domain.Id).OrderBy(static domain => domain.Id.Value)
            ];
            ILookup<StorageDomainId, ResourceIdentity> verified = graph.Resources
                .Where(static resource => resource.Kind is ResourceKind.Blob or ResourceKind.Document)
                .ToLookup(static resource => resource.Domain);
            try
            {
                foreach (WorkspaceStorageDomain domain in domains)
                {
                    units.AddRange(DocumentStore.ObserveCollectionUnits(domain, verified[domain.Id].ToHashSet(),
                        options.MaxCandidates - units.Count, ct));
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException
                                              or NotSupportedException or UnauthorizedAccessException
                                              or GraphLimitException)
            {
                units.Clear();
                nativeIssue = error.Message.ReplaceLineEndings(" ");
            }
        }

        CollectionPlanningResult planning =
            CollectionPlanner.Analyze(graph, assessment, options.Scope, units, options.MaxCandidates, ct);
        if (snapshot.Retention is null || nativeIssue is not null)
        {
            planning = planning with
            {
                Effects = [],
                Blockers = planning.Blockers.Add(CollectionBlocker.IncompleteCoverage),
                EstimatedBytes = 0
            };
        }

        CollectionReadiness readiness =
            planning.Blockers.IsEmpty ? CollectionReadiness.Ready : CollectionReadiness.Blocked;
        if (planning.Blockers.Contains(CollectionBlocker.IncompleteCoverage) ||
            planning.Blockers.Contains(CollectionBlocker.Uncoordinated))
        {
            readiness = CollectionReadiness.Incomplete;
        }

        return new(graph, assessment, planning, readiness, nativeIssue);
    }

    private static ImmutableArray<CollectionWorkspaceRevision> Revisions(GraphInspectionScope graph) =>
    [
        .. graph.Workspaces.OrderBy(static workspace => workspace.Id.Value).Select(static workspace =>
            new CollectionWorkspaceRevision(workspace.Id, workspace.Revision))
    ];

    private static async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        await using FileStream stream = new(WorkspaceStorageProbe.Canonical(path), FileMode.Open, FileAccess.Read,
            FileShare.Read);
        if (stream.Length is < 8 or > CollectionPlan.MaximumBytes)
        {
            throw new InvalidDataException("Collection plan exceeds the configured frame budget or is empty.");
        }

        byte[] bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    private sealed record Observation(
        ResourceGraphResult Graph,
        RetentionEvaluation Evaluation,
        CollectionPlanningResult Planning,
        CollectionReadiness Readiness,
        string? NativeIssue)
    {
        internal CollectionPlan ToPlan(CollectionObservationOptions options, CancellationToken ct)
        {
            GraphInspectionScope scope = Graph.Scope!;
            return new(scope.Catalog, options.Scope, Revisions(scope), Graph.Generation!.Sha256,
                Evaluation.Inventory!.Sha256,
                Evaluation.Generation!, Evaluation.EvaluatedUtc, CollectionPlan.CandidateDigest(Planning, ct),
                options.Budget,
                options.MaxCandidates, Planning.Effects, CollectionPlan.ObserveBindings(scope, options.Scope));
        }
    }
}

public sealed record CollectionObservationOptions(
    CollectionScope Scope,
    ResourceGraphOptions Budget,
    int MaxCandidates);

public enum CollectionReadiness
{
    Ready,
    Blocked,
    Incomplete
}

public enum CollectionValidationState
{
    Valid,
    ApprovalMismatch,
    WorkspaceRevisionChanged,
    DomainBindingChanged,
    OfflineLeaseUnavailable,
    ExternalAuthorityUnresolved,
    RetentionAuthorityChanged,
    ReferenceAuthorityChanged,
    NativePreconditionsChanged,
    ClosureChanged,
    IncompleteObservation,
    ClockUncertain
}

public sealed record CollectionDomainCapability(WorkspaceStorageDomain Domain, bool Supported);

public sealed record CollectionCapabilities(
    int SchemaVersion,
    string Capability,
    ImmutableArray<CollectionDomainCapability> Domains);

public sealed record CollectionStatistics(
    int Resources,
    int NativeUnits,
    int Eligible,
    int Blocked,
    int DescriptorEffects,
    long SharedBlobBytes,
    int Protected,
    int UnresolvedReferences,
    long EstimatedPhysicalBytes);

public sealed record CollectionInspection(
    int SchemaVersion,
    CollectionScope Scope,
    GraphObservationGeneration? Generation,
    CollectionReadiness Readiness,
    ImmutableArray<CollectionBlocker> Blockers,
    string? NativeIssue,
    ImmutableArray<ReferenceProviderCoverage> Coverage,
    ImmutableArray<GraphDiagnostic> Diagnostics,
    ImmutableArray<CollectionCandidate> Candidates,
    CollectionStatistics Statistics);

public sealed record CollectionPublication(
    int SchemaVersion,
    string Path,
    string? Sha256,
    CollectionReceipt? Receipt,
    CollectionReadiness Readiness,
    ImmutableArray<CollectionBlocker> Blockers,
    string? NativeIssue);

public sealed record CollectionReview(
    int SchemaVersion,
    string Sha256,
    string Capability,
    CollectionPlan Plan,
    CollectionReceipt? Approval);

public sealed record CollectionValidation(
    int SchemaVersion,
    string Sha256,
    CollectionValidationState State,
    GraphObservationGeneration? Generation,
    DateTimeOffset? EvaluatedUtc);