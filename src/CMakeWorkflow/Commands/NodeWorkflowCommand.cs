using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Developer;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Commands;

internal static partial class NodeWorkflowCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args is ["inspect", string inspectRoot, .. string[] selection] && selection.Length <= 1)
        {
            await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(inspectRoot, cancellationToken);
            NodeProjectInspection inspection = await host.Client.Executions.InspectNodeProjectsAsync(
                new(selection.FirstOrDefault()), cancellationToken);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(inspection,
                CommandJson.Default.NodeProjectInspection));
            return 0;
        }

        if (args is ["tests", "failed", string evidence])
        {
            NodeTestEvidence report = await TestEvidenceAsync(evidence, cancellationToken);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(NodeTestComparison.FailedCases(report),
                NodeWorkflowJson.Default.ImmutableArrayString));
            return 0;
        }

        if (args is ["tests", "compare", string baseline, string current])
        {
            NodeTestEvidence before = await TestEvidenceAsync(baseline, cancellationToken);
            NodeTestEvidence after = await TestEvidenceAsync(current, cancellationToken);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(NodeTestComparison.Compare(before, after),
                NodeWorkflowJson.Default.ImmutableArrayNodeTestChange));
            return 0;
        }

        if (args is ["plan", string workspace, string manifest])
        {
            (_, byte[] bytes) = Read(workspace, manifest);
            WorkspaceReadPaths paths = new(Path.GetFullPath(workspace));
            ProcessWorkflowManifest plan = ProcessWorkflowDomain.ReadPlan(bytes, paths);
            foreach (ProcessWorkflowNode step in plan.Nodes)
            {
                NodeExecutionSpec node = step.Node!;
                string project = paths.Require(Path.Combine(paths.WorkspaceDirectory, node.Project));
                await NodeProcessAdapter.VerifyInputsAsync(node, project, paths, cancellationToken);
            }

            await Console.Out.WriteLineAsync(System.Text.Encoding.UTF8.GetString(bytes));
            return 0;
        }

        if (args is ["run", string root, string source, string results, string requestId, .. string[] options])
        {
            int jobs = ProcessWorkflowCommand.Jobs(options);
            (string path, byte[] bytes) = Read(root, source);
            return await ProcessWorkflowCommand.RunAsync(root, path, bytes, results, requestId, jobs,
                cancellationToken);
        }

        return await ProcessWorkflowCommand.OperationAsync(args, cancellationToken);
    }

    internal static async Task<int> VsCodeAsync(string[] args, CancellationToken cancellationToken)
    {
        VsCodeToolchainService service = new();
        VsCodeToolchainStatus result = args switch
        {
            ["plan", string channel] => await service.PlanAsync(Channel(channel), cancellationToken),
            ["setup", string channel, "--yes", "--selection-sha", string sha] =>
                await service.SetupAsync(Channel(channel), sha, cancellationToken),
            ["verify", string sha, "--offline"] => await service.VerifyAsync(sha, cancellationToken),
            _ => throw new ArgumentException(
                "tooling vscode plan CHANNEL | setup CHANNEL --yes --selection-sha SHA | verify SHA --offline")
        };
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, CommandJson.Default.VsCodeToolchainStatus));
        return 0;
    }

    private static async Task<NodeTestEvidence> TestEvidenceAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream file = File.OpenRead(path);
        return file.Length is < 1 or > 32 * 1024 * 1024
            ? throw new InvalidDataException("Expected a bounded normalized Node.js test artifact.")
            : await JsonSerializer.DeserializeAsync(file, NodeWorkflowJson.Default.NodeTestEvidence, cancellationToken)
              ?? throw new InvalidDataException("Expected normalized Node.js test evidence.");
    }

    private static VsCodeChannel Channel(string channel) => channel switch
    {
        "stable" => VsCodeChannel.Stable,
        "insiders" => VsCodeChannel.Insiders,
        _ => throw new ArgumentException("Expected stable or insiders.", nameof(channel))
    };

    private static (string Manifest, byte[] Bytes) Read(string root, string source)
    {
        WorkspaceReadPaths paths = new(Path.GetFullPath(root));
        (string path, byte[] bytes) = ProcessWorkflowCommand.Read(root, source);
        NodeWorkflowDefinition manifest =
            JsonSerializer.Deserialize(bytes, NodeWorkflowJson.Default.NodeWorkflowDefinition)
            ?? throw new InvalidDataException("Expected a typed Node.js workflow.");
        _ = ProcessWorkflowDomain.ReadPlan(bytes, paths);
        return manifest.Nodes.IsDefaultOrEmpty
            ? throw new InvalidDataException("Node.js workflow is empty.")
            : (path, bytes);
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(NodeProjectInspection))]
    [JsonSerializable(typeof(VsCodeToolchainStatus))]
    private sealed partial class CommandJson : JsonSerializerContext;
}