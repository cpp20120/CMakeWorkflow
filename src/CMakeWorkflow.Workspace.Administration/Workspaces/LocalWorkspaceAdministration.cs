using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Developer.Workspaces;

/// <summary>Local typed administration over the original native Workspace authority.</summary>
/// <remarks>
/// Offline methods require the caller to stop independent and historical writers before use.
/// Cancellation is cooperative; retain the exact plan, digest and mutation UUID for recovery.
/// No method implicitly migrates a native execution epoch or retries a destructive mutation.
/// </remarks>
public sealed partial class LocalWorkspaceAdministration
{
    public LocalWorkspaceAdministration(string catalogDirectory) : this(new WorkspaceCatalog(catalogDirectory))
    {
    }

    public LocalWorkspaceAdministration(WorkspaceCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        Catalog = catalog;
    }

    /// <summary>Typed catalog operations, retention policy, pins, leases and receipts.</summary>
    public WorkspaceCatalog Catalog { get; }

    /// <summary>Probes the existing native storage schema and capabilities without registering it.</summary>
    public static WorkspaceStorageObservation ProbeStorageOffline(WorkspaceStorageKind kind, string path)
    {
        string location = WorkspaceStorageProbe.Canonical(path);
        (string schema, WorkspaceStorageCapabilities capabilities) = WorkspaceStorageProbe.Observe(kind, location);
        return new(kind, location, schema, capabilities);
    }

    public async Task<WorkspaceAdoptionPlanReview> PlanAdoptionOfflineAsync(WorkspaceId workspace, string deployment,
        string planPath, Guid operation, CancellationToken ct = default)
    {
        AdoptionReview reviewed =
            await WorkspaceAdoptionService.PlanAsync(Catalog, workspace, deployment, planPath, operation, ct);
        WorkspaceAdoptionPlan plan = reviewed.Plan;
        return new(plan.Operation, plan.Catalog, plan.Workspace, plan.ExpectedRevision, plan.Deployment, plan.LegacyId,
            plan.Epoch,
            reviewed.Path, reviewed.Sha256, plan.Fingerprint, reviewed.ExternalRoots,
            [
                .. plan.Bindings.Select(static binding => new WorkspaceAdoptionBindingView(binding.Id, binding.Domain,
                    binding.Kind,
                    binding.Location, binding.Schema, binding.Capabilities))
            ]);
    }

    public Task<WorkspaceMutationResult> ApplyAdoptionOfflineAsync(string planPath, string sha256,
        CancellationToken ct = default) =>
        WorkspaceAdoptionService.ApplyAsync(Catalog, planPath, sha256, ct);

    public async Task<ResourceGraphResult> InspectGraphAsync(WorkspaceId workspace, bool offline,
        ResourceGraphOptions? options = null, ResourceIdentity? root = null, CancellationToken ct = default) =>
        (await InspectGraphScopeAsync(workspace, offline, options, root, ct)).Graph;

    public async Task<WorkspaceInventoryObservation> ObserveInventoryAsync(ImmutableArray<WorkspaceId> workspaces,
        bool offline, ResourceGraphOptions? options = null, CancellationToken ct = default)
    {
        WorkspaceGraphInspectionResult result = await WorkspaceGraphInspection.InspectInventoryAsync(Catalog,
            workspaces,
            offline, options ?? new(), ct);
        return new(result.Graph, result.Retention);
    }

    public LifecycleCapabilities GetLifecycleCapabilities(WorkspaceId workspace) =>
        WorkspaceLifecycleService.Capabilities(Catalog, workspace);

