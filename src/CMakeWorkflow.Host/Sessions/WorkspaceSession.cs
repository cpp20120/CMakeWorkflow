using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Contracts.Workspaces;

namespace CMakeWorkflow.Host.Sessions;

public sealed partial class DoctorSession
{
    internal IWorkspaceAdministration? WorkspaceAdministration { get; init; }

    private static readonly string[] WorkspaceCapabilities =
    [
        "workspace/list", "workspace/inspect", "workspace/capabilities", "workspace/archive/plan",
        "workspace/lifecycle/plan", "workspace/archive/verify", "workspace/lifecycle/apply", "workspace/restore/resume",
        "workspace/lifecycle/receipt"
    ];

    private IWorkspaceAdministration RequireWorkspaceAdministration() => WorkspaceAdministration ??
                                                                         throw new ApplicationRefusal(
                                                                             "unsupported_capability",
                                                                             "Workspace administration is not enabled on this Host.");

    public Task<WorkspaceListView> WorkspaceListAsync(WorkspaceListRequest request, CancellationToken ct) =>
        ApplicationCallAsync(request, (_, token) => RequireWorkspaceAdministration().ListAsync(request, token), ct);

    public Task<WorkspaceStateView> WorkspaceInspectAsync(WorkspaceIdRequest request, CancellationToken ct) =>
        ApplicationCallAsync(request, (_, token) => RequireWorkspaceAdministration().InspectAsync(request, token), ct);

    public Task<WorkspaceCapabilityView> WorkspaceCapabilitiesAsync(WorkspaceIdRequest request, CancellationToken ct) =>
        ApplicationCallAsync(request, (_, token) => RequireWorkspaceAdministration().CapabilitiesAsync(request, token),
            ct);

    public Task<WorkspaceLifecyclePlanView> WorkspacePlanArchiveAsync(WorkspaceArchivePlanRequest request,
        CancellationToken ct) =>
        ApplicationCallAsync(request, (_, token) => RequireWorkspaceAdministration().PlanArchiveAsync(request, token),
            ct);

    public Task<WorkspaceLifecyclePlanView> WorkspacePlanTransitionAsync(WorkspaceTransitionPlanRequest request,
        CancellationToken ct) =>
        ApplicationCallAsync(request,
            (_, token) => RequireWorkspaceAdministration().PlanTransitionAsync(request, token), ct);

    public Task<WorkspaceArchiveVerificationView> WorkspaceVerifyArchiveAsync(WorkspaceArchiveVerifyRequest request,
        CancellationToken ct) =>
        ApplicationCallAsync(request, (_, token) => RequireWorkspaceAdministration().VerifyArchiveAsync(request, token),
            ct);

    public Task<WorkspaceLifecycleReceiptView> WorkspaceApplyAsync(WorkspaceLifecycleApplyRequest request,
        CancellationToken ct) =>
        ApplicationCallAsync(request, (_, token) => RequireWorkspaceAdministration().ApplyAsync(request, token), ct);

    public Task<WorkspaceLifecycleReceiptView> WorkspaceResumeRestoreAsync(WorkspaceRestoreResumeRequest request,
        CancellationToken ct) =>
        ApplicationCallAsync(request, (_, token) => RequireWorkspaceAdministration().ResumeRestoreAsync(request, token),
            ct);

    public Task<WorkspaceLifecycleReceiptView> WorkspaceReceiptAsync(WorkspaceOperationRequest request,
        CancellationToken ct) =>
        ApplicationCallAsync(request, (_, token) => RequireWorkspaceAdministration().ReceiptAsync(request, token), ct);
}