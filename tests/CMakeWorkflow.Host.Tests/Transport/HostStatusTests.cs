using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Tests.Execution;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static class HostStatusTests
{
    internal static async Task RunAsync()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(45));
        CancellationToken ct = deadline.Token;
        await using TransportTestHost host = new(resources: new(4, 1, 8));
        await host.ReadyAsync(ct);
        string other = Path.Combine(host.Root, "other-workspace");
        _ = Directory.CreateDirectory(other);
        await using CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectAsync(new(host.Endpoint, host.Root), ct);
        await using CMakeWorkflowClient second = await CMakeWorkflowClient.ConnectAsync(new(host.Endpoint, other), ct);
        HostDaemonStatus status = await client.GetHostStatusAsync(ct);
        Check(status.SchemaVersion == 1 && status.ProcessId == Environment.ProcessId && !status.ShuttingDown &&
            status.Resources is { CpuBudget: 4, AvailablePermits: 4, QueuedPermits: 0 } && status.Operations.Count == 0,
            "Unexpected idle Host status.");

        WorkflowOperation running = await client.Executions.StartAsync(await PrepareAsync(host.Root, "wait", ct), ct);
        while (!File.Exists(Path.Combine(host.Root, "status.effect")))
        {
            await Task.Delay(20, ct);
        }
        WorkflowOperation waiting = await second.Executions.StartAsync(await PrepareAsync(other, "touch", ct), ct);
        status = await second.GetHostStatusAsync(ct);
        Check(status.Resources is { AvailablePermits: 0, QueuedPermits: 4 } && status.Operations.Count == 2 &&
            status.Operations.Any(x => x.OperationId == running.OperationId && x.State == "executing") &&
            status.Operations.Any(x => x.OperationId == waiting.OperationId && x.State == "waiting") &&
            status.Operations.Select(x => x.WorkspaceId).Distinct(StringComparer.Ordinal).Count() == 2,
            "Host-wide status lost cross-workspace execution or waiting demand.");
        foreach (string command in new[] { "status", "queue", "resources" })
        {
            int code = await HostCommand.ExecuteAsync([command, "--endpoint", host.Endpoint,
                "--workspace", other, "--json"], ct);
            Check(code == 0, "Host status CLI failed.");
        }

        _ = await waiting.RequestCancellationAsync(0, ct);
        _ = await running.RequestCancellationAsync(0, ct);
        do
        {
            status = await client.GetHostStatusAsync(ct);
            if (status.Operations.Count == 0 && status.Resources is { AvailablePermits: 4, QueuedPermits: 0 })
            {
                break;
            }
            await Task.Delay(20, ct);
        } while (true);
        Check(!File.Exists(Path.Combine(other, "status.effect")), "Canceled queued operation dispatched.");
        Check((await waiting.GetSnapshotAsync(ct)).State == "cancel_requested", "Queued cancellation lost durable intent.");
        Console.WriteLine("PASS P10.C status capability, cross-workspace queue, SDK and CLI");
    }

    private static async Task<ExecutionStartOptions> PrepareAsync(string workspace, string mode, CancellationToken ct)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test host executable.");
        string[] args = ["--workflow-process-worker", mode, Path.Combine(workspace, "status.effect")];
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            args = [typeof(WorkflowProcessTestWorker).Assembly.Location, .. args];
        }
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            domain = "process",
            nodes = new[]
            {
                new { id = "effect", executable, arguments = args, dependencies = Array.Empty<string>(), timeoutSeconds = 35 }
            }
        });
        string path = Path.Combine(workspace, "status.json");
        await File.WriteAllBytesAsync(path, manifest, ct);
        return new("process", "status-" + mode, path, Convert.ToHexString(SHA256.HashData(manifest)), 1,
            Path.Combine(workspace, "status.results"));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
