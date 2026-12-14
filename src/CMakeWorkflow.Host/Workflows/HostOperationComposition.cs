using CMakeWorkflow.Host.Execution;

namespace CMakeWorkflow.Host.Workflows;

// Composition boundary: each registered domain owns request semantics, executable
// behavior and checkpoint evidence. The coordinator still owns operation lifetimes.
/// <summary>Selects trusted execution-domain adapters without taking ownership of their lifetimes.</summary>
/// <remarks>
/// The coordinator owns scheduling and cancellation; each adapter owns request identity, executable behavior
/// and checkpoint interpretation. Unsupported domains fail before adapter dispatch.
/// </remarks>
internal static class HostOperationComposition
{
    /// <summary>Routes an already admitted recovery attempt to its domain executor.</summary>
    /// <remarks>
    /// Caller must have validated recovery admission; executor leases and permanent attempt claims still guard dispatch.
    /// </remarks>
    /// <param name="domain">Persisted domain: workflow or process.</param>
    /// <param name="workspace">Authorized Host workspace.</param>
    /// <param name="operationId">Accepted operation identity.</param>
    /// <param name="ct">Coordinator execution lifetime, independent of resume RPC cancellation.</param>
    /// <param name="buildParallelism">Optional Host-local cooperative CMake child parallelism.</param>
    /// <param name="diagnosticLogger">Optional borrowed CMake runner logger.</param>
    internal static Task<int> ResumeAsync(string domain, string workspace, string operationId,
        CancellationToken ct, int? buildParallelism = null,
        Microsoft.Extensions.Logging.ILogger? diagnosticLogger = null) => domain switch
        {
            "workflow" => DurableWorkflowExecutor.ExecuteResumedAsync(workspace, operationId, buildParallelism, ct,
                diagnosticLogger),
            "process" => DurableProcessWorkflowExecutor.ExecuteResumedAsync(workspace, operationId, ct),
            _ => throw new InvalidOperationException("resume_unsupported_for_execution_domain")
        };

    /// <summary>Routes a workspace-authorized request through domain-specific durable admission.</summary>
    /// <remarks>
    /// cmake preserves the public JSON request contract; process uses its own snapshot validator. A reference acknowledges
    /// acceptance only. No caller RPC token is passed into coordinator execution.
    /// </remarks>
    internal static Task<OperationReference> StartAsync(DurableExecutionCoordinator coordinator,
        string workspace, ExecutionStartRequest request, CancellationToken ct) => request.Domain switch
        {
            "cmake" => coordinator.StartWorkflowAsync(workspace, new WorkflowStartRequest(
                request.ClientRequestId, request.Manifest, request.ManifestSha256,
                request.Jobs, request.ResultsDirectory)
            {
                SourceSnapshotId = request.SourceSnapshotId,
                Only = request.Only,
                HistoryPolicy = request.HistoryPolicy
            }, ct),
            BinaryWorkflowSubmission.Domain => coordinator.StartBinaryAsync(workspace, request, ct),
            "process" when request.SourceSnapshotId is null && request.Only is null => Task.FromResult(
                coordinator.StartProcess(workspace, request)),
            "process" when request.SourceSnapshotId is not null => throw new InvalidOperationException(
                "source_snapshot_unsupported_for_process"),
            "process" => throw new InvalidOperationException("workflow_options_unsupported_for_process"),
            _ => throw new InvalidOperationException("unknown_execution_domain")
        };
}