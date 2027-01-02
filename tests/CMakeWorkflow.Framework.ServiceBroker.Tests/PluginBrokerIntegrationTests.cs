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
            using X509Certificate2 serverCertificate = CreateCertificate("localhost", server: true);
            using X509Certificate2 clientCertificate = CreateCertificate("plugin-client", server: false);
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
            await AuthenticateBothAsync(server, clientStream, serverCertificate, clientCertificate, cancellationToken);
            Check(server.IsMutuallyAuthenticated && clientStream.IsMutuallyAuthenticated &&
                IsPinned(server.RemoteCertificate, expectedClient) && IsPinned(clientStream.RemoteCertificate, expectedServer),
                "Caller authenticated both TLS peers with exact certificate pins");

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

    private static async Task AuthenticateBothAsync(SslStream server, SslStream client,
        X509Certificate2 serverCertificate, X509Certificate2 clientCertificate, CancellationToken cancellationToken)
    {
        using CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task serverHandshake = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = serverCertificate,
            ClientCertificateRequired = true,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        }, handshake.Token);
        Task clientHandshake = client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ClientCertificates = [clientCertificate],
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        }, handshake.Token);

        // A Schannel credential error on the server must not be hidden by a client waiting for a handshake frame.
        Task first = await Task.WhenAny(serverHandshake, clientHandshake);
        if (!first.IsCompletedSuccessfully)
        {
            await handshake.CancelAsync();
        }

        await Task.WhenAll(serverHandshake, clientHandshake);
    }

    private static X509Certificate2 CreateCertificate(string name, bool server)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        OidCollection purposes = [new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")];
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purposes, true));
        SubjectAlternativeNameBuilder alternativeName = new();
        alternativeName.AddDnsName(name);
        request.CertificateExtensions.Add(alternativeName.Build());

        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        byte[] pfx = ephemeral.Export(X509ContentType.Pkcs12, password);
        try
        {
            // Schannel needs a usable stored key handle, not the in-memory RSA key
            // produced by CreateSelfSigned. No PersistKeySet or trust-store installation:
            // the returned disposable test certificate owns its temporary imported key.
            return X509CertificateLoader.LoadPkcs12(pfx, password, OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.DefaultKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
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
