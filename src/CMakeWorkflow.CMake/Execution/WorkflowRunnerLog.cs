using Microsoft.Extensions.Logging;

namespace CMakeWorkflow.CMake.Execution;

internal static partial class WorkflowRunnerLog
{
    [LoggerMessage(EventId = 1200, Level = LogLevel.Warning, Message = "Workflow recovery refused: {Reason}")]
    internal static partial void RecoveryRefused(ILogger logger, string? reason);

    [LoggerMessage(EventId = 1201, Level = LogLevel.Warning, Message = "Environment provenance unavailable: {Reason}")]
    internal static partial void ProvenanceUnavailable(ILogger logger, string reason);

    [LoggerMessage(EventId = 1202, Level = LogLevel.Information, Message = "Starting node {NodeId}")]
    internal static partial void NodeStarting(ILogger logger, string nodeId);

    [LoggerMessage(EventId = 1203, Message = "Node {NodeId}: {Status}; {Error}")]
    internal static partial void NodeFinished(ILogger logger, LogLevel level, string nodeId, string status,
        string? error);

    [LoggerMessage(EventId = 1204, Level = LogLevel.Error, Message = "Workflow infrastructure failed")]
    internal static partial void InfrastructureFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1205, Level = LogLevel.Debug,
        Message =
            "Runner persistence: {CheckpointCount} checkpoints in {CheckpointMilliseconds} ms; {EventCount} event publications in {EventMilliseconds} ms")]
    internal static partial void PersistenceTiming(ILogger logger, int checkpointCount, double checkpointMilliseconds,
        int eventCount, double eventMilliseconds);
}