using CMakeWorkflow.Contracts.Workspaces;

namespace CMakeWorkflow.Client.Workspaces;

/// <summary>Explicitly enabled Host-local Workspace administration. Mutations never retry automatically.</summary>
public sealed class WorkspaceService
{
    private readonly CMakeWorkflowClient client;

    internal WorkspaceService(CMakeWorkflowClient client)
    {
        this.client = client;
    }

    public Task<WorkspaceListView> ListAsync(CancellationToken ct = default)
    {
        client.RequireCapability("workspace/list");
        return client.Proxy.WorkspaceListAsync(new(), ct);
    }

    public Task<WorkspaceStateView> InspectAsync(WorkspaceIdRequest request, CancellationToken ct = default)
    {
        client.RequireCapability("workspace/inspect");
        return client.Proxy.WorkspaceInspectAsync(request, ct);
    }

    public Task<WorkspaceCapabilityView> CapabilitiesAsync(WorkspaceIdRequest request, CancellationToken ct = default)
    {
        client.RequireCapability("workspace/capabilities");
        return client.Proxy.WorkspaceCapabilitiesAsync(request, ct);
    }

    public Task<WorkspaceLifecyclePlanView> PlanArchiveAsync(WorkspaceArchivePlanRequest request,
        CancellationToken ct = default)
    {
        client.RequireCapability("workspace/archive/plan");
        return client.Proxy.WorkspacePlanArchiveAsync(request, ct);
    }

    public Task<WorkspaceLifecyclePlanView> PlanTransitionAsync(WorkspaceTransitionPlanRequest request,
        CancellationToken ct = default)
    {
        client.RequireCapability("workspace/lifecycle/plan");
        return client.Proxy.WorkspacePlanTransitionAsync(request, ct);
    }

    public Task<WorkspaceArchiveVerificationView> VerifyArchiveAsync(WorkspaceArchiveVerifyRequest request,
        CancellationToken ct = default)
    {
        client.RequireCapability("workspace/archive/verify");
        return client.Proxy.WorkspaceVerifyArchiveAsync(request, ct);
    }

    public Task<WorkspaceLifecycleReceiptView> ApplyAsync(WorkspaceLifecycleApplyRequest request,
        CancellationToken ct = default)
    {
        client.RequireCapability("workspace/lifecycle/apply");
        return client.Proxy.WorkspaceApplyAsync(request, ct);
    }

    public Task<WorkspaceLifecycleReceiptView> ResumeRestoreAsync(WorkspaceRestoreResumeRequest request,
        CancellationToken ct = default)
    {
        client.RequireCapability("workspace/restore/resume");
        return client.Proxy.WorkspaceResumeRestoreAsync(request, ct);
    }

    public Task<WorkspaceLifecycleReceiptView> ReceiptAsync(WorkspaceOperationRequest request,
        CancellationToken ct = default)
    {
        client.RequireCapability("workspace/lifecycle/receipt");
        return client.Proxy.WorkspaceReceiptAsync(request, ct);
    }
}