using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace CMakeWorkflow.Host.Transport;

// Stable application event IDs; events describe observations, not durable execution evidence.
internal static partial class HostRuntimeLog
{
    private static readonly Func<ILogger, string, string, string, IDisposable?> Scope =
        LoggerMessage.DefineScope<string, string, string>(
            "WorkspaceId={WorkspaceId} OperationId={OperationId} Domain={Domain}");

    internal static IDisposable?
        BeginOperation(ILogger logger, string workspaceId, string operationId, string domain) =>
        Scope(logger, workspaceId, operationId, domain);

    [LoggerMessage(EventId = 1010, Level = LogLevel.Information, Message = "RPC listener starting at {Endpoint}")]
    internal static partial void ListenerStarting(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 1011, Level = LogLevel.Information, Message = "RPC listener bound at {Endpoint}")]
    internal static partial void ListenerBound(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 1012, Level = LogLevel.Debug,
        Message = "RPC connection {ConnectionId} ended with an error")]
    internal static partial void ConnectionEnded(ILogger logger, long connectionId, Exception exception);

    [LoggerMessage(EventId = 1013, Level = LogLevel.Warning, Message = "RPC session {ConnectionId} failed")]
    internal static partial void SessionFailed(ILogger logger, long connectionId, Exception exception);

    [LoggerMessage(EventId = 1014, Level = LogLevel.Information, Message = "RPC Host drained at {Endpoint}")]
    internal static partial void HostDrained(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 1015, Level = LogLevel.Debug, Message = "RPC connection {ConnectionId} accepted")]
    internal static partial void ConnectionAccepted(ILogger logger, long connectionId);

    [LoggerMessage(EventId = 1016, Level = LogLevel.Debug, Message = "Private stdio Host channel opened")]
    internal static partial void StdioOpened(ILogger logger);

    [LoggerMessage(EventId = 1017, Level = LogLevel.Debug, Message = "Private stdio Host drained")]
    internal static partial void StdioDrained(ILogger logger);

    [LoggerMessage(EventId = 1100, Level = LogLevel.Debug,
        Message = "Requesting {Permits} permits for operation {OperationId} in workspace {WorkspaceId} ({Domain})")]
    internal static partial void ReservationRequested(ILogger logger, int permits, string operationId,
        string workspaceId, string domain);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Debug,
        Message = "Operation {OperationId} in workspace {WorkspaceId} already scheduled")]
    internal static partial void Duplicate(ILogger logger, string operationId, string workspaceId);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning,
        Message = "Resource queue refused operation {OperationId} in workspace {WorkspaceId} ({Permits} permits)")]
    internal static partial void QueueRefused(ILogger logger, string operationId, string workspaceId, int permits);

    [LoggerMessage(EventId = 1103, Level = LogLevel.Information,
        Message =
            "Entering executor for operation {OperationId} in workspace {WorkspaceId} ({Domain}, {Permits} permits)")]
    internal static partial void Executing(ILogger logger, string operationId, string workspaceId, string domain,
        int permits);

    [LoggerMessage(EventId = 1104, Level = LogLevel.Debug,
        Message = "Executor returned for operation {OperationId} in workspace {WorkspaceId}")]
    internal static partial void ExecutorReturned(ILogger logger, string operationId, string workspaceId);

    [LoggerMessage(EventId = 1105, Level = LogLevel.Information,
        Message = "Execution task canceled for operation {OperationId} in workspace {WorkspaceId}")]
    internal static partial void ExecutionCanceled(ILogger logger, string operationId, string workspaceId);

    [LoggerMessage(EventId = 1106, Level = LogLevel.Error,
        Message = "Execution task failed for operation {OperationId} in workspace {WorkspaceId}")]
    internal static partial void ExecutionFailed(ILogger logger, string operationId, string workspaceId,
        Exception exception);

    [LoggerMessage(EventId = 1107, Level = LogLevel.Warning, Message = "History recovery deferred ({ErrorType})")]
    internal static partial void HistoryDeferred(ILogger logger, string errorType);

    internal static void PhaseTiming(ILogger logger, string operationId, string phase, long started,
        long? finished = null)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            double elapsed = Stopwatch.GetElapsedTime(started, finished ?? Stopwatch.GetTimestamp()).TotalMilliseconds;
            WritePhaseTiming(logger, operationId, phase, elapsed);
        }
    }

    [LoggerMessage(EventId = 1108, EventName = nameof(PhaseTiming), Level = LogLevel.Debug, SkipEnabledCheck = true,
        Message = "Operation {OperationId} phase {Phase}: {ElapsedMilliseconds} ms")]
    private static partial void WritePhaseTiming(ILogger logger, string operationId, string phase,
        double elapsedMilliseconds);
}