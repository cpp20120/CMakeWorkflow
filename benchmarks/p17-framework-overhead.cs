#:property PublishAot=false
#:property PublishTrimmed=false
#:property PublishSingleFile=false
#:project ../tests/fixtures/application-framework/BrokerContracts/BrokerContracts.csproj
#:project ../src/CMakeWorkflow.Framework/CMakeWorkflow.Framework.csproj
#:project ../src/CMakeWorkflow.Framework.ServiceBroker/CMakeWorkflow.Framework.ServiceBroker.csproj
#:project ../tests/fixtures/application-framework/Contracts/Contracts.csproj
using System.Diagnostics;
using ApplicationFramework.BrokerContracts;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ApplicationFramework.TestContracts;
using CMakeWorkflow.Framework;
using CMakeWorkflow.Framework.ServiceBroker;
using CMakeWorkflow.PluginSdk;
using Microsoft.ServiceHub.Framework;
using Nerdbank.Streams;

using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
CancellationToken ct = deadline.Token;
ServiceJsonRpcDescriptor descriptor = new(new ServiceMoniker("benchmark.echo", new Version(1, 0)),
    ServiceJsonRpcDescriptor.Formatters.MessagePack, ServiceJsonRpcDescriptor.MessageDelimiters.BigEndianInt32LengthHeader);
TraceSource trace = new("P17.FrameworkBenchmark");
using BinaryBroker broker = new([new(descriptor, (_, _, _, _) => new ValueTask<object?>(new BenchmarkEcho()), AllowExternal: true)], trace);
if (args is ["--peer"])
{
    await using Stream input = Console.OpenStandardInput();
    await using Stream output = Console.OpenStandardOutput();
    await broker.ServeAsync(FullDuplexStream.Splice(input, output), [descriptor.Moniker], ct);
    return;
}

string plugin = Path.GetFullPath(args[0]);
Version version = new(1, 0);
ModuleDescriptor registration = new("a", version, version, []);
PluginModuleCatalog Discover() => PluginModuleCatalog.Discover([new(registration, plugin)], [typeof(IPluginProbe).Assembly]);
Console.WriteLine("operation,iteration,milliseconds");
#if P17
if (args is [_, "--metadata"])
{
    for (int i = -10; i < 100; i++)
    {
        long start = Stopwatch.GetTimestamp();
        PluginModuleCatalog result = PluginModuleCatalog.DiscoverAssemblies([plugin], [typeof(IPluginProbe).Assembly]);
        if (result.Graph.Ordered.Count != 1)
        {
            throw new InvalidOperationException("Metadata discovery failed");
        }
        Record("metadata-discovery", i, start);
    }
    return;
}
#endif
for (int i = -10; i < 100; i++)
{
    long start = Stopwatch.GetTimestamp();
    PluginModuleCatalog result = Discover();
    if (result.Graph.Ordered.Count != 1)
    {
        throw new InvalidOperationException("Explicit discovery failed");
    }
    Record("explicit-discovery", i, start);
}
for (int i = -2; i < 12; i++)
{
    ProbeEvents.Clear();
    PluginModuleCatalog catalog = Discover();
    long start = Stopwatch.GetTimestamp();
    WeakReference context = await ActivateAndDrainAsync(catalog, i, start, ct);
    long collect = Stopwatch.GetTimestamp();
    for (int attempt = 0; attempt < 30 && context.IsAlive; attempt++)
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        await Task.Delay(1, ct);
    }
    if (context.IsAlive)
    {
        throw new InvalidOperationException("Plugin did not unload");
    }
    Record("collectible-gc", i, collect);
}
await MeasureCallsAsync("broker-local", broker.Local);
string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing benchmark executable");
ProcessStartInfo launch = new(executable) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
{
    launch.ArgumentList.Add(typeof(BenchmarkEcho).Assembly.Location);
}
launch.ArgumentList.Add("--peer");
using (Process child = Process.Start(launch) ?? throw new InvalidOperationException("Cannot launch IPC peer"))
{
    try
    {
        long connect = Stopwatch.GetTimestamp();
        await using (RemoteServiceBroker remote = await BinaryBroker.ConnectAsync(FullDuplexStream.Splice(child.StandardOutput.BaseStream, child.StandardInput.BaseStream), ct))
        {
            Record("broker-ipc-connect", 0, connect);
            await MeasureCallsAsync("broker-ipc", remote);
        }
        child.StandardInput.Close();
        await child.WaitForExitAsync(ct);
        if (child.ExitCode != 0)
        {
            throw new InvalidOperationException("IPC peer failed");
        }
    }
    finally
    {
        if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(CancellationToken.None); }
    }
}
using X509Certificate2 serverCertificate = CreateCertificate("localhost", true);
using X509Certificate2 clientCertificate = CreateCertificate("benchmark-client", false);
byte[] serverPin = serverCertificate.GetCertHash(HashAlgorithmName.SHA256);
byte[] clientPin = clientCertificate.GetCertHash(HashAlgorithmName.SHA256);
using TcpListener listener = new(IPAddress.Loopback, 0);
listener.Start();
using TcpClient clientPeer = new(AddressFamily.InterNetwork);
Task connectPeer = clientPeer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct).AsTask();
using TcpClient serverPeer = await listener.AcceptTcpClientAsync(ct);
await connectPeer;
await using SslStream server = new(serverPeer.GetStream(), false, (_, cert, _, _) => Pinned(cert, clientPin));
await using SslStream client = new(clientPeer.GetStream(), false, (_, cert, _, _) => Pinned(cert, serverPin));
long handshake = Stopwatch.GetTimestamp();
await Task.WhenAll(server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = serverCertificate, ClientCertificateRequired = true, CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, ct),
    client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", ClientCertificates = [clientCertificate], CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, ct));
