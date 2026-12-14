using CMakeWorkflow.Contracts.Workspaces;

namespace CMakeWorkflow.Core.Authority;

// A server-owned authority, never selected by a client-supplied catalog path.
internal interface IWorkspaceAdministration
{
    Task<WorkspaceListView> ListAsync(WorkspaceListRequest request, CancellationToken ct);
    Task<WorkspaceStateView> InspectAsync(WorkspaceIdRequest request, CancellationToken ct);
    Task<WorkspaceCapabilityView> CapabilitiesAsync(WorkspaceIdRequest request, CancellationToken ct);
    Task<WorkspaceLifecyclePlanView> PlanArchiveAsync(WorkspaceArchivePlanRequest request, CancellationToken ct);
    Task<WorkspaceLifecyclePlanView> PlanTransitionAsync(WorkspaceTransitionPlanRequest request, CancellationToken ct);

    Task<WorkspaceArchiveVerificationView> VerifyArchiveAsync(WorkspaceArchiveVerifyRequest request,
        CancellationToken ct);

    Task<WorkspaceLifecycleReceiptView> ApplyAsync(WorkspaceLifecycleApplyRequest request, CancellationToken ct);
    Task<WorkspaceLifecycleReceiptView> ResumeRestoreAsync(WorkspaceRestoreResumeRequest request, CancellationToken ct);
    Task<WorkspaceLifecycleReceiptView> ReceiptAsync(WorkspaceOperationRequest request, CancellationToken ct);
}