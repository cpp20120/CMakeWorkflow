using CMakeWorkflow.Host.Execution;
using Microsoft.Extensions.Logging;

namespace CMakeWorkflow.Host.Workflows;

// This is an application admission adapter, not an extensible persisted
// domain format. Durable domain IDs remain existing ledger contracts.
internal interface IHostOperationDomain
{
    IReadOnlyList<string> AdmissionDomains { get; }
    string DurableDomain { get; }
    bool ResumeExclusive { get; }
    Task<OperationReference> StartAsync(DurableExecutionCoordinator coordinator, string workspace,
        ExecutionStartRequest request, CancellationToken ct);
    Task<int> ResumeAsync(string workspace, string operationId, int? buildParallelism, ILogger? diagnosticLogger,
        CancellationToken ct);
}

/// <summary>Immutable selection of trusted adapters before admission or recovery scheduling.</summary>
internal sealed class HostOperationComposition
{
    private readonly Dictionary<string, IHostOperationDomain> admission = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IHostOperationDomain> recovery = new(StringComparer.Ordinal);

    internal HostOperationComposition(IEnumerable<IHostOperationDomain> domains, HostWorkflowServices? workflowServices = null, ProcessLaunchCatalog? processLaunches = null)
    {
        ArgumentNullException.ThrowIfNull(domains);
        WorkflowServices = workflowServices ?? HostWorkflowServices.Default;
        ProcessLaunches = processLaunches ?? ProcessLaunchCatalog.Default;
        foreach (IHostOperationDomain adapter in domains)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            if (string.IsNullOrWhiteSpace(adapter.DurableDomain) ||
                !recovery.TryAdd(adapter.DurableDomain, adapter))
            {
                throw new ArgumentException("Durable operation domain IDs must be unique and nonempty.", nameof(domains));
            }

            foreach (string domain in adapter.AdmissionDomains)
            {
                if (string.IsNullOrWhiteSpace(domain) || !admission.TryAdd(domain, adapter))
                {
                    throw new ArgumentException("Operation admission IDs must be unique and nonempty.", nameof(domains));
                }
            }
        }
    }

    internal HostWorkflowServices WorkflowServices { get; }
    internal ProcessLaunchCatalog ProcessLaunches { get; }

    // Compatibility for direct callers of the pure Host runtime, rather than a second DI container.
    internal static HostOperationComposition CreateDefault() => new([new CMakeOperationDomain(), new ProcessOperationDomain()]);

    internal IHostOperationDomain ResolveRecovery(string domain) =>
        domain is not null && recovery.TryGetValue(domain, out IHostOperationDomain? adapter)
            ? adapter
            : throw new InvalidOperationException("resume_unsupported_for_execution_domain");

    internal Task<OperationReference> StartAsync(DurableExecutionCoordinator coordinator, string workspace,
        ExecutionStartRequest request, CancellationToken ct) =>
        request.Domain is { } domain && admission.TryGetValue(domain, out IHostOperationDomain? adapter)
            ? adapter.StartAsync(coordinator, workspace, request, ct)
            : throw new InvalidOperationException("unknown_execution_domain");
}

internal sealed class CMakeOperationDomain(HostWorkflowServices? workflowServices = null) : IHostOperationDomain
{
    public IReadOnlyList<string> AdmissionDomains { get; } = Array.AsReadOnly<string>(["cmake", BinaryWorkflowSubmission.Domain]);
    public string DurableDomain => "workflow";
    public bool ResumeExclusive => false;

    public Task<OperationReference> StartAsync(DurableExecutionCoordinator coordinator, string workspace,
        ExecutionStartRequest request, CancellationToken ct) => request.Domain == BinaryWorkflowSubmission.Domain
        ? coordinator.StartBinaryAsync(workspace, request, ct)
        : coordinator.StartWorkflowAsync(workspace, new WorkflowStartRequest(request.ClientRequestId,
            request.Manifest, request.ManifestSha256, request.Jobs, request.ResultsDirectory)
        {
            SourceSnapshotId = request.SourceSnapshotId,
            Only = request.Only,
            HistoryPolicy = request.HistoryPolicy
        }, ct);

    public Task<int> ResumeAsync(string workspace, string operationId, int? buildParallelism, ILogger? diagnosticLogger,
        CancellationToken ct) => DurableWorkflowExecutor.ExecuteResumedAsync(workspace, operationId,
            buildParallelism, ct, diagnosticLogger, workflowServices);
}

internal sealed class ProcessOperationDomain(ProcessLaunchCatalog? launchCatalog = null) : IHostOperationDomain
{
    public IReadOnlyList<string> AdmissionDomains { get; } = Array.AsReadOnly<string>(["process"]);
    public string DurableDomain => "process";
    public bool ResumeExclusive => true;

    public Task<OperationReference> StartAsync(DurableExecutionCoordinator coordinator, string workspace,
        ExecutionStartRequest request, CancellationToken ct) => request.SourceSnapshotId is not null
        ? throw new InvalidOperationException("source_snapshot_unsupported_for_process")
        : request.Only is not null
            ? throw new InvalidOperationException("workflow_options_unsupported_for_process")
            : Task.FromResult(coordinator.StartProcess(workspace, request));

    public Task<int> ResumeAsync(string workspace, string operationId, int? buildParallelism, ILogger? diagnosticLogger,
        CancellationToken ct) => DurableProcessWorkflowExecutor.ExecuteResumedAsync(workspace, operationId, ct, launchCatalog);
}
