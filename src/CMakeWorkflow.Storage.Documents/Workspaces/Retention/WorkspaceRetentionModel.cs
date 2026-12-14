using System.Collections.Immutable;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public readonly record struct RetentionPolicyId(Guid Value);

public readonly record struct RetentionPolicyRevision(long Value);

public readonly record struct RetentionPinId(Guid Value);

public readonly record struct RetentionLeaseId(Guid Value);

public readonly record struct RetentionMutationId(Guid Value);

public enum RetentionFamily
{
    None,
    OperationEvidence,
    TerminalResult,
    Artifact,
    Profiling,
    Campaign,
    HistoricalMeasurement,
    Source,
    Environment,
    Pipeline,
    ActionCache,
    Tooling
}

public enum RetentionMode
{
    None,
    Indefinite,
    Duration,
    PinnedOnly,
    ActiveAndRecoverable,
    InheritDomain,
    Unmanaged
}

public sealed record RetentionRule(
    RetentionFamily Family,
    RetentionMode Mode,
    ResourceIdentity? Target = null,
    TimeSpan? Duration = null);

public sealed record RetentionScope(WorkspaceId Workspace, WorkspaceRevision ExpectedRevision);

public sealed record RetentionSubject(ResourceIdentity Resource, ResourceIdentity? ExecutionBinding = null);

public sealed record RetentionPolicyChange(
    RetentionScope Scope,
    RetentionMutationId Operation,
    RetentionPolicyId Policy,
    RetentionPolicyRevision ExpectedRevision,
    string Reason,
    ImmutableArray<RetentionRule> Rules);

public sealed record RetentionPolicyActivation(
    RetentionScope Scope,
    RetentionMutationId Operation,
    RetentionPolicyId Policy,
    RetentionPolicyRevision Revision,
    RetentionPolicyRevision ExpectedActiveRevision);

public sealed record RetentionPinRequest(
    RetentionScope Scope,
    RetentionMutationId Operation,
    RetentionPinId Pin,
    PrincipalId Owner,
    RetentionSubject Subject,
    string Reason);

public sealed record RetentionLeaseRequest(
    RetentionScope Scope,
    RetentionMutationId Operation,
    RetentionLeaseId Lease,
    PrincipalId Owner,
    RetentionSubject Subject,
    string Reason,
    TimeSpan Duration);

public sealed record RetentionHoldChange(
    RetentionScope Scope,
    RetentionMutationId Operation,
    PrincipalId Owner,
    long ExpectedRevision);

public enum RetentionMutationKind
{
    None,
    PublishPolicy,
    ActivatePolicy,
    AddPin,
    ReleasePin,
    AcquireLease,
    RenewLease,
    ReleaseLease
}

public enum RetentionObligationState
{
    None,
    EnforcementPending,
    Effective,
    Unresolved,
    ReleaseRequested,
    Released,
    Published,
    Activated
}

public enum RetentionExpiration
{
    None,
    Active,
    Elapsed,
    ClockUncertain
}

public sealed record RetentionEvidenceReference(string Sha256);

public sealed record RetentionMutationReceipt(
    RetentionMutationId Operation,
    WorkspaceId Workspace,
    RetentionMutationKind Kind,
    Guid SubjectId,
    RetentionObligationState State,
    long Revision,
    RetentionPolicyRevision ActiveRevision,
    RetentionEvidenceReference Intent,
    RetentionEvidenceReference Evidence,
    string Detail);

public sealed record RetentionPolicyVersion(
    WorkspaceId Workspace,
    RetentionPolicyId Id,
    RetentionPolicyRevision Revision,
    RetentionPolicyRevision ActiveRevision,
    ImmutableArray<RetentionRule> Rules,
    string Reason,
    RetentionMutationReceipt Publication,
    RetentionMutationReceipt? Activation);

public sealed record RetentionObligation(
    WorkspaceId Workspace,
    RetentionPinId? Pin,
    RetentionLeaseId? Lease,
    PrincipalId Owner,
    RetentionSubject Subject,
    string Reason,
    long Revision,
    RetentionObligationState State,
    DateTimeOffset Created,
    DateTimeOffset Observed,
    DateTimeOffset? Expires,
    RetentionMutationId Acquisition,
    RetentionMutationReceipt Mutation,
    string? NativeHoldName)
{
    public RetentionExpiration ExpirationAt(DateTimeOffset utc) => Expires is not { } expiration
        ?
        RetentionExpiration.None
        :
        utc < Observed
            ? RetentionExpiration.ClockUncertain
            : utc >= expiration
                ? RetentionExpiration.Elapsed
                : RetentionExpiration.Active;
}

public sealed record WorkspaceRetentionSnapshot(
    Guid Catalog,
    ImmutableArray<RetentionPolicyVersion> Policies,
    ImmutableArray<RetentionObligation> Pins,
    ImmutableArray<RetentionObligation> Leases,
    string EvidenceSha256,
    string Sha256);

internal sealed record RetentionIntent(
    Guid Catalog,
    RetentionScope Scope,
    RetentionMutationId Operation,
    RetentionMutationKind Kind,
    Guid Id,
    long ExpectedRevision,
    long ExpectedActive = 0,
    PrincipalId? Owner = null,
    RetentionSubject? Subject = null,
    string? Reason = null,
    TimeSpan? Duration = null,
    ImmutableArray<RetentionRule> Rules = default);

internal sealed record RetentionReceiptData(
    RetentionObligationState State,
    long Revision,
    long ActiveRevision,
    RetentionMutationId Acquisition,
    DateTimeOffset Created,
    DateTimeOffset Observed,
    DateTimeOffset? Expires,
    string Detail);