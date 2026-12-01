namespace CMakeWorkflow.Host.Workflows;

public sealed record RecoveryInspectionView(
    string OperationId,
    string AcceptanceState,
    string? TerminalState,
    bool CancellationRequested,
    string? RunDirectory,
    string? CheckpointSha256,
    string? Decision,
    long Revision,
    string? Note)
{
    public string? DispatchReceiptSha256 { get; init; }
}
