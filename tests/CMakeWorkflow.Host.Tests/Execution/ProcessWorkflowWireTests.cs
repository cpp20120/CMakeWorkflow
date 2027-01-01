using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Contracts.DotNet;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Data.Sqlite;
using StreamJsonRpc;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;
using OperationArtifactChunk = CMakeWorkflow.Host.Workflows.OperationArtifactChunk;
using OperationArtifactInfo = CMakeWorkflow.Host.Workflows.OperationArtifactInfo;
using OperationArtifactList = CMakeWorkflow.Host.Workflows.OperationArtifactList;
using OperationOverview = CMakeWorkflow.Host.Workflows.OperationOverview;

namespace CMakeWorkflow.Host.Tests.Execution;

internal static class ProcessWorkflowWireTests
{
    private static void Check(bool valid, string message)
    {
        if (!valid)
        {
            throw new System.Diagnostics.UnreachableException(message);
        }
    }

    internal static async Task RunAsync(string endpoint, string parent, CancellationToken ct)
    {
        string workspace = Path.Combine(parent, "process-domain-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(workspace);
        string marker = Path.Combine(workspace, "effect.txt");
        string output = Path.Combine(workspace, "results");
        string projectPath = Path.Combine(workspace, "dotnet", "App.csproj");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        await File.WriteAllTextAsync(projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ct);
        string testAssembly = typeof(WorkflowProcessTestWorker).Assembly.Location;
        string dotnet = Environment.ProcessPath ??
                        throw new System.Diagnostics.UnreachableException("Missing .NET test host executable.");
        var doc = new
        {
            schemaVersion = 1,
            domain = "process",
            nodes = new[]
            {
                new
                {
                    id = "effect", executable = dotnet,
                    arguments = new[] { testAssembly, "--workflow-process-worker", "append-delay", marker },
                    dependencies = Array.Empty<string>(), resources = new[] { "test-file" },
                    timeoutSeconds = 15
                }
            }
        };
        string path = Path.Combine(workspace, "process-plan.json");
        byte[] manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc));
        await File.WriteAllBytesAsync(path, manifest, ct);
        ExecutionStartRequest request = new("process", "process-wire-1", path,
            Convert.ToHexString(SHA256.HashData(manifest)), 2, output);

        string operationId;
        using (Stream wire = await LocalTransport.ConnectAsync(endpoint, ct))
        using (JsonRpc rpc = HostConnection.Create(wire))
        {
            Protocol.IHostRpc client = rpc.Attach<Protocol.IHostRpc>();
            rpc.StartListening();
            _ = await client.InitializeAsync(new(1, workspace), ct);
            OperationReference operation = await client.ExecutionStartAsync(request, ct);
            Check(operation.Kind == "process", "Wrong process operation kind.");
            operationId = operation.OperationId;
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            while (!File.Exists(marker) ||
                   !(await ReadMarkerAsync(marker, deadline.Token)).Contains("started", StringComparison.Ordinal))
            {
                await Task.Delay(20, deadline.Token);
            }
        }

        File.Delete(path);
        Check(!File.Exists(Path.Combine(output, "run.json")), "Native process wrote a private JSON report.");

