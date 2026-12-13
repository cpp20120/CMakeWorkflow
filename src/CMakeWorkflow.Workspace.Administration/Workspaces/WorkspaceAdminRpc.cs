using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Contracts.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Developer.Workspaces;

// Trusted Host administration of a single configured catalog. All artifact names
// are direct children of an independently configured directory.
internal sealed class WorkspaceAdminRpc(WorkspaceCatalog catalog, string artifactRoot) : IWorkspaceAdministration
{
    internal static WorkspaceAdminRpc? FromEnvironment()
    {
        string? directory = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_HOST_WORKSPACE_ADMIN_CATALOG");
        string? artifacts = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_HOST_WORKSPACE_ADMIN_ARTIFACT_ROOT");
        if (directory is null && artifacts is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(artifacts) ||
            !Path.IsPathFullyQualified(directory) || !Path.IsPathFullyQualified(artifacts))
        {
            throw new ArgumentException("Workspace administration requires two absolute configured directories.");
        }

        WorkspaceCatalog authority = new(directory);
        string root = WorkspaceStorageProbe.Canonical(artifacts);
        if (!File.Exists(Path.Combine(authority.DirectoryPath, "workspace.sqlite")) || !Directory.Exists(root))
        {
            throw new DirectoryNotFoundException(
                "Workspace administration requires an existing catalog and artifact directory.");
        }

        authority.RequireLifecycleExternalPath(root);
        return new(authority, root);
    }

    private string Artifact(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || name is "." or ".." ||
            name.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ||
            name.EndsWith('.'))
        {
            throw new ArgumentException("An artifact name must be a single safe filename.");
        }

