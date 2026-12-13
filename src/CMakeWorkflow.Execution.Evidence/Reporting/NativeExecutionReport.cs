namespace CMakeWorkflow.CMake.Reporting;

/// <summary>Terminal runner evidence bound to the immutable admission and authorized plan.</summary>
public sealed record NativeExecutionReport(
    string WorkspaceId,
    string OperationId,
    string RequestDigest,
    string WorkflowDocumentId,
    string PlanDocumentId,
    string DispatchIdentity,
    string RunDirectory,
    int ExitCode,
    WorkflowReport Report,
    DateTimeOffset? OperatorCancellationRequestedAt = null);