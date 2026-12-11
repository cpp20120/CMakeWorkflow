using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Node.Tooling;
using System.Text.Json;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Sessions;

public sealed partial class DoctorSession
{
    public Task<NodeProjectInspection> InspectNodeProjectsAsync(NodeProjectQuery request,
        CancellationToken cancellationToken) => ReadAsync(request, async (paths, ct) =>
    {
        _ = paths.Database(WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory));
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        return await NodeHostInspection.InspectAsync(Guid.Parse(store.WorkspaceId), paths.WorkspaceDirectory, request, ct);
    }, cancellationToken);

    public Task<JsonElement> ExecutionReportAsync(OperationGetRequest request,
        CancellationToken cancellationToken) =>
        ReadAsync(request, (paths, ct) => ProcessOperationReportReader.ReadAsync(paths,
            request.OperationId, ct), cancellationToken);
}
