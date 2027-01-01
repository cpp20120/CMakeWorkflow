using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ApplicationFramework.BrokerContracts;
using ApplicationFramework.TestContracts;
using CMakeWorkflow.PluginSdk;
using Microsoft.ServiceHub.Framework;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Framework.ServiceBroker.Tests;

internal static class PluginBrokerIntegrationTests
{
    internal static async Task RunAsync(CancellationToken cancellationToken)
    {
        ProbeEvents.Clear();
        WeakReference context = await ExerciseAsync(cancellationToken);
        Check(ProbeEvents.Snapshot().Contains("stop:a", StringComparer.Ordinal) &&
            ProbeEvents.Snapshot().Contains("module-dispose:a", StringComparer.Ordinal), "Plugin stopped after broker revocation");
        for (int attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(50, cancellationToken);
        }

        Check(!context.IsAlive, "Broker proxies and shared contract calls do not root the plugin ALC");
        Console.WriteLine("Plugin session ServiceHub bridge, mutual TLS loopback and collectible unload PASS");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseAsync(CancellationToken cancellationToken)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "plugins", "a", "ApplicationFramework.PluginA.dll");
        Version version = new(1, 0);
        PluginModuleCatalog catalog = PluginModuleCatalog.Discover([new(new ModuleDescriptor("a", version, version, []), path)], [typeof(IPluginProbe).Assembly]);
        Check(ProbeEvents.Snapshot().Length == 0, "Discovery does not activate the advertised plugin");
        await using PluginModuleSession session = await catalog.ActivateAsync("a", cancellationToken);
        TraceSource trace = new("PluginBrokerIntegration");
        WeakReference? context = null;
        int activations = 0;
        ServiceJsonRpcDescriptor descriptor = new(new ServiceMoniker("test.plugin-version", version),
            ServiceJsonRpcDescriptor.Formatters.MessagePack, ServiceJsonRpcDescriptor.MessageDelimiters.BigEndianInt32LengthHeader);
        BinaryServiceOffer offer = new(descriptor, (_, _, _, _) =>
        {
            _ = Interlocked.Increment(ref activations);
            return new ValueTask<object?>(new PluginVersionFacade(session, loadContext => context = new WeakReference(loadContext)));
        }, AllowExternal: true);
        HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        _ = ApplicationComposition.Configure(builder, [new BrokerModule(offer, trace)]);
        using IHost application = builder.Build();
        await application.StartAsync(cancellationToken);
        BinaryBroker broker = application.Services.GetRequiredService<BinaryBroker>();

        try
        {
            Check(activations == 0, "Plugin service facade remains lazy");
            using (ServiceBrokerClient client = new(broker.Local))
            {
                using ServiceBrokerClient.Rental<IPluginVersionRpc> rental = await client.GetProxyAsync<IPluginVersionRpc>(descriptor, cancellationToken);
                Check(rental.Proxy is not null && await rental.Proxy.ReadVersionAsync(cancellationToken) == "1.0.0.0", "Local versioned plugin service");
            }

            // The caller, not BinaryBroker, authenticates the transport before admission.
            using X509Certificate2 serverCertificate = CreateCertificate("localhost");
            using X509Certificate2 clientCertificate = CreateCertificate("plugin-client");
            byte[] expectedServer = serverCertificate.GetCertHash(HashAlgorithmName.SHA256);
            byte[] expectedClient = clientCertificate.GetCertHash(HashAlgorithmName.SHA256);
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using TcpClient peer = new(AddressFamily.InterNetwork);
            Task connect = peer.ConnectAsync(IPAddress.Loopback, port, cancellationToken).AsTask();
            using TcpClient accepted = await listener.AcceptTcpClientAsync(cancellationToken);
            await connect;
            await using SslStream server = new(accepted.GetStream(), false, (_, cert, _, _) => IsPinned(cert, expectedClient));
            await using SslStream clientStream = new(peer.GetStream(), false, (_, cert, _, _) => IsPinned(cert, expectedServer));
            Task serverHandshake = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = serverCertificate,
                ClientCertificateRequired = true,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, cancellationToken);
            await clientStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ClientCertificates = [clientCertificate],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, cancellationToken);
            await serverHandshake;
            Check(server.IsMutuallyAuthenticated && clientStream.IsMutuallyAuthenticated, "Caller authenticated both TLS peers");

            Task serving = broker.ServeAsync(server, [descriptor.Moniker], cancellationToken);
            await using (RemoteServiceBroker remote = await BinaryBroker.ConnectAsync(clientStream, cancellationToken))
            {
                using ServiceBrokerClient client = new(remote);
                using ServiceBrokerClient.Rental<IPluginVersionRpc> rental = await client.GetProxyAsync<IPluginVersionRpc>(descriptor, cancellationToken);
                Check(rental.Proxy is not null && await rental.Proxy.ReadVersionAsync(cancellationToken) == "1.0.0.0", "Remote plugin service over authenticated TCP/TLS");
                Check(await remote.GetPipeAsync(new ServiceMoniker(descriptor.Moniker.Name, new Version(2, 0)), cancellationToken: cancellationToken) is null,
                    "Unapproved version must not activate a plugin facade");
            }

            await serving.WaitAsync(cancellationToken);
            Check(activations == 2, "Exactly two approved service acquisitions");
            Check(ProbeEvents.Snapshot().Count(value => value == "scope-dispose:a") == 2, "Each broker call releases its plugin DI scope");
            return context ?? throw new UnreachableException("Plugin context was not observed.");
        }
        finally
        {
            broker.Dispose();
            await application.StopAsync(CancellationToken.None);
            trace.Close();
        }
    }

    private static X509Certificate2 CreateCertificate(string name)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
    }

    private static bool IsPinned(X509Certificate? certificate, byte[] expected) => certificate is not null &&
        CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), expected);

    private static void Check(bool success, string description)
    {
        if (!success)
        {
            throw new UnreachableException(description);
        }
    }

    private sealed class BrokerModule(BinaryServiceOffer offer, TraceSource trace) : IApplicationModule
    {
        public ModuleDescriptor Descriptor { get; } = new("broker", new Version(1, 0), new Version(1, 0), []);

        public void Configure(IHostApplicationBuilder builder) =>
            _ = builder.Services.AddSingleton(_ => new BinaryBroker([offer], trace));
    }

    // Only the default-context facade owns the session reference. No plugin object or Type escapes the scoped call.
    private sealed class PluginVersionFacade(PluginModuleSession session, Action<AssemblyLoadContext?> observeContext) : IPluginVersionRpc
    {
        public async Task<string> ReadVersionAsync(CancellationToken cancellationToken)
        {
            string? result = null;
            await session.InvokeAsync<IPluginProbe>("a", (probe, _) =>
            {
                observeContext(AssemblyLoadContext.GetLoadContext(probe.GetType().Assembly));
                result = probe.PrivateVersion;
                return Task.CompletedTask;
            }, cancellationToken);
            return result ?? throw new UnreachableException("Missing version.");
        }
    }
}