    public Task<LifecyclePlanProjection> PlanArchiveOfflineAsync(WorkspaceId workspace, string archive, string plan,
        Guid operation, CancellationToken ct = default) =>
        WorkspaceLifecycleService.PlanArchiveAsync(Catalog, workspace, archive, plan, operation, ct);

    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification =
            "Keep the local administration facade consistent; reviewing a detached artifact does not require the catalog.")]
    public Task<LifecycleArchiveVerification> VerifyArchiveAsync(string archive, string sha256,
        CancellationToken ct = default) =>
        WorkspaceLifecycleService.VerifyAsync(archive, sha256, ct);

    public Task<LifecyclePlanProjection> PlanRestoreOfflineAsync(string archive, string sha256, string plan,
        Guid operation,
        CancellationToken ct = default) =>
        WorkspaceLifecycleService.PlanTransitionAsync(Catalog, WorkspaceLifecycleKind.Restore, archive, sha256, plan,
            operation, ct);

    public Task<LifecyclePlanProjection> PlanRetirementOfflineAsync(string archive, string sha256, string plan,
        Guid operation,
        CancellationToken ct = default) =>
        WorkspaceLifecycleService.PlanTransitionAsync(Catalog, WorkspaceLifecycleKind.Retirement, archive, sha256, plan,
            operation, ct);

    public Task<WorkspaceLifecycleReceipt> ApplyLifecycleOfflineAsync(WorkspaceLifecycleKind kind, string plan,
        string sha256,
        Guid operation, CancellationToken ct = default) =>
        WorkspaceLifecycleService.ApplyFileAsync(Catalog, kind, plan, sha256, operation, ct);

    public Task<WorkspaceLifecycleReceipt> ResumeRestoreOfflineAsync(Guid operation, CancellationToken ct = default) =>
        WorkspaceLifecycleService.ResumeAsync(Catalog, operation, ct);

    public CollectionCapabilities GetCollectionCapabilities(WorkspaceId workspace) =>
        new(1, CollectionPlanner.Capability,
        [
            .. Catalog.ListStorage(workspace).Select(static binding =>
                new CollectionDomainCapability(binding.Domain, CollectionPlanner.Supports(binding.Domain)))
        ]);

    public Task<CollectionInspection> InspectCollectionOfflineAsync(CollectionObservationOptions options,
        bool showCandidates = false,
        ResourceIdentity? focus = null, CancellationToken ct = default) =>
        WorkspaceCollectionService.InspectAsync(Catalog, RequireCollectionOptions(options), showCandidates, focus, ct);

    public Task<CollectionPublication> PlanCollectionOfflineAsync(CollectionObservationOptions options,
        string destination,
        Guid operation, CancellationToken ct = default) =>
        WorkspaceCollectionService.PlanAsync(Catalog, RequireCollectionOptions(options), destination, operation, ct);

    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification =
            "Keep the local administration facade consistent; reviewing a detached artifact does not require the catalog.")]
    public Task<CollectionReview> ShowCollectionAsync(string path, CancellationToken ct = default) =>
        WorkspaceCollectionService.ShowAsync(path, ct);

    public CollectionReview GetCollection(WorkspaceId workspace, string sha256) =>
        WorkspaceCollectionService.Status(Catalog, workspace, WorkspaceIdentity.RequireDigest(sha256));

    public Task<CollectionReceipt> ApproveCollectionAsync(string path, string sha256, Guid operation,
        PrincipalId principal,
        CancellationToken ct = default) =>
        WorkspaceCollectionService.ApproveAsync(Catalog, path, sha256, operation, principal, ct);

    public Task<CollectionValidation> VerifyCollectionOfflineAsync(string path, CancellationToken ct = default) =>
        WorkspaceCollectionService.VerifyAsync(Catalog, path, ct);

    public Task<CollectionExecutionOutcome> ApplyCollectionOfflineAsync(string path, string sha256,
        CollectionExecutionId operation,
        Guid? approval = null, CancellationToken ct = default) =>
        WorkspaceCollectionService.ApplyExecutionAsync(Catalog, path, sha256, operation, approval, ct);

    public Task<CollectionExecutionOutcome> ReconcileCollectionOfflineAsync(CollectionExecutionId operation,
        CancellationToken ct = default) =>
        WorkspaceCollectionService.ResumeExecutionAsync(Catalog, operation, "reconcile", ct);

    public Task<CollectionExecutionOutcome> ResumeCollectionOfflineAsync(CollectionExecutionId operation,
        CancellationToken ct = default) =>
        WorkspaceCollectionService.ResumeExecutionAsync(Catalog, operation, "resume", ct);

    public Task<CollectionExecutionOutcome> AbandonCollectionOfflineAsync(CollectionExecutionId operation,
        CancellationToken ct = default) =>
        WorkspaceCollectionService.ResumeExecutionAsync(Catalog, operation, "abandon", ct);

    private static CollectionObservationOptions RequireCollectionOptions(CollectionObservationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.MaxCandidates is >= 1 and <= CollectionPlan.MaximumCandidates
            ? options
            : throw new ArgumentOutOfRangeException(nameof(options));
    }
}

public sealed record WorkspaceStorageObservation(WorkspaceStorageKind Kind, string Location, string Schema,
    WorkspaceStorageCapabilities Capabilities);

public sealed record WorkspaceInventoryObservation(ResourceGraphResult Graph, WorkspaceRetentionSnapshot? Retention);

public sealed record WorkspaceAdoptionBindingView(
    StorageBindingId Id,
    StorageDomainId Domain,
    WorkspaceStorageKind Kind,
    string Location,
    string Schema,
    WorkspaceStorageCapabilities Capabilities);

public sealed record WorkspaceAdoptionPlanReview(
    Guid Operation,
    Guid Catalog,
    WorkspaceId Workspace,
    WorkspaceRevision ExpectedRevision,
    string Deployment,
    string LegacyExecutionId,
    int LedgerEpoch,
    string Path,
    string Sha256,
    string InventorySha256,
    ImmutableArray<string> ExternalRoots,
    ImmutableArray<WorkspaceAdoptionBindingView> Bindings);