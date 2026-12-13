using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Workspaces;

public sealed record WorkspaceListRequest;

public sealed record WorkspaceIdRequest(Guid Workspace);

public sealed record WorkspaceOperationRequest(Guid Operation);

public sealed record WorkspaceDescriptorView(Guid Id, Guid Tenant, Guid Owner, string Name, long Revision);

public sealed record WorkspaceStorageView(
    Guid Binding,
    Guid Domain,
    string Kind,
    string Location,
    string Schema,
    string Capabilities,
    string Mode,
    Guid Tenant,
    Guid Authority,
    string? ShareContract);

public sealed record WorkspaceListView(ImmutableArray<WorkspaceDescriptorView> Workspaces);

public sealed record WorkspaceStateView(
    WorkspaceDescriptorView Workspace,
    string State,
    Guid? PendingOperation,
    string? RetirementArchiveSha256,
    ImmutableArray<WorkspaceStorageView> Storage);

public sealed record WorkspaceDomainCapabilityView(
    Guid Domain,
    string Kind,
    string ArchiveCapability,
    bool CollectionSupported);

public sealed record WorkspaceCapabilityView(
    Guid Workspace,
    string? Deployment,
    ImmutableArray<WorkspaceDomainCapabilityView> Domains);

public enum WorkspaceLifecycleAction
{
    None,
    Archive,
    Restore,
    Retirement
}

public sealed record WorkspaceArchivePlanRequest(
    Guid Workspace,
    string ArchiveName,
    string PlanName,
    Guid Operation,
    bool OfflineConfirmed);

public sealed record WorkspaceTransitionPlanRequest(
    WorkspaceLifecycleAction Kind,
    string ArchiveName,
    string ArchiveSha256,
    string PlanName,
    Guid Operation,
    bool OfflineConfirmed);

public sealed record WorkspaceArchiveVerifyRequest(string ArchiveName, string ArchiveSha256);

public sealed record WorkspaceLifecycleApplyRequest(
    WorkspaceLifecycleAction Kind,
    string PlanName,
    string PlanSha256,
    Guid Operation,
    bool OfflineConfirmed);

public sealed record WorkspaceRestoreResumeRequest(Guid Operation, bool OfflineConfirmed);

public sealed record WorkspaceLifecyclePlanView(
    WorkspaceLifecycleAction Kind,
    Guid Operation,
    Guid Workspace,
    long Revision,
    string PlanName,
    string Sha256,
    string ArchiveName,
    ImmutableArray<WorkspaceStorageView> Bindings,
    ImmutableArray<string> VacantDestinations);

public sealed record WorkspaceLifecycleReceiptView(
    Guid Operation,
    Guid Workspace,
    WorkspaceLifecycleAction Kind,
    string PlanSha256,
    long Revision,
    string State,
    string ReceiptSha256);

public sealed record WorkspaceArchiveVerificationView(
    Guid Archive,
    Guid Workspace,
    long Revision,
    string Sha256,
    string Runtime,
    bool MatchingRuntime,
    int Roots,
    long Bytes);