        using (Stream wire = await LocalTransport.ConnectAsync(endpoint, ct))
        using (JsonRpc rpc = HostConnection.Create(wire))
        {
            Protocol.IHostRpc client = rpc.Attach<Protocol.IHostRpc>();
            rpc.StartListening();
            _ = await client.InitializeAsync(new(1, workspace), ct);
            DotNetProjectInspection inventory = await client.InspectDotNetProjectsAsync(new(), ct);
            Check(inventory.Projects.Single().ProjectPath == "dotnet/App.csproj" &&
                  !inventory.EvaluationAuthorized && !inventory.EvaluationCompleted,
                "Host dotnet/inspect did not return bounded static project discovery.");
            bool missingLockRefused = false;
            try
            {
                _ = await client.InspectDotNetProjectsAsync(new("dotnet/App.csproj", AuthorizeEvaluation: true), ct);
            }
            catch (RemoteInvocationException)
            {
                missingLockRefused = true;
            }

            Check(missingLockRefused, "MSBuild evaluation was accepted without an explicit SDK toolchain lock.");
            OperationReference retried = await client.ExecutionStartAsync(request, ct);
            Check(retried.OperationId == operationId, "Retry created a different operation.");
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            OperationReference current;
            do
            {
                current = await client.OperationGetAsync(new(operationId), deadline.Token);
                Check(current.Kind == "process", "Operation kind was lost across RPC sessions.");
                if (current.State == "succeeded")
                {
                    break;
                }

                Check(current.State is "accepted_not_dispatched" or "dispatch_authorized",
                    "Process domain did not complete: " + current.State);
                await Task.Delay(40, deadline.Token);
            } while (true);

            OperationReference found = await client.OperationFindAsync(new(request.ClientRequestId), ct);
            OperationReference terminal = await client.ExecutionStartAsync(request, ct);
            Check(found.OperationId == operationId && terminal.OperationId == operationId &&
                  terminal.State == "succeeded", "Lost-reply recovery/terminal retry failed.");
            OperationOverview overview = await client.OperationOverviewAsync(new(operationId), ct);
            Check(overview.IsFinalized && overview.ReportSha256 is { Length: 64 } &&
                  overview.Operation.Kind == "process" && overview.Operation.State == "succeeded" &&
                  overview.Nodes.Count == 1 && overview.Nodes[0].Id == "effect" &&
                  overview.Nodes[0].Kind == "process" && overview.Nodes[0].Status == "succeeded",
                "Process domain-neutral terminal overview lost verified node evidence.");
            JsonElement report = await client.ExecutionReportAsync(new(operationId), ct);
            Check(report.GetProperty("status").GetString() == "succeeded" &&
                  report.GetProperty("nodes")[0].GetProperty("status").GetString() == "succeeded",
                "Process report did not contain verified domain result.");
            OperationEventsPage page = await client.OperationEventsAsync(new(operationId, 0, 100), ct);
            Check(page.Events.Count > 0, "Process event replay was empty.");
            OperationArtifactList artifacts = await client.OperationArtifactListAsync(new(operationId), ct);
            OperationArtifactInfo outputLog = artifacts.Artifacts.Single(a => a.ArtifactId == "stdout:effect");
            OperationArtifactChunk chunk = await client.OperationArtifactReadAsync(new(operationId,
                outputLog.ArtifactId, 0, 1024, outputLog.Size, outputLog.LastWriteUtcTicks), ct);
            Check(chunk.TotalSize == outputLog.Size && chunk.ArtifactId == outputLog.ArtifactId,
                "Verified process artifact chunk unavailable.");
        }

        // Use the public SDK rather than only the raw Host RPC proxy.
        await using (CMakeWorkflowClient sdk = await CMakeWorkflowClient.ConnectAsync(new(endpoint, workspace), ct))
        {
            DockerWorkflowDefinition docker = new([new DockerWorkflowStep("version")
            {
                Docker = new(DockerOperationKind.Version)
            }]);
            PreparedWorkflow binaryDocker = await sdk.Workflows.PrepareDockerAsync(docker, "docker-results", ct: ct);
            byte[] binarySource = await File.ReadAllBytesAsync(binaryDocker.Manifest, ct);
            Check(Path.GetExtension(binaryDocker.Manifest) == ".capnp" && binarySource[0] == 0 &&
                  binaryDocker.ManifestSha256 == Convert.ToHexStringLower(SHA256.HashData(binarySource)) &&
                  NativeProcessInput.DecodeDockerSubmission(binarySource).Nodes.Single().Docker is { Kind: DockerOperationKind.Version },
                "Typed Docker RPC did not stage its canonical binary source.");
            Check(await sdk.Workflows.PrepareDockerAsync(docker, "docker-results", ct: ct) == binaryDocker &&
                  !Directory.Exists(binaryDocker.ResultsDirectory), "Typed Docker preparation was not idempotent and read-only.");

            byte[] projectBytes = await File.ReadAllBytesAsync(projectPath, ct);
            string projectHash = Convert.ToHexString(SHA256.HashData(projectBytes));
            DotNetWorkflowDefinition dotnetDefinition = new([
                new DotNetWorkflowStep("build", new("dotnet/App.csproj", new('a', 64), DotNetOperationKind.Build)
                {
                    Inputs = [new("dotnet/App.csproj", projectHash)]
                })
            ]);
            byte[] dotnetManifest = JsonSerializer.SerializeToUtf8Bytes(dotnetDefinition,
                DotNetWorkflowJson.Default.DotNetWorkflowDefinition);
            string dotnetSha = Convert.ToHexStringLower(SHA256.HashData(dotnetManifest));
            PreparedWorkflow dotnetPrepared = await sdk.Workflows.PrepareManifestAsync(dotnetManifest, dotnetSha,
                "dotnet-results", "dotnet", ct);
            Check(File.Exists(dotnetPrepared.Manifest) && dotnetPrepared.ManifestSha256 == dotnetSha,
                "Client SDK could not prepare a fingerprint-verified .NET workflow manifest.");
            WorkflowOperation dotnetOperation = await sdk.Executions.StartAsync(new ExecutionStartOptions("process",
                "dotnet-admission-test", dotnetPrepared.Manifest, dotnetPrepared.ManifestSha256, 1,
                dotnetPrepared.ResultsDirectory), ct);
            Check(dotnetOperation.OperationId.Length == 32 &&
                  (await dotnetOperation.GetSnapshotAsync(ct)).Kind == "process",
                "Typed .NET workflow did not enter the shared durable process admission path.");
            using (CancellationTokenSource dotnetDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                dotnetDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                OperationSnapshot dotnetState;
                do
                {
                    dotnetState = await dotnetOperation.GetSnapshotAsync(dotnetDeadline.Token);
                    if (dotnetState.State is "failed" or "succeeded")
                    {
                        break;
                    }

                    await Task.Delay(50, dotnetDeadline.Token);
                } while (true);

                Check(dotnetState.State == "failed",
                    "Invalid SDK lock unexpectedly launched or succeeded in a .NET workflow.");
            }

            WorkflowOperation handle = await sdk.Executions.StartAsync(new ExecutionStartOptions("process",
                request.ClientRequestId, request.Manifest, request.ManifestSha256,
                request.Jobs, request.ResultsDirectory), ct);
            Check(handle.OperationId == operationId, "SDK retry returned a new operation identity.");
            Check((await handle.GetSnapshotAsync(ct)).Kind == "process", "SDK lost domain kind.");
            Check((await sdk.Executions.GetReportAsync(operationId, ct)).GetProperty("status")
                .GetString() == "succeeded", "SDK could not retrieve verified process report.");
            Client.Workflows.OperationOverview overview = await handle.GetOverviewAsync(ct);
            Check(overview.IsFinalized && overview.Nodes.Single().Id == "effect" &&
                  overview.Operation.Kind == "process", "SDK operation overview projection failed.");
            using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                int events = 0;
                await foreach (JsonElement _ in handle.WatchEventsAsync(pollInterval: TimeSpan.FromMilliseconds(20),
                                   ct: deadline.Token))
                {
                    ++events;
                }

                Check(events > 0, "Watching a finalized process operation yielded no replay events.");
            }

