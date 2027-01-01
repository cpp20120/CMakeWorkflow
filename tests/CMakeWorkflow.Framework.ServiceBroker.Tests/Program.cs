using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using StreamJsonRpc;
using System.Diagnostics;
using CMakeWorkflow.Framework.ServiceBroker;
using Microsoft.ServiceHub.Framework;
using ApplicationFramework.BrokerContracts;
using CMakeWorkflow.Framework.ServiceBroker.Tests;
using Nerdbank.Streams;

using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
CancellationToken token = deadline.Token;
TraceSource trace = new("Framework.ServiceBroker.Tests");
ServiceJsonRpcDescriptor echo = Descriptor("test.echo", 1);
ServiceJsonRpcDescriptor excluded = Descriptor("test.excluded", 1);
ServiceJsonRpcDescriptor localOnly = Descriptor("test.local", 1);
ServiceJsonRpcDescriptor mismatched = new(echo.Moniker, ServiceJsonRpcDescriptor.Formatters.UTF8,
    ServiceJsonRpcDescriptor.MessageDelimiters.BigEndianInt32LengthHeader);
await AssertWireAsync(BinaryBroker.ControlDescriptor, token);
await AssertWireAsync(echo, token);
int activations = 0;
BinaryServiceOffer offer = new(echo, (_, _, _, _) =>
{
    _ = Interlocked.Increment(ref activations);
    return new ValueTask<object?>(new Echo());
}, AllowExternal: true);
try
{
    using BinaryBroker invalid = new([offer with { Descriptor = mismatched }], trace);
    throw new InvalidOperationException("JSON service was admitted.");
}
catch (ArgumentException)
{
    Console.WriteLine("JSON service rejected");
}
BinaryBroker broker = new([offer,
    new(excluded, (_, _, _, _) => new ValueTask<object?>(new Echo()), AllowExternal: true),
    new(localOnly, (_, _, _, _) => new ValueTask<object?>(new Echo()))], trace);
