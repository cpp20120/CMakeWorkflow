using CMakeWorkflow.Core.Authority;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using CMakeWorkflow.Host.Provisioning;
using CMakeWorkflow.Host.Sessions;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Tooling.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StreamJsonRpc;

namespace CMakeWorkflow.Host.Transport;

/// <summary>Hosts initialized RPC sessions and shared durable execution coordinators.</summary>
public static class HostServer
{
    /// <summary>Serves one private Host over binary standard input/output.</summary>
    /// <remarks>
    /// The private coordinator belongs to the channel: EOF/disconnect cancels execution and drains cleanup before exit.
    /// Durable records can survive, but active execution does not outlive this private Host.
    /// This raw overload does not configure diagnostic providers; use the logger-factory overload to enable logging.
    /// </remarks>
    public static Task RunStdioAsync(Stream input, Stream output, CancellationToken ct) =>
        RunStdioAsync(input, output, null, ct);

    /// <summary>Serves a private RPC channel with a caller-owned diagnostic logger factory.</summary>
    public static Task RunStdioAsync(ILoggerFactory loggerFactory, Stream input, Stream output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        return RunStdioAsync(input, output, null, ct, loggerFactory);
    }

    internal static Task RunStdioAsync(Stream input, Stream output, IWorkspaceAdministration? administration,
        CancellationToken ct, ILoggerFactory? loggerFactory = null, Func<string, ToolingService>? createTooling = null,
        HostOperationComposition? operations = null, HostEcosystemServices? ecosystems = null) =>
        StdioHostServer.RunAsync(input, output, administration, loggerFactory ?? NullLoggerFactory.Instance, createTooling, operations, ecosystems, ct);

    /// <summary>Serves a persistent local Host with at most 16 simultaneous clients.</summary>
    /// <remarks>
    /// Each connection owns and drains its request/session work on disconnect. Durable execution belongs to the shared Host
    /// coordinator and survives an individual client disconnect. Host shutdown cancels that coordinator and drains its tasks.
    /// The server owns listener/client streams and endpoint cleanup; ledger records and results remain for recovery.
    /// This raw overload does not configure diagnostic providers; use the logger-factory overload to enable logging.
    /// </remarks>
    /// <param name="endpoint">Validated current-user named pipe or absolute Unix socket endpoint.</param>
    /// <param name="ct">Host lifetime token, distinct from request and connection cancellation.</param>
    public static Task RunAsync(string endpoint, CancellationToken ct) => RunAsync(endpoint, null, ct);

    /// <summary>Serves a local Host with a caller-owned diagnostic logger factory.</summary>
    /// <remarks>The caller retains the factory until the returned task has drained.</remarks>
    public static Task RunAsync(ILoggerFactory loggerFactory, string endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        return RunAsync(endpoint, null, ct, loggerFactory: loggerFactory);
    }

    internal static async Task RunAsync(string endpoint, IWorkspaceAdministration? administration, CancellationToken ct,
        HostResourceOptions? resources = null, ILoggerFactory? loggerFactory = null,
        Func<string, ToolingService>? createTooling = null, HostOperationComposition? operations = null, HostEcosystemServices? ecosystems = null)
    {
        ILoggerFactory logging = loggerFactory ?? NullLoggerFactory.Instance;
        ILogger logger = logging.CreateLogger(typeof(HostServer));
        using CancellationTokenSource shutdownHost = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = shutdownHost.Token;
        // Max 16 active clients; request lifetimes are tied to their connection.
        ConcurrentDictionary<long, Task> clients = new();
        using SemaphoreSlim slots = new(16);
        using FixCoordinator fixes = new();
        using HostResourceGovernor? governor = resources is null ? null : new(resources);
        using DurableExecutionCoordinator executions = new(governor, ct, logging, operations: operations);
        // Raw HostServer API callers retain a self-contained compatibility path.
        // Application roots instead supply their DI-owned downloader and installer.
        using HttpClient? downloads = createTooling is null ? VerifiedCMakeInstaller.CreateDownloadClient() : null;
        Func<string, ToolingService> tooling = createTooling ?? CreateToolingFactory(new VerifiedCMakeInstaller(downloads));
        long next = 0;

        async Task ServeAsync(Stream stream, long id)
        {
            try
            {
                using (stream)
                using (CancellationTokenSource disconnected = CancellationTokenSource.CreateLinkedTokenSource(ct))
                using (JsonRpc rpc = HostConnection.Create(stream))
                {
                    HostRuntimeLog.ConnectionAccepted(logger, id);
                    using DoctorSession session = new(
                        tooling,
                        value => rpc.NotifyAsync("tooling/progress", value), disconnected.Token,
                        fixes, value => rpc.NotifyAsync("tooling/fixProgress", value), durableExecutions: executions)
                    {
                        WorkspaceAdministration = administration,
                        EcosystemServices = ecosystems
                    };
                    rpc.AddLocalRpcTarget(RpcTargetMetadata.FromShape<Protocol.IHostRpc>(), session, null);
                    rpc.Disconnected += (_, _) => disconnected.Cancel();
                    using CancellationTokenRegistration shutdown = ct.Register(rpc.Dispose);
                    rpc.StartListening();
                    try
                    {
                        await rpc.Completion;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        HostRuntimeLog.ConnectionEnded(logger, id, error);
                    }
                    finally
                    {
                        await disconnected.CancelAsync();
                        await session.DrainAsync();
                    }
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                HostRuntimeLog.SessionFailed(logger, id, error);
            }
            finally
            {
                _ = clients.TryRemove(id, out _);
                _ = slots.Release();
            }
        }

        // The accept loop owns a pending stream until registration succeeds.
        // Clearing the ref transfers it to ServeAsync, which releases it on disconnect.
        void Accept<TStream>(ref TStream? pending) where TStream : Stream
        {
            TStream stream = pending ?? throw new ArgumentNullException(nameof(pending));
            long id = Interlocked.Increment(ref next);
            // The gate prevents synchronous completion before the task is registered.
            TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            clients[id] = Task.Run(async () =>
            {
                await start.Task;
                await ServeAsync(stream, id);
            }, CancellationToken.None);
            pending = null;
            start.SetResult();
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                string name = LocalTransport.PipeName(endpoint);
                // Exclusive process lock prevents another Host joining this pipe's server pool.
                string lockDirectory =
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "CMakeWorkflow", "host");
                _ = Directory.CreateDirectory(lockDirectory);
                using FileStream ownership = new(Path.Combine(lockDirectory, name + ".lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                bool announced = false;
                while (!ct.IsCancellationRequested)
                {
                    await slots.WaitAsync(ct);
                    try
                    {
                        if (!announced)
                        {
                            HostRuntimeLog.ListenerStarting(logger, endpoint);
                            announced = true;
                        }

                        NamedPipeServerStream? pipe = await WaitForClientPipeAsync(name, ct);
                        try
                        {
                            Accept(ref pipe); // Transfer only after the worker is registered.
                        }
                        finally
                        {
                            if (pipe is not null)
                            {
                                await pipe.DisposeAsync();
                            }
                        }
                    }
                    catch
                    {
                        _ = slots.Release();
                        throw;
                    }
                }
            }
            else
            {
                LocalTransport.ValidateUnixEndpoint(endpoint);
                using Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(endpoint));
                try
                {
                    File.SetUnixFileMode(endpoint, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    listener.Listen(16);
                    HostRuntimeLog.ListenerBound(logger, endpoint);
                    while (!ct.IsCancellationRequested)
                    {
                        await slots.WaitAsync(ct);
                        try
                        {
                            NetworkStream? stream = await AcceptSocketAsync(listener, ct);
                            try
                            {
                                Accept(ref stream); // Transfer only after the worker is registered.
                            }
                            finally
                            {
                                if (stream is not null)
                                {
                                    await stream.DisposeAsync();
                                }
                            }
                        }
                        catch
                        {
                            _ = slots.Release();
                            throw;
                        }
                    }
                }
                finally
                {
                    File.Delete(endpoint);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            await shutdownHost.CancelAsync();
            await Task.WhenAll(clients.Values);
            await executions.DrainAsync();
            HostRuntimeLog.HostDrained(logger, endpoint);
        }
    }

    // The workspace path is a runtime input, not a root DI service.
    internal static Func<string, ToolingService> CreateToolingFactory(ICMakeInstaller installer) =>
        workspace => new ToolingService(new SystemToolingRuntime(workspace), installer);

    // These factories dispose an unaccepted resource on failure and transfer it only on success.
    // The caller transfers the successful result to ServeAsync, which owns its disposal.
    private static Task<NamedPipeServerStream> WaitForClientPipeAsync(string name, CancellationToken ct) =>
        WaitForClientPipeAsync(() => new NamedPipeServerStream(name, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly), ct);

    // ConnectNamedPipe can report ERROR_NO_DATA (232) if a client connects
    // and closes before the accept is issued. This is not a listener failure.
    // Retry with a fresh instance while retaining the pending accept's slot.
    internal static async Task<NamedPipeServerStream> WaitForClientPipeAsync(
        Func<NamedPipeServerStream> createPipe, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            NamedPipeServerStream pipe = createPipe();
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                return pipe;
            }
            catch (IOException error) when (IsAbandonedPipeClient(error))
            {
                await pipe.DisposeAsync();
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
        }
    }

    internal static bool IsAbandonedPipeClient(IOException error) =>
        error.HResult == unchecked((int)0x800700E8); // HRESULT_FROM_WIN32(ERROR_NO_DATA)

    private static async Task<NetworkStream> AcceptSocketAsync(Socket listener, CancellationToken ct)
    {
        Socket socket = await listener.AcceptAsync(ct);
        try
        {
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}