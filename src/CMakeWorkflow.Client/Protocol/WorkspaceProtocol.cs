using CMakeWorkflow.Contracts.Workspaces;
using StreamJsonRpc;

namespace CMakeWorkflow.Client.Protocol;

internal partial interface IClientRpc
{
    [JsonRpcMethod("workspace/list")]
    Task<WorkspaceListView> WorkspaceListAsync(WorkspaceListRequest request, CancellationToken ct);

    [JsonRpcMethod("workspace/inspect")]
    Task<WorkspaceStateView> WorkspaceInspectAsync(WorkspaceIdRequest request, CancellationToken ct);

    [JsonRpcMethod("workspace/capabilities")]
    Task<WorkspaceCapabilityView> WorkspaceCapabilitiesAsync(WorkspaceIdRequest request, CancellationToken ct);

    [JsonRpcMethod("workspace/archive/plan")]
    Task<WorkspaceLifecyclePlanView> WorkspacePlanArchiveAsync(WorkspaceArchivePlanRequest request,
        CancellationToken ct);

    [JsonRpcMethod("workspace/lifecycle/plan")]
    Task<WorkspaceLifecyclePlanView> WorkspacePlanTransitionAsync(WorkspaceTransitionPlanRequest request,
        CancellationToken ct);

    [JsonRpcMethod("workspace/archive/verify")]
    Task<WorkspaceArchiveVerificationView> WorkspaceVerifyArchiveAsync(WorkspaceArchiveVerifyRequest request,
        CancellationToken ct);

    [JsonRpcMethod("workspace/lifecycle/apply")]
    Task<WorkspaceLifecycleReceiptView> WorkspaceApplyAsync(WorkspaceLifecycleApplyRequest request,
        CancellationToken ct);

    [JsonRpcMethod("workspace/restore/resume")]
    Task<WorkspaceLifecycleReceiptView> WorkspaceResumeRestoreAsync(WorkspaceRestoreResumeRequest request,
        CancellationToken ct);

    [JsonRpcMethod("workspace/lifecycle/receipt")]
    Task<WorkspaceLifecycleReceiptView> WorkspaceReceiptAsync(WorkspaceOperationRequest request, CancellationToken ct);
}