try
{
    Check(activations == 0, "Factory is lazy");
    using (ServiceBrokerClient client = new(broker.Local))
    {
        using ServiceBrokerClient.Rental<IEcho> rental = await client.GetProxyAsync<IEcho>(echo, token);
        Check(rental.Proxy is not null && await rental.Proxy.EchoAsync(23, token) == 23, "Local ServiceHub rental");
        Check(activations == 1, "Local factory activated");
    }
    using (ServiceBrokerClient client = new(broker.Local))
    {
        using ServiceBrokerClient.Rental<IEcho> wrongDescriptor = await client.GetProxyAsync<IEcho>(mismatched, token);
        Check(wrongDescriptor.Proxy is null, "Wrong descriptor rejected");
        using ServiceBrokerClient.Rental<IEcho> wrongVersion = await client.GetProxyAsync<IEcho>(Descriptor("test.echo", 2), token);
        Check(wrongVersion.Proxy is null, "Wrong version rejected");
    }
    (Stream clientStream, Stream serverStream) = FullDuplexStream.CreatePair();
    Task server = broker.ServeAsync(serverStream, [echo.Moniker, localOnly.Moniker], token);
    await using (RemoteServiceBroker remote = await BinaryBroker.ConnectAsync(clientStream, token))
    {
        using ServiceBrokerClient client = new(remote);
        using ServiceBrokerClient.Rental<IEcho> rental = await client.GetProxyAsync<IEcho>(echo, token);
        Check(rental.Proxy is not null && await rental.Proxy.EchoAsync(45, token) == 45, "Binary control and service through real ServiceHub relay");
        Check(await remote.GetPipeAsync(excluded.Moniker, cancellationToken: token) is null, "External service not approved for peer");
        Check(await remote.GetPipeAsync(localOnly.Moniker, cancellationToken: token) is null, "Local-only service denied even when requested");
        Check(await remote.GetPipeAsync(Descriptor("test.echo", 2).Moniker, cancellationToken: token) is null, "External version exact match");
        Check(await remote.GetPipeAsync(FrameworkServices.Authorization.Moniker, cancellationToken: token) is null, "Intrinsic JSON authorization not exposed");
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        try
        {
            using ServiceBrokerClient canceledClient = new(broker.Local);
            using ServiceBrokerClient.Rental<IEcho> canceledRental = await canceledClient.GetProxyAsync<IEcho>(echo, canceled.Token);
            throw new InvalidOperationException("Cancellation ignored.");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Cancellation honored");
        }
    }
    await server.WaitAsync(token);
    Check(activations == 2, "Denied requests did not activate services");
    (Stream secondClient, Stream secondServer) = FullDuplexStream.CreatePair();
    Task secondConnection = broker.ServeAsync(secondServer, [echo.Moniker], token);
    await using (RemoteServiceBroker remote = await BinaryBroker.ConnectAsync(secondClient, token))
    {
        using (ServiceBrokerClient client = new(ServiceBrokerAggregator.NonDisposable(remote)))
        {
            using ServiceBrokerClient.Rental<IEcho> rental = await client.GetProxyAsync<IEcho>(echo, token);
            Check(rental.Proxy is not null && await rental.Proxy.EchoAsync(88, token) == 88, "Second connection activation");
        }
        broker.Dispose();
        try
        {
            await secondConnection.WaitAsync(token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Console.WriteLine("Broker revocation canceled connection");
        }
        await remote.Completion.WaitAsync(token);
    }
    try
    {
        _ = broker.Local;
        throw new InvalidOperationException("Disposed broker still admits new requests.");
    }
    catch (ObjectDisposedException)
    {
        Console.WriteLine("Disposed broker rejects new local acquisitions");
    }
    await PluginBrokerIntegrationTests.RunAsync(token);
    Console.WriteLine("Service broker: PASS");
}
finally
{
    broker.Dispose();
    trace.Close();
}

static async Task AssertWireAsync(ServiceRpcDescriptor descriptor, CancellationToken token)
{
    (IDuplexPipe writer, IDuplexPipe reader) = FullDuplexStream.CreatePipePair();
    using ServiceRpcDescriptor.RpcConnection connection = descriptor.ConstructRpcConnection(writer);
    JsonRpc rpc = connection switch
    {
        ServiceJsonRpcDescriptor.JsonRpcConnection normal => normal.JsonRpc,
        ServiceJsonRpcPolyTypeDescriptor.JsonRpcConnection poly => poly.JsonRpc,
        _ => throw new InvalidOperationException("Unexpected RPC connection"),
    };
    connection.StartListening();
    await rpc.NotifyAsync("wireProbe", 42).WaitAsync(token);
    ReadResult header = await reader.Input.ReadAtLeastAsync(4, token);
    int length = BinaryPrimitives.ReadInt32BigEndian(header.Buffer.Slice(0, 4).ToArray());
    reader.Input.AdvanceTo(header.Buffer.GetPosition(4));
    Check(length is > 0 and < 4096, "Big endian length header");
    ReadResult payload = await reader.Input.ReadAtLeastAsync(length, token);
    MessagePack.MessagePackReader parser = new(payload.Buffer.Slice(0, length));
    Check(parser.ReadMapHeader() > 0, "Frame payload is a MessagePack protocol map");
    reader.Input.AdvanceTo(payload.Buffer.GetPosition(length));
    await reader.Input.CompleteAsync();
    await reader.Output.CompleteAsync();
}

static ServiceJsonRpcDescriptor Descriptor(string name, int major) => new(new ServiceMoniker(name, new Version(major, 0)),
    ServiceJsonRpcDescriptor.Formatters.MessagePack, ServiceJsonRpcDescriptor.MessageDelimiters.BigEndianInt32LengthHeader);

static void Check(bool condition, string description)
{
    if (!condition)
    {
        throw new InvalidOperationException(description);
    }
    Console.WriteLine(description);
}

