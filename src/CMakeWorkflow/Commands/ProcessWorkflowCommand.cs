using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Host.Execution;
using DurableAcceptanceStore = CMakeWorkflow.Host.Workflows.DurableAcceptanceStore;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Developer;
using StreamJsonRpc;
using BinaryWorkflowSubmission = CMakeWorkflow.Host.Workflows.BinaryWorkflowSubmission;

namespace CMakeWorkflow.Commands;

internal static partial class ProcessWorkflowCommand
{
    internal static (string Manifest, byte[] Bytes) Read(string root, string source)
    {
        WorkspaceReadPaths paths = new(Path.GetFullPath(root));
        string path = paths.Require(Path.GetFullPath(source));
        using FileStream stream = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, path);
        if (stream.Length is < 1 or > 2 * 1024 * 1024)
        {
            throw new InvalidDataException("Process workflow manifest exceeds the supported size.");
        }

        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return stream.ReadByte() != -1
            ? throw new InvalidDataException("Process workflow manifest changed while it was read.")
            : (path, bytes);
    }

    internal static async Task<int> DockerAsync(string[] args, CancellationToken ct)
    {
        if (args is ["cleanup-status", string statusRoot, string operation])
        {
            await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(statusRoot, ct);
            OperationOverview view = await host.Client.Operations.GetOverviewAsync(operation, ct);
            DockerCleanupStatus[] rows = view.DockerCleanup is { } cleanup ? [.. cleanup] : [];
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(rows,
                ProcessWorkflowCliJson.Default.DockerCleanupStatusArray));
            return rows.All(row => row.State == "completed") ? 0 : 4;
        }

        if (args is ["inventory", string workspace, string prior, string results, string requestId])
        {
            string directory = Path.GetFullPath(workspace);
            DockerWorkflowDefinition graph = Inventory(directory, prior);
            await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(directory, ct);
            PreparedWorkflow prepared = await host.Client.Workflows.PrepareDockerAsync(graph,
                Path.GetFullPath(results), ct: ct);
            return await ExecuteAsync(host, prepared.Manifest, prepared.ManifestSha256, prepared.ResultsDirectory,
                requestId, 1, ct);
        }

        if (args is not ["plan" or "run", string root, string source, .. string[] tail])
        {
            return await OperationAsync(args, ct);
        }

        (string path, byte[] bytes) = Read(root, source);
        if (bytes[0] != 0)
        {
            _ = JsonSerializer.Deserialize(bytes, DockerWorkflowJson.Default.DockerWorkflowDefinition);
        }
        ProcessWorkflowManifest manifest = ProcessWorkflowDomain.ReadPlan(bytes, new(Path.GetFullPath(root)));
        if (!manifest.Nodes.Any(step => step.Docker is not null))
        {
            throw new InvalidDataException("Expected a Docker workflow.");
        }

        if (args[0] == "plan" && tail.Length == 0)
        {
            await Console.Out.WriteLineAsync(bytes[0] == 0
                ? JsonSerializer.Serialize(manifest, ProcessWorkflowJson.Default.ProcessWorkflowManifest)
                : System.Text.Encoding.UTF8.GetString(bytes));
            return 0;
        }

        return args[0] == "run" && tail is [string output, string request, .. string[] options]
            ? await RunAsync(root, path, bytes, output, request, Jobs(options), ct)
            : throw new ArgumentException("Expected plan ROOT FILE or run ROOT FILE RESULTS REQUEST.", nameof(args));
    }

    private static DockerWorkflowDefinition Inventory(string directory, string prior)
    {
        using DurableAcceptanceStore store = new(directory, readOnly: true);
        if (store.GetDispatchCheckpoint(prior) is null || store.GetDomainKind(prior) != "process")
        {
            throw new InvalidDataException("Expected a dispatched process operation.");
        }

        List<DockerWorkflowStep> steps = [];
        DockerOperationKind[] kinds = [DockerOperationKind.ListOwnedContainers, DockerOperationKind.ListOwnedNetworks,
            DockerOperationKind.ListOwnedVolumes];
        foreach ((string? context, string? endpoint, bool compose) in store.ReadProcessPlan(prior).Nodes.Select(node => node.Docker)
                     .OfType<DockerExecutionSpec>().Where(spec => spec.InspectOperationId is null)
                     .Select(spec => (spec.Context, spec.Endpoint, Compose: spec.Compose is not null)).Distinct())
        {
            foreach (DockerOperationKind kind in kinds)
            {
                steps.Add(new("inventory-" + steps.Count.ToString(CultureInfo.InvariantCulture))
                {
                    Docker = new(kind)
                    {
                        InspectOperationId = prior,
                        Context = context,
                        Endpoint = endpoint,
                        ComposeLabels = compose
                    },
                    TimeoutSeconds = 30
                });
            }
        }

        return steps.Count is > 0 and <= 128
            ? new([.. steps])
            : throw new InvalidDataException("Expected between one and 42 Docker targets.");
    }

    internal static int Jobs(string[] options) => options switch
    {
        ["--jobs", string count] => int.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture),
        [] => 1,
        _ => throw new ArgumentException("Expected --jobs N.", nameof(options))
    };

    internal static async Task<int> RunAsync(string workspace, string manifest, byte[] bytes, string results,
        string requestId, int jobs, CancellationToken cancellationToken)
    {
        string root = Path.GetFullPath(workspace);
        string output = Path.GetFullPath(results);
        BinaryWorkflowSubmission.InitializeWorkspace(root);
        await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(root, cancellationToken);
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return await ExecuteAsync(host, manifest, hash, output, requestId, jobs, cancellationToken);
    }

    private static async Task<int> ExecuteAsync(LocalDeveloperHost host, string manifest, string hash, string output,
        string requestId, int jobs, CancellationToken cancellationToken)
    {
        WorkflowOperation operation = await host.Client.Executions.StartAsync(
            new("process", requestId, manifest, hash, jobs, output)
            {
                HistoryPolicy = new(HistoryPolicyMode.Default)
            }, cancellationToken);
        await Console.Error.WriteLineAsync("Operation " + operation.OperationId);
        OperationOverview observed;
        try
        {
            observed = await host.WaitForOperationAsync(operation.OperationId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = await RequestCancellationAsync(operation, CancellationToken.None);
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

    internal static async Task<int> OperationAsync(string[] args, CancellationToken cancellationToken)
    {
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
            CancellationReceipt receipt =
                await RequestCancellationAsync(host.Client.Operations.GetHandle(target), cancellationToken);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(receipt,
                ProcessWorkflowCliJson.Default.CancellationReceipt));
            return 0;
        }

        if (args is ["artifacts", string artifactRoot, string artifactOperation, .. string[] tail])
        {
            await using LocalDeveloperHost host = await LocalDeveloperHost.OpenAsync(artifactRoot, cancellationToken);
            WorkflowOperation handle = host.Client.Operations.GetHandle(artifactOperation);
            OperationArtifactList artifacts = await handle.ListArtifactsAsync(cancellationToken);
            if (tail.Length == 0)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(artifacts,
                    ProcessWorkflowCliJson.Default.OperationArtifactList));
                return 0;
            }

            if (tail is [string artifactId, string targetPath])
            {
                OperationArtifactInfo artifact = artifacts.Artifacts.Single(item => item.ArtifactId == artifactId);
                await Console.Out.WriteLineAsync(
                    await handle.DownloadArtifactAsync(artifact, targetPath, ct: cancellationToken));
                return 0;
            }
        }

        return CliUsage.Write();
    }

    private static async Task<CancellationReceipt> RequestCancellationAsync(WorkflowOperation operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await operation.RequestCancellationAsync(0, cancellationToken);
        }
        catch (RemoteInvocationException error) when (error.Message == "operation_revision_conflict")
        {
            return await operation.RequestCancellationAsync(1, cancellationToken);
        }
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(DockerCleanupStatus[]))]
    [JsonSerializable(typeof(OperationArtifactList))]
    [JsonSerializable(typeof(CancellationReceipt))]
    private sealed partial class ProcessWorkflowCliJson : JsonSerializerContext;
}