            Check((await handle.ListArtifactsAsync(ct)).Artifacts.Any(x => x.ArtifactId == "report"),
                "SDK artifact listing is not domain-neutral.");
        }

        Check((await ReadMarkerAsync(marker, ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')).SequenceEqual(["started", "finished"]),
            "Non-CMake process was dispatched more than once or incompletely.");
        using (DurableAcceptanceStore restarted = new(workspace, readOnly: true))
        {
            Check(restarted.GetDomainKind(operationId) == "process" &&
                  restarted.GetFinalization(operationId) is { State: "succeeded", ExitCode: 0 },
                "Process domain identity/finalization was not durable.");
        }

        using (SqliteConnection database = new(new SqliteConnectionStringBuilder
        {
            DataSource = WorkflowLedgerPath.Resolve(workspace),
            Pooling = false
        }.ToString()))
        {
            await database.OpenAsync(ct);
            using SqliteCommand query = database.CreateCommand();
            query.CommandText = """
                                SELECT count(*) FROM process_admitted_inputs n JOIN accepted_workflows a USING(operation_id)
                                WHERE n.operation_id=$id AND n.format=1 AND length(n.frame)>0 AND length(a.snapshot)=0;
                                """;
            _ = query.Parameters.AddWithValue("$id", operationId);
            Check((long)(await query.ExecuteScalarAsync(ct))! == 1,
                "Fresh process admission did not bind native input.");
            query.CommandText =
                "UPDATE process_admitted_inputs SET frame=zeroblob(length(frame)) WHERE operation_id=$id;";
            Check(await query.ExecuteNonQueryAsync(ct) == 1, "Failed to inject input corruption.");
        }

        using (DurableAcceptanceStore restarted = new(workspace))
        {
            bool refused = false;
            try
            {
                _ = restarted.AcceptImmutable(ProcessWorkflowDomain.Admission(request));
            }
            catch (InvalidDataException)
            {
                refused = true;
            }

            Check(refused, "Exact retry accepted corrupt native process input.");
        }

        Console.WriteLine(
            "Process domain wire checks passed: native input, source deletion, corruption refusal, single effect, events and artifacts.");
    }

    private static async Task<string> ReadMarkerAsync(string path, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return await File.ReadAllTextAsync(path, ct);
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 32)
            {
                await Task.Delay(20, ct);
            }
        }
    }
}