if (!server.IsMutuallyAuthenticated || !client.IsMutuallyAuthenticated)
{
    throw new InvalidOperationException("Missing mutual TLS");
}
Record("broker-tls-handshake", 0, handshake);
await Task.WhenAll(broker.ServeAsync(server, [descriptor.Moniker], ct), MeasureTlsAsync(client));
trace.Close();

async Task MeasureTlsAsync(Stream transport)
{
    long brokerConnect = Stopwatch.GetTimestamp();
    await using RemoteServiceBroker remote = await BinaryBroker.ConnectAsync(transport, ct);
    Record("broker-tls-connect", 0, brokerConnect);
    await MeasureCallsAsync("broker-mtls", remote);
}

async Task MeasureCallsAsync(string name, IServiceBroker service)
{
    using ServiceBrokerClient rentals = new(ServiceBrokerAggregator.NonDisposable(service));
    long start = Stopwatch.GetTimestamp();
    using ServiceBrokerClient.Rental<IEcho> rental = await rentals.GetProxyAsync<IEcho>(descriptor, ct);
    Record(name + "-rental", 0, start);
    IEcho proxy = rental.Proxy ?? throw new InvalidOperationException("Service rental unavailable");
    for (int i = -20; i < 200; i++)
    {
        start = Stopwatch.GetTimestamp();
        int result = await proxy.EchoAsync(i, ct);
        if (result != i)
        {
            throw new InvalidOperationException("Wrong echo response");
        }
        Record(name + "-call", i, start);
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static async Task<WeakReference> ActivateAndDrainAsync(PluginModuleCatalog catalog, int i, long start, CancellationToken ct)
{
    WeakReference? context = null;
    await using PluginModuleSession session = await catalog.ActivateAsync("a", ct);
    Record("plugin-activate", i, start);
    await session.InvokeAsync<IPluginProbe>("a", (probe, _) =>
    {
        if (probe.PrivateVersion != "1.0.0.0")
        {
            throw new InvalidOperationException("Wrong private dependency");
        }
        context = new WeakReference(AssemblyLoadContext.GetLoadContext(probe.GetType().Assembly));
        return Task.CompletedTask;
    }, ct);
    start = Stopwatch.GetTimestamp();
    await session.DisposeAsync();
    Record("plugin-drain-unload-request", i, start);
    return context ?? throw new InvalidOperationException("Missing collectible context");
}
static void Record(string operation, int iteration, long start)
{
    double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    if (iteration >= 0)
    {
        Console.WriteLine(FormattableString.Invariant($"{operation},{iteration},{milliseconds:R}"));
    }
}
static bool Pinned(X509Certificate? certificate, byte[] hash) => certificate is not null &&
    CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), hash);
static X509Certificate2 CreateCertificate(string name, bool server)
{
    using RSA key = RSA.Create(2048);
    CertificateRequest request = new($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")], true));
    SubjectAlternativeNameBuilder alternative = new(); alternative.AddDnsName(name); request.CertificateExtensions.Add(alternative.Build());
    return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
}
internal sealed class BenchmarkEcho : IEcho
{
    public Task<int> EchoAsync(int value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(value);
    }
}
