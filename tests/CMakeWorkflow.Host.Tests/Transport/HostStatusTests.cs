using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Tests.Execution;
using CMakeWorkflow.Host.Transport;
using Microsoft.Extensions.Logging;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static class HostStatusTests
{
    internal static async Task RunAsync()
    {
        VerifyLoggingFilter();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(45));
        CancellationToken ct = deadline.Token;
        using RecordingHostLoggerProvider provider = new();
        using ILoggerFactory logging = LoggerFactory.Create(builder =>
        {
            _ = builder.SetMinimumLevel(LogLevel.Debug);
            _ = builder.AddProvider(provider);
        });
        await using TransportTestHost host = new(resources: new(4, 1, 8), loggerFactory: logging);
        await host.ReadyAsync(ct);
        string other = Path.Combine(host.Root, "other-workspace");
        _ = Directory.CreateDirectory(other);
        await using CMakeWorkflowClient client =
            await CMakeWorkflowClient.ConnectAsync(new(host.Endpoint, host.Root), ct);
        await using CMakeWorkflowClient second = await CMakeWorkflowClient.ConnectAsync(new(host.Endpoint, other), ct);
        HostDaemonStatus status = await client.GetHostStatusAsync(ct);
        Check(status.SchemaVersion == 1 && status.ProcessId == Environment.ProcessId && !status.ShuttingDown &&
              status.Resources is { CpuBudget: 4, AvailablePermits: 4, QueuedPermits: 0 } &&
              status.Operations.Count == 0,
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
            int code = await HostCommand.ExecuteAsync([
                command, "--endpoint", host.Endpoint,
                "--workspace", other, "--json"
            ], ct);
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
        OperationSnapshot canceled = await waiting.WaitForCompletionAsync(ct: ct);
        Check(canceled is { State: "cancel_requested", CanceledBeforeDispatch: true, IsScheduledOnHost: false },
            "Queued cancellation did not yield an observable nondispatch outcome.");
        Check((await waiting.GetOverviewAsync(ct)) is { IsFinalized: false, Operation.CanceledBeforeDispatch: true },
            "Queued cancellation was incorrectly presented as a verified terminal report.");
        Console.WriteLine("PASS QueuedCancellationCompletesWaitWithoutFabricatingReport");
        Check(provider.Contains(1100, waiting.OperationId) && provider.Contains(1103, running.OperationId) &&
              provider.Contains(1105, waiting.OperationId) && !provider.Contains(1103, waiting.OperationId),
            "Structured logging must describe reservation, execution and queued cancellation with operation identity.");
        Console.WriteLine("PASS P10.C status capability, cross-workspace queue, SDK and CLI");
        Console.WriteLine("PASS P10.E structured Host runtime events and log-level filtering");
    }

    private static void VerifyLoggingFilter()
    {
        using RecordingHostLoggerProvider provider = new();
        using ILoggerFactory logging = LoggerFactory.Create(builder =>
        {
            HostLogging.Configure(builder, "Warning", "json");
            _ = builder.AddProvider(provider);
        });
        ILogger logger = logging.CreateLogger("CMakeWorkflow.Host.Tests.Logging");
        HostRuntimeLog.ReservationRequested(logger, 1, "filtered", "test", "process");
        HostRuntimeLog.Executing(logger, "filtered", "test", "process", 1);
        HostRuntimeLog.QueueRefused(logger, "retained", "test", 1);
        Check(!provider.Contains(1100) && !provider.Contains(1103) && provider.Contains(1102, "retained"),
            "Host logging filter must suppress Debug/Information but retain Warning.");
    }

    private static async Task<ExecutionStartOptions> PrepareAsync(string workspace, string mode, CancellationToken ct)
    {
        string executable = Environment.ProcessPath ??
                            throw new InvalidOperationException("Missing test host executable.");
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
                new
                {
                    id = "effect", executable, arguments = args, dependencies = Array.Empty<string>(),
                    timeoutSeconds = 35
                }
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