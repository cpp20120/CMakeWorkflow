using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Developer;
using CMakeWorkflow.Host.Execution;
using BinaryWorkflowSubmission = CMakeWorkflow.Host.Workflows.BinaryWorkflowSubmission;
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
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(inspection, CommandJson.Default.NodeProjectInspection));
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
            int jobs = options is ["--jobs", string count]
                ? int.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture)
                : options.Length == 0 ? 1 : throw new ArgumentException("Expected --jobs N.");
            return await RunAsync(root, source, results, requestId, jobs, cancellationToken);
        }
        if (args is ["report", string reportRoot, string operation])
        {
            await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(reportRoot, cancellationToken);
            JsonElement report = await host.Client.Executions.GetReportAsync(operation, cancellationToken);
            await Console.Out.WriteLineAsync(report.GetRawText());
            return 0;
        }
        if (args is ["cancel", string cancelRoot, string target])
        {
            await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(cancelRoot, cancellationToken);
            CancellationReceipt receipt = await host.Client.Operations.GetHandle(target).RequestCancellationAsync(0, cancellationToken);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(receipt, CommandJson.Default.CancellationReceipt));
            return 0;
        }
        if (args is ["artifacts", string artifactRoot, string artifactOperation, .. string[] tail])
        {
            await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(artifactRoot, cancellationToken);
            WorkflowOperation handle = host.Client.Operations.GetHandle(artifactOperation);
            OperationArtifactList artifacts = await handle.ListArtifactsAsync(cancellationToken);
            if (tail.Length == 0)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(artifacts, CommandJson.Default.OperationArtifactList));
                return 0;
            }

            if (tail is [string artifactId, string targetPath])
            {
                OperationArtifactInfo artifact = artifacts.Artifacts.Single(item => item.ArtifactId == artifactId);
                await Console.Out.WriteLineAsync(await handle.DownloadArtifactAsync(artifact, targetPath, ct: cancellationToken));
                return 0;
            }
        }

        return CliUsage.Write();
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
            _ => throw new ArgumentException("tooling vscode plan CHANNEL | setup CHANNEL --yes --selection-sha SHA | verify SHA --offline")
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
        string path = paths.Require(Path.GetFullPath(source));
        using FileStream stream = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, path);
        if (stream.Length is < 1 or > 2 * 1024 * 1024)
        {
            throw new InvalidDataException("Node.js workflow manifest exceeds the supported size.");
        }

        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
        {
            throw new InvalidDataException("Node.js workflow manifest changed while it was read.");
        }
        NodeWorkflowDefinition manifest = JsonSerializer.Deserialize(bytes, NodeWorkflowJson.Default.NodeWorkflowDefinition)
            ?? throw new InvalidDataException("Expected a typed Node.js workflow.");
        _ = ProcessWorkflowDomain.ReadPlan(bytes, paths);
        return manifest.Nodes.IsDefaultOrEmpty
            ? throw new InvalidDataException("Node.js workflow is empty.")
            : (path, bytes);
    }

    private static async Task<int> RunAsync(string workspace, string manifest, string results, string requestId, int jobs,
        CancellationToken cancellationToken)
    {
        (string source, byte[] bytes) = Read(workspace, manifest);
        string root = Path.GetFullPath(workspace);
        string output = Path.GetFullPath(results);
        BinaryWorkflowSubmission.InitializeWorkspace(root);
        await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(root, cancellationToken);
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        WorkflowOperation operation = await host.Client.Executions.StartNodeAsync(new(1, source, hash, output),
            requestId, jobs, new(HistoryPolicyMode.Default), cancellationToken);
        await Console.Error.WriteLineAsync("Operation " + operation.OperationId);
        OperationOverview observed;
        try
        {
            observed = await host.WaitForOperationAsync(operation.OperationId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = await operation.RequestCancellationAsync(0, CancellationToken.None);
            return 130;
        }
        if (observed.IsFinalized)
        {
            JsonElement result = await host.Client.Executions.GetReportAsync(operation.OperationId, cancellationToken);
            await Console.Out.WriteLineAsync(result.GetRawText());
            _ = await host.ObserveHistoryAsync(operation.OperationId, TimeSpan.FromSeconds(10), cancellationToken);
        }
        return observed.Operation.State switch { "succeeded" => 0, "failed" => 1, "canceled" => 130, _ => 4 };
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(OperationArtifactList))]
    [JsonSerializable(typeof(NodeProjectInspection))]
    [JsonSerializable(typeof(CancellationReceipt))]
    [JsonSerializable(typeof(VsCodeToolchainStatus))]
    private sealed partial class CommandJson : JsonSerializerContext;
}
