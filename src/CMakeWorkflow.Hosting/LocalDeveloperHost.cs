using System.Diagnostics;
using System.Net.Sockets;
using CMakeWorkflow.Client;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Host.Transport;
using HostEcosystemServices = CMakeWorkflow.Host.Sessions.HostEcosystemServices;
using HostOperationComposition = CMakeWorkflow.Host.Workflows.HostOperationComposition;
using CMakeWorkflow.Tooling.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CMakeWorkflow.Developer;

/// <summary>Owns an in-process local Host and a Client SDK connection. Durable evidence remains in the workspace.</summary>
public sealed class LocalDeveloperHost : IAsyncDisposable
{
    private readonly DirectoryInfo transportDirectory;
    private readonly CancellationTokenSource lifetime;
    private readonly Task listener;

    private LocalDeveloperHost(DirectoryInfo transportDirectory, CancellationTokenSource lifetime, Task listener,
        CMakeWorkflowClient client)
    {
        this.transportDirectory = transportDirectory;
        this.lifetime = lifetime;
        this.listener = listener;
        Client = client;
    }

    public CMakeWorkflowClient Client { get; }

    public static Task<LocalDeveloperHost> OpenAsync(string workspace, CancellationToken ct = default) =>
        OpenCoreAsync(workspace, null, ct);

    /// <summary>Opens an embedded Host borrowing the caller's diagnostic logger factory.</summary>
    /// <remarks>The caller retains the factory until this Host has been disposed.</remarks>
    public static Task<LocalDeveloperHost> OpenAsync(ILoggerFactory loggerFactory, string workspace,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        return OpenCoreAsync(workspace, loggerFactory, ct);
    }

    private static async Task<LocalDeveloperHost> OpenCoreAsync(string workspace, ILoggerFactory? loggerFactory,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string root = Path.GetFullPath(workspace);
        DirectoryInfo transportDirectory = Directory.CreateTempSubdirectory("cmwf-dev-");
        CancellationTokenSource lifetime = new();
        string endpoint = OperatingSystem.IsWindows()
            ? @"\\.\pipe\cmakeworkflow-" + Guid.NewGuid().ToString("N")
            : Path.Combine(transportDirectory.FullName, "host.sock");
        Task listener = RunServerAsync(endpoint, loggerFactory, lifetime.Token);
        try
        {
            while (!listener.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectAsync(new(endpoint, root), ct);
                    return new(transportDirectory, lifetime, listener, client);
                }
                catch (SocketException)
                {
                    await Task.Delay(20, ct);
                }
            }

            await listener;
            throw new IOException("The local Host stopped before initialization.");
        }
        catch
        {
            await ShutdownAsync(transportDirectory, lifetime, listener);
            throw;
        }
    }

    private static async Task RunServerAsync(string endpoint, ILoggerFactory? loggerFactory, CancellationToken ct)
    {
        using IHost host = HostApplicationComposition.CreateBuilder(borrowedLogger: loggerFactory).Build();
        await HostServer.RunAsync(endpoint, null, ct,
            loggerFactory: host.Services.GetRequiredService<ILoggerFactory>(),
            createTooling: host.Services.GetRequiredService<Func<string, ToolingService>>(),
            operations: host.Services.GetRequiredService<HostOperationComposition>(),
            ecosystems: host.Services.GetRequiredService<HostEcosystemServices>());
    }

    /// <summary>Waits for a finalized report or the end of scheduling by this local Host.</summary>
    /// <remarks>An inactive unfinalized operation retains its durable recovery state.</remarks>
    public async Task<OperationOverview> WaitForOperationAsync(string operationId, CancellationToken ct = default)
    {
        bool cancellationSignaled = false;
        while (true)
        {
            OperationOverview overview = await Client.Operations.GetOverviewAsync(operationId, ct);
            if (overview.IsFinalized || overview.IsScheduledOnHost == false)
            {
                return overview;
            }

            if (!cancellationSignaled && overview.Operation.State == "cancel_requested")
            {
                // Another embedded Host can persist the first request. Signal the owner using its committed revision.
                _ = await Client.Operations.GetHandle(operationId).RequestCancellationAsync(1, ct);
                cancellationSignaled = true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
        }
    }

    /// <summary>Waits for an owned workflow to settle, requesting bounded cleanup if the caller cancels.</summary>
    /// <remarks>Only call this for an operation submitted under the caller's authority to this owned Host.
    /// Unlike observing a remote handle, cancellation of the caller requests cancellation of the durable operation.
    /// An unfinalized operation retains recovery state and is not reported as success.</remarks>
    public async Task<OperationOverview> ObserveOwnedWorkflowAsync(string operationId, CancellationToken ct = default)
    {
        OperationOverview overview;
        try
        {
            overview = await WaitForOperationAsync(operationId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(15));
            WorkflowOperation operation = Client.Operations.GetHandle(operationId);
            RecoverySnapshot recovery = await operation.InspectRecoveryAsync(cleanup.Token);
            _ = await operation.RequestCancellationAsync(recovery.Revision, cleanup.Token);
            _ = await WaitForOperationAsync(operationId, cleanup.Token);
            throw;
        }

        if (overview.IsFinalized)
        {
            _ = await ObserveHistoryAsync(operationId, TimeSpan.FromSeconds(10), ct);
        }

        return overview;
    }

    /// <summary>Observes Host indexing until it settles or the requested observation interval elapses.</summary>
    public async Task<HistoryIndexStatus> ObserveHistoryAsync(string operationId, TimeSpan observationInterval,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(observationInterval, TimeSpan.Zero);
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            HistoryIndexStatus status = await Client.History.GetIndexStatusAsync(operationId, ct);
            if (status.State is not (HistoryIndexState.Pending or HistoryIndexState.Indexing) ||
                Stopwatch.GetElapsedTime(started) >= observationInterval)
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Client.DisposeAsync();
        }
        finally
        {
            await ShutdownAsync(transportDirectory, lifetime, listener);
        }
    }

    private static async Task ShutdownAsync(DirectoryInfo directory, CancellationTokenSource lifetime, Task listener)
    {
        try
        {
            await lifetime.CancelAsync();
            await listener;
        }
        finally
        {
            lifetime.Dispose();
            directory.Delete(recursive: true);
        }
    }
}