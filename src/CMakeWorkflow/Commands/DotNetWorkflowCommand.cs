using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Developer;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Commands;

internal static partial class DotNetWorkflowCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, Func<string?, DotNetToolchainService> toolchains, CancellationToken cancellationToken)
    {
        if (args is ["inspect", string inspectRoot, .. string[] selection])
        {
            DotNetProjectQuery query = DotNetWorkspaceCommand.Query(selection);
            await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(inspectRoot, cancellationToken);
            return await DotNetWorkspaceCommand.WriteInspectionAsync(
                await host.Client.Executions.InspectDotNetProjectsAsync(query, cancellationToken));
        }

        if (args is ["plan", string workspace, string manifest])
        {
            (_, byte[] bytes, ProcessWorkflowManifest plan) = Read(workspace, manifest);
            WorkspaceReadPaths paths = new(Path.GetFullPath(workspace));
            foreach (ProcessWorkflowNode step in plan.Nodes)
            {
                await DotNetProcessAdapter.VerifyInputsAsync(step.DotNet!, paths, cancellationToken);
            }

            await Console.Out.WriteLineAsync(Encoding.UTF8.GetString(bytes));
            return 0;
        }

        if (args is ["run", string root, string source, string results, string requestId, .. string[] options])
        {
            (string path, byte[] bytes, _) = Read(root, source);
            return await ProcessWorkflowCommand.RunAsync(root, path, bytes, results, requestId,
                ProcessWorkflowCommand.Jobs(options), cancellationToken);
        }

        return args switch
        {
            ["tests", ..] => await NodeWorkflowCommand.ExecuteAsync(args, cancellationToken),
            ["binlog", string binlogRoot, string binlog, "--lock", string toolchainLock] =>
                await InspectBinlogAsync(binlogRoot, binlog, toolchainLock, toolchains(null), cancellationToken),
            ["dependencies", string dependencyRoot, string assets, .. string[] dependencyOptions] =>
                await InspectDependenciesAsync(dependencyRoot, assets, dependencyOptions, cancellationToken),
            _ => await ProcessWorkflowCommand.OperationAsync(args, cancellationToken)
        };
    }

    private static (string Path, byte[] Bytes, ProcessWorkflowManifest Plan) Read(string root, string source)
    {
        (string path, byte[] bytes) = ProcessWorkflowCommand.Read(root, source);
        DotNetWorkflowDefinition definition =
            JsonSerializer.Deserialize(bytes, DotNetWorkflowJson.Default.DotNetWorkflowDefinition)
            ?? throw new InvalidDataException("Expected a typed .NET workflow.");
        return definition.Nodes.IsDefaultOrEmpty
            ? throw new InvalidDataException(".NET workflow is empty.")
            : (path, bytes, ProcessWorkflowDomain.ReadPlan(bytes, new(Path.GetFullPath(root))));
    }

    private static async Task<int> InspectBinlogAsync(string root, string binlog, string toolchainLock,
        DotNetToolchainService toolchains, CancellationToken cancellationToken)
    {
        WorkspaceReadPaths paths = new(Path.GetFullPath(root));
        _ = paths.Database(WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory));
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        EcosystemWorkspace workspace = new(Guid.Parse(store.WorkspaceId), paths.WorkspaceDirectory);
        DotNetToolchainInstallation tools =
            await toolchains.VerifyAsync(toolchainLock, cancellationToken);
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("cmwf-binlog-");
        try
        {
            IReadOnlyDictionary<string, string> environment = tools.CreateEnvironment(
                Path.Combine(temporary.FullName, "cli"),
                Path.Combine(temporary.FullName, "packages"));
            DotNetBinlogInspection result = await DotNetBinlogInspector.InspectAsync(workspace, binlog,
                tools.DotNetExecutable, environment, tools.SdkVersion, cancellationToken);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result,
                DotNetWorkflowCliJson.Default.DotNetBinlogInspection));
            return 0;
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static async Task<int> InspectDependenciesAsync(string root, string assets, string[] options,
        CancellationToken cancellationToken)
    {
        WorkspaceReadPaths paths = new(Path.GetFullPath(root));
        string assetsPath = paths.Require(Path.GetFullPath(assets, paths.WorkspaceDirectory));
        string? lockFile = options switch
        {
            [] => null,
            ["--lockfile", string path] => paths.Require(Path.GetFullPath(path, paths.WorkspaceDirectory)),
            _ => throw new ArgumentException("Expected --lockfile PATH.", nameof(options))
        };
        NuGetRestoreEvidence result = await NuGetEvidenceReader.ReadAsync(assetsPath, lockFile,
            workspaceRoot: paths.WorkspaceDirectory, cancellationToken: cancellationToken);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result,
            DotNetWorkflowCliJson.Default.NuGetRestoreEvidence));
        return 0;
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
    [JsonSerializable(typeof(DotNetBinlogInspection))]
    [JsonSerializable(typeof(NuGetRestoreEvidence))]
    private sealed partial class DotNetWorkflowCliJson : JsonSerializerContext;
}