        string path = WorkspaceStorageProbe.Canonical(Path.Combine(artifactRoot, name));
        catalog.RequireLifecycleExternalPath(path);
        return path;
    }

    private void CheckArchivePath(string path)
    {
        string canonical = WorkspaceStorageProbe.Canonical(path);
        if (!string.Equals(canonical, Artifact(Path.GetFileName(canonical)), StringComparison.Ordinal))
        {
            throw new ArgumentException("The reviewed archive is outside the configured artifact directory.");
        }
    }

    private static void RequireOffline(bool confirmed)
    {
        if (!confirmed)
        {
            throw new ArgumentException(
                "Explicit offline confirmation is required; stop independent and historical writers first.");
        }
    }

    private static WorkspaceLifecycleKind Kind(WorkspaceLifecycleAction action) => action switch
    {
        WorkspaceLifecycleAction.None => throw new ArgumentOutOfRangeException(nameof(action)),
        WorkspaceLifecycleAction.Archive => WorkspaceLifecycleKind.Archive,
        WorkspaceLifecycleAction.Restore => WorkspaceLifecycleKind.Restore,
        WorkspaceLifecycleAction.Retirement => WorkspaceLifecycleKind.Retirement,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static WorkspaceDescriptorView Describe(WorkspaceDescriptor descriptor) =>
        new(descriptor.Id.Value, descriptor.Tenant.Value, descriptor.Owner.Value, descriptor.Name,
            descriptor.Revision.Value);

    private static WorkspaceStorageView DescribeStorage(WorkspaceStorageBinding binding) =>
        new(binding.Id.Value, binding.Domain.Id.Value, binding.Domain.Kind.ToString(), binding.Domain.Location,
            binding.Domain.Schema,
            binding.Domain.Capabilities.ToString(), binding.Domain.Mode.ToString(), binding.Domain.Tenant.Value,
            binding.Domain.Authority.Value, binding.Domain.ShareContract);

    private static WorkspaceLifecyclePlanView DescribePlan(LifecyclePlanProjection plan) =>
        new((WorkspaceLifecycleAction)plan.Kind, plan.Operation, plan.Workspace.Value, plan.Revision.Value,
            Path.GetFileName(plan.Path), plan.Sha256, Path.GetFileName(plan.Archive),
            [.. plan.Bindings.Select(DescribeStorage)], plan.VacantDestinations);

    private static WorkspaceLifecycleReceiptView DescribeReceipt(WorkspaceLifecycleReceipt receipt) =>
        new(receipt.Operation, receipt.Workspace.Value, (WorkspaceLifecycleAction)receipt.Kind, receipt.PlanSha256,
            receipt.Revision.Value, receipt.State.ToString(), receipt.ReceiptSha256);

    public Task<WorkspaceListView> ListAsync(WorkspaceListRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new WorkspaceListView([.. catalog.List().Select(Describe)]));
    }

    public Task<WorkspaceStateView> InspectAsync(WorkspaceIdRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        WorkspaceId id = new(request.Workspace);
        WorkspaceLifecycleStatus status = catalog.InspectLifecycle(id);
        return Task.FromResult(new WorkspaceStateView(Describe(status.Workspace), status.State.ToString(),
            status.PendingOperation,
            status.RetirementArchiveSha256, [.. catalog.ListStorage(id).Select(DescribeStorage)]));
    }

    public Task<WorkspaceCapabilityView> CapabilitiesAsync(WorkspaceIdRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        LifecycleCapabilities capabilities = WorkspaceLifecycleService.Capabilities(catalog, new(request.Workspace));
        return Task.FromResult(new WorkspaceCapabilityView(capabilities.Workspace.Id.Value, capabilities.Deployment,
        [
            .. capabilities.Domains.Select(static d => new WorkspaceDomainCapabilityView(d.Domain.Id.Value,
                d.Domain.Kind.ToString(),
                d.ArchiveCapability, CollectionPlanner.Supports(d.Domain)))
        ]));
    }

    public async Task<WorkspaceLifecyclePlanView> PlanArchiveAsync(WorkspaceArchivePlanRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireOffline(request.OfflineConfirmed);
        return DescribePlan(await WorkspaceLifecycleService.PlanArchiveAsync(catalog, new(request.Workspace),
            Artifact(request.ArchiveName),
            Artifact(request.PlanName), request.Operation, ct));
    }

    public async Task<WorkspaceLifecyclePlanView> PlanTransitionAsync(WorkspaceTransitionPlanRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireOffline(request.OfflineConfirmed);
        return request.Kind is not (WorkspaceLifecycleAction.Restore or WorkspaceLifecycleAction.Retirement)
            ? throw new ArgumentException("Expected restore or retirement.")
            : DescribePlan(await WorkspaceLifecycleService.PlanTransitionAsync(catalog, Kind(request.Kind),
                Artifact(request.ArchiveName),
                request.ArchiveSha256, Artifact(request.PlanName), request.Operation, ct));
    }

    public async Task<WorkspaceArchiveVerificationView> VerifyArchiveAsync(WorkspaceArchiveVerifyRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        LifecycleArchiveVerification result =
            await WorkspaceLifecycleService.VerifyAsync(Artifact(request.ArchiveName), request.ArchiveSha256, ct);
        return new(result.Archive, result.Workspace.Value, result.Revision.Value, result.Sha256, result.Runtime,
            result.MatchingRuntime, result.Roots, result.Bytes);
    }

    public async Task<WorkspaceLifecycleReceiptView> ApplyAsync(WorkspaceLifecycleApplyRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireOffline(request.OfflineConfirmed);
        byte[] frame =
            await WorkspaceLifecycleService.ReadFrameAsync(Artifact(request.PlanName), request.PlanSha256, ct);
        CheckArchivePath(WorkspaceLifecyclePlan.Decode(frame).Archive);
        return DescribeReceipt(
            await WorkspaceLifecycleService.ApplyAsync(catalog, Kind(request.Kind), frame, request.Operation, ct));
    }

    public async Task<WorkspaceLifecycleReceiptView> ResumeRestoreAsync(WorkspaceRestoreResumeRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireOffline(request.OfflineConfirmed);
        ct.ThrowIfCancellationRequested();
        WorkspaceLifecycleRecord record = catalog.ReadLifecycleOperation(request.Operation, recover: true) ??
                                          throw new KeyNotFoundException("Workspace restore is not admitted.");
        CheckArchivePath(WorkspaceLifecyclePlan.Decode(record.Frame).Archive);
        return DescribeReceipt(await WorkspaceLifecycleService.ApplyAsync(catalog, WorkspaceLifecycleKind.Restore,
            record.Frame, request.Operation, ct));
    }

    public Task<WorkspaceLifecycleReceiptView> ReceiptAsync(WorkspaceOperationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(DescribeReceipt(catalog.InspectLifecycleReceipt(request.Operation)));
    }
}