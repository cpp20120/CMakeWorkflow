namespace CMakeWorkflow.Contracts.Workflows;

public enum CampaignRecoveryState
{
    Admitted,
    UnknownExternalOutcome,
    CommittedOutcome,
    PartialDomainEvidence,
    PublishedResult,
    Terminal,
    InvalidEvidence
}

public enum CampaignRecoveryAction
{
    VerifyAndContinue,
    PreserveForReconciliation,
    PublishCompletion,
    RestoreProjection,
    RepairEvidence
}

/// <summary>Explicit selection of one existing trial in its original run directory.</summary>
public sealed record CampaignRecoveryRequest(string RunDirectory, string TrialId);

/// <summary>Recovery disposition derived from retained campaign authority.</summary>
public sealed record CampaignRecoveryStatus(
    string TrialId,
    string? Campaign,
    CampaignRecoveryState State,
    CampaignRecoveryAction Action,
    string? Operation,
    IReadOnlyList<string> Evidence,
    string? Reason,
    string? TerminalStatus = null);