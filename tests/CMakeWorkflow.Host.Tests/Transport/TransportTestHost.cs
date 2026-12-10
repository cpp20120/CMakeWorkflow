using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Host.Tests.Transport;

internal sealed class TransportTestHost : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(90));
    private readonly Task server;
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "cmwr-" + Guid.NewGuid().ToString("N")[..10]);
    public string Endpoint { get; }

    public TransportTestHost(bool managedLifetime = false, HostResourceOptions? resources = null)
    {
        if (managedLifetime && resources is not null)
        {
            throw new ArgumentException("Managed lifetime reads resources from its configuration.", nameof(resources));
        }
        _ = Directory.CreateDirectory(Root);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Endpoint = OperatingSystem.IsWindows()
            ? @"\\.\pipe\cmakeworkflow-" + Guid.NewGuid().ToString("N")
            : Path.Combine(Root, "host.sock");
        server = managedLifetime
            ? CMakeWorkflow.Host.HostCommand.ExecuteAsync(["serve", "--endpoint", Endpoint], lifetime.Token)
            : HostServer.RunAsync(Endpoint, null, lifetime.Token, resources);
    }

    public async Task ReadyAsync(CancellationToken ct)
    {
        while (true)
        {
            if (server.IsCompleted)
            {
                await server;
            }

            try
            {
                await using CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectAsync(new(Endpoint, Root), ct);
                return;
            }
            catch (System.Net.Sockets.SocketException)
            {
                await Task.Delay(20, ct);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try { await server.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally
        {
            lifetime.Dispose();
            Directory.Delete(Root, true);
        }
    }
}