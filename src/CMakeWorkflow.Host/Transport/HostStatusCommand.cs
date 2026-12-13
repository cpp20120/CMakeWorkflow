using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Protocol;
using StreamJsonRpc;

namespace CMakeWorkflow.Host.Transport;

internal static class HostStatusCommand
{
    [RequiresDynamicCode("Calls StreamJsonRpc.JsonRpc.Attach<T>()")]
    [RequiresUnreferencedCode("Calls StreamJsonRpc.JsonRpc.Attach<T>()")]
    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        string? endpoint = null;
        string workspace = Directory.GetCurrentDirectory();
        bool json = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--endpoint" when i + 1 < args.Length: endpoint = args[++i]; break;
                case "--workspace" when i + 1 < args.Length: workspace = Path.GetFullPath(args[++i]); break;
                case "--json": json = true; break;
                default: throw new ArgumentException($"Invalid Host status option: {args[i]}");
            }
        }

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ArgumentException("--endpoint is required.");
        }

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using Stream stream = await LocalTransport.ConnectAsync(endpoint, deadline.Token);
        using JsonRpc rpc = HostConnection.Create(stream);
        IHostRpc host = rpc.Attach<IHostRpc>();
        rpc.StartListening();
        HostInfo hello = await host.InitializeAsync(new(1, workspace), deadline.Token);
        if (hello.ProtocolVersion != 1 || !hello.Capabilities.Contains("host/status", StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Host does not advertise host/status.");
        }

        HostDaemonStatus status = await host.HostStatusAsync(new(1), deadline.Token);
        if (status.SchemaVersion != 1)
        {
            throw new InvalidDataException("Unsupported Host status schema.");
        }

        if (json)
        {
            // All three commands emit the same versioned snapshot for scripting.
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(status, HostJson.Default.HostDaemonStatus));
            return 0;
        }

        if (args[0] == "status")
        {
            await Console.Out.WriteLineAsync(
                $"Host PID: {status.ProcessId}; {(status.ShuttingDown ? "stopping" : "serving")}");
            await Console.Out.WriteLineAsync(
                $"Scheduled: {status.Operations.Count}; waiting: {status.Operations.Count(x => x.State == "waiting")}; executing: {status.Operations.Count(x => x.State == "executing")}");
        }

        if (args[0] is "status" or "resources")
        {
            if (status.Resources is { } resources)
            {
                await Console.Out.WriteLineAsync(
                    $"CPU permits: {resources.CpuBudget - resources.AvailablePermits}/{resources.CpuBudget}; build parallelism: {resources.BuildParallelism}");
                await Console.Out.WriteLineAsync(
                    $"Queued permits: {resources.QueuedPermits}/{resources.QueuePermitLimit}; acquired leases: {resources.SuccessfulLeases}; failed leases: {resources.FailedLeases}");
            }
            else
            {
                await Console.Out.WriteLineAsync("Resource governance: disabled");
            }
        }

        if (args[0] is "status" or "queue")
        {
            foreach (HostScheduledOperation operation in status.Operations)
            {
                await Console.Out.WriteLineAsync(
                    $"{operation.State,-10} {operation.Domain,-10} permits={operation.RequestedPermits} {operation.WorkspaceId}/{operation.OperationId}");
            }
        }

        return 0;
    }
}