using System.Net.Sockets;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static class PersistentHostLifetimeTests
{
    internal static async Task RunAsync()
    {
        VerifyCompositionBoundary();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using TransportTestHost host = new(managedLifetime: true);
        await host.ReadyAsync(deadline.Token);

        // The same daemon serves independently initialized connections.
        await using (CMakeWorkflowClient first = await CMakeWorkflowClient.ConnectAsync(
                         new(host.Endpoint, host.Root), deadline.Token))
        await using (CMakeWorkflowClient second = await CMakeWorkflowClient.ConnectAsync(
                         new(host.Endpoint, host.Root), deadline.Token))
        {
            await VerifyCollisionAsync(host.Endpoint, deadline.Token);
        }

        // A failed second daemon must not tear down the first daemon's endpoint.
        await host.ReadyAsync(deadline.Token);
        // TransportTestHost disposal cancels and waits for the managed Host to drain.
    }

    private static void VerifyCompositionBoundary()
    {
        System.Reflection.Assembly runtime = typeof(Host.Transport.HostServer).Assembly;
        System.Reflection.Assembly composition = typeof(HostCommand).Assembly;
        if (composition != typeof(Developer.LocalDeveloperHost).Assembly || composition == runtime ||
            runtime.GetReferencedAssemblies().Any(reference => reference.Name is
                "CMakeWorkflow.Hosting" or "CMakeWorkflow.Framework" or "CMakeWorkflow.PluginSdk" or
                "Microsoft.Extensions.Hosting" or
                "Microsoft.Extensions.Hosting.Abstractions" or "Microsoft.Extensions.Hosting.WindowsServices" or
                "Microsoft.Extensions.Logging" or "Microsoft.Extensions.Logging.Console" or
                "Microsoft.Extensions.Configuration" or "Microsoft.Extensions.Configuration.Abstractions"))
        {
            throw new InvalidOperationException(
                "Host runtime must not own application composition or console providers.");
        }
    }

    private static async Task VerifyCollisionAsync(string endpoint, CancellationToken ct)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            _ = await HostCommand.ExecuteAsync(["serve", "--endpoint", endpoint], timeout.Token);
        }
        catch (Exception error) when (error is IOException or SocketException)
        {
            return;
        }

        throw new InvalidOperationException("A second persistent Host did not propagate its endpoint collision.");
    }
}