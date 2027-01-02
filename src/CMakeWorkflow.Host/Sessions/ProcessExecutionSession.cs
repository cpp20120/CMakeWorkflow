using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Node.Tooling;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.DotNet.Tooling;
using System.Text.Json;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Sessions;

public sealed partial class DoctorSession
{
    internal HostEcosystemServices? EcosystemServices { get; init; }
    private HostEcosystemServices ProjectServices => EcosystemServices ?? HostEcosystemServices.Default;

    public Task<DotNetProjectInspection> InspectDotNetProjectsAsync(DotNetProjectQuery request,
        CancellationToken cancellationToken) => ReadAsync(request, async (paths, ct) =>
    {
        _ = paths.Database(WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory));
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        EcosystemWorkspace workspace = new(Guid.Parse(store.WorkspaceId), paths.WorkspaceDirectory);
        string? executable = null;
        IReadOnlyDictionary<string, string>? environment = null;
        if (request.AuthorizeEvaluation)
        {
            // Match the Host's existing durable execution capability boundary. A read-only/session-only
            // Host may still provide static inventory, but it cannot execute project imports or targets.
            if (durableExecutions is null)
            {
                throw new InvalidOperationException("durable_execution_unavailable");
            }

            if (string.IsNullOrWhiteSpace(request.ToolchainLock))
            {
                throw new ArgumentException("Authorized MSBuild evaluation requires an explicit toolchain lock.",
                    nameof(request));
            }

            DotNetToolchainInstallation tools =
                await ProjectServices.DotNetToolchains(null).VerifyAsync(request.ToolchainLock, ct);
            string cliHome = paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "dotnet-cli-home"));
            string packageStore =
                paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "dotnet-packages"));
            _ = Directory.CreateDirectory(cliHome);
            _ = Directory.CreateDirectory(packageStore);
            executable = tools.DotNetExecutable;
            environment = tools.CreateEnvironment(cliHome, packageStore);
        }

        return await ProjectServices.DotNet.InspectAsync(workspace, request, executable, environment, ct);
    }, cancellationToken);

    public Task<NodeProjectInspection> InspectNodeProjectsAsync(NodeProjectQuery request,
        CancellationToken cancellationToken) => ReadAsync(request, async (paths, ct) =>
    {
        _ = paths.Database(WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory));
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        return await NodeHostInspection.InspectAsync(Guid.Parse(store.WorkspaceId), paths.WorkspaceDirectory, request,
            ProjectServices.Node, ProjectServices.NodeToolchains, ct);
    }, cancellationToken);

    public Task<JsonElement> ExecutionReportAsync(OperationGetRequest request,
        CancellationToken cancellationToken) =>
        ReadAsync(request, (paths, ct) => ProcessOperationReportReader.ReadAsync(paths,
            request.OperationId, ct), cancellationToken);
}