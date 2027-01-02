using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using CMakeWorkflow.Framework;
using CMakeWorkflow.Framework.ServiceBroker;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.ServiceHub.Framework;
using Nerdbank.Streams;

namespace CMakeWorkflow.Commands;

internal sealed class ComponentBrokerModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("cmwf.cli.component-broker", new Version(1, 0), new Version(1, 0),
        [new(CliCommandModule.Metadata.Id, CliCommandModule.Metadata.Version)]);

    public void Configure(IHostApplicationBuilder builder)
    {
        _ = builder.Services.AddSingleton<IComponentCatalogService>(services => new ComponentCatalogFacade(services.GetRequiredService<ModuleCatalog>()));
        _ = builder.Services.AddSingleton<BinaryServiceOffer>(services => new(ComponentCatalogServiceContract.Descriptor,
            (_, _, _, _) => new ValueTask<object?>(services.GetRequiredService<IComponentCatalogService>()), AllowExternal: true));
        // Microsoft DI owns the broker, but the factory is lazy and ordinary commands never activate it.
        _ = builder.Services.AddSingleton(services => new BinaryBroker(services.GetServices<BinaryServiceOffer>(),
            new TraceSource("CMakeWorkflow.ComponentBroker")));
        _ = builder.Services.AddScoped<IApplicationCommand<ComponentReadArguments, ComponentCatalogEntry[]>>(services =>
            new ComponentBrokerCommand.InventoryOperation(() => services.GetRequiredService<BinaryBroker>()));
        builder.Services.AddTypedRoute<ComponentReadArguments, ComponentCatalogEntry[]>("framework components", ComponentBrokerCommand.ReadAsync);
        builder.Services.AddRoute("framework broker stdio", ComponentBrokerCommand.ServeStdioAsync);
        builder.Services.AddRoute("framework broker listen", ComponentBrokerCommand.ServeTcpAsync);
    }
}

internal sealed class ComponentCatalogFacade(ModuleCatalog catalog) : IComponentCatalogService
{
    public Task<ComponentCatalogEntry[]> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(catalog.Ordered.Select(module => new ComponentCatalogEntry(module.Id, module.Version.ToString(),
            module.RequiredContractVersion.ToString(), [.. module.Dependencies.Select(dependency => $"{dependency.Id}@{dependency.MinimumVersion}")])).ToArray());
    }
}

internal abstract record ComponentReadArguments
{
    internal sealed record Local : ComponentReadArguments;
    internal sealed record Child : ComponentReadArguments;
    internal sealed record Tcp(string Hostname, int Port, string Certificate, string Key, string Pin) : ComponentReadArguments;
}

internal static class ComponentBrokerCommand
{
    internal sealed class InventoryOperation(Func<BinaryBroker> localBroker) : IApplicationCommand<ComponentReadArguments, ComponentCatalogEntry[]>
    {
        public ApplicationCommandDescriptor Descriptor { get; } = new("framework.components", new Version(1, 0),
            "Read the versioned component inventory through ServiceHub");

        public Task<ComponentCatalogEntry[]> ExecuteAsync(ComponentReadArguments request, CancellationToken cancellationToken) => request switch
        {
            ComponentReadArguments.Local => ReadCatalogAsync(localBroker().Local, cancellationToken),
            ComponentReadArguments.Child => ReadChildAsync(cancellationToken),
            ComponentReadArguments.Tcp tcp => ReadTcpAsync(tcp, cancellationToken),
            _ => throw new ArgumentException("Unknown component catalog transport.", nameof(request))
        };
    }

    internal static async Task<int> ReadAsync(IApplicationCommand<ComponentReadArguments, ComponentCatalogEntry[]> command,
        string[] args, CancellationToken ct)
    {
        ComponentReadArguments? request = args switch
        {
            [] => new ComponentReadArguments.Local(),
            ["--ipc"] => new ComponentReadArguments.Child(),
            ["--tcp", string hostname, string rawPort, string certificate, string key, string pin] when
                int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535
                => new ComponentReadArguments.Tcp(hostname, port, certificate, key, pin),
            _ => null
        };
        if (request is null)
        {
            await Console.Error.WriteLineAsync("Usage: CMakeWorkflow framework components [--ipc | --tcp HOST PORT CLIENT_CERT_PEM CLIENT_KEY_PEM SERVER_SHA256]");
            return 2;
        }

        ComponentCatalogEntry[] entries = await command.ExecuteAsync(request, ct);
        foreach (ComponentCatalogEntry entry in entries)
        {
            await Console.Out.WriteLineAsync($"{entry.Id}\t{entry.Version}\t{entry.RequiredContractVersion}\t{string.Join(',', entry.Dependencies)}");
        }

        return 0;
    }

    internal static async Task<int> ServeStdioAsync(IServiceProvider scope, string[] args, CancellationToken ct)
    {
        if (args.Length != 0)
        {
            await Console.Error.WriteLineAsync("Usage: CMakeWorkflow framework broker stdio");
            return 2;
        }

        // The parent-created inherited pipes are the explicit trust boundary.
        // Only this read-only versioned service is offered to that peer.
        await using Stream input = Console.OpenStandardInput();
        await using Stream output = Console.OpenStandardOutput();
        await scope.GetRequiredService<BinaryBroker>().ServeAsync(FullDuplexStream.Splice(input, output),
            [ComponentCatalogServiceContract.Descriptor.Moniker], ct);
        return 0;
    }

    internal static async Task<int> ServeTcpAsync(IServiceProvider scope, string[] args, CancellationToken ct)
    {
        if (args is not [string rawAddress, string rawPort, string certificate, string key, string pin] ||
            !IPAddress.TryParse(rawAddress, out IPAddress? address) ||
            !int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 0 or > 65535)
        {
            await Console.Error.WriteLineAsync("Usage: CMakeWorkflow framework broker listen IP PORT SERVER_CERT_PEM SERVER_KEY_PEM CLIENT_SHA256");
            return 2;
        }

        // Single explicitly authorized read-only peer. No listener is started by default.
        using X509Certificate2 serverCertificate = LoadCertificate(certificate, key);
        using TcpListener listener = new(address, port);
        listener.Start(1);
        await Console.Out.WriteLineAsync(((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture));
        await Console.Out.FlushAsync(ct);
        using TcpClient peer = await listener.AcceptTcpClientAsync(ct);
        await using Stream tls = await PinnedBrokerTransport.AcceptAsync(peer.GetStream(), serverCertificate, pin, ct);
        await scope.GetRequiredService<BinaryBroker>().ServeAsync(tls, [ComponentCatalogServiceContract.Descriptor.Moniker], ct);
        return 0;
    }

    private static async Task<ComponentCatalogEntry[]> ReadTcpAsync(ComponentReadArguments.Tcp tcp, CancellationToken ct)
    {
        using X509Certificate2 clientCertificate = LoadCertificate(tcp.Certificate, tcp.Key);
        using TcpClient peer = new();
        await peer.ConnectAsync(tcp.Hostname, tcp.Port, ct);
        await using Stream tls = await PinnedBrokerTransport.ConnectAsync(peer.GetStream(), tcp.Hostname, clientCertificate, tcp.Pin, ct);
        await using RemoteServiceBroker remote = await BinaryBroker.ConnectAsync(tls, ct);
        return await ReadCatalogAsync(remote, ct);
    }

    private static X509Certificate2 LoadCertificate(string certificate, string key)
    {
        using X509Certificate2 pem = X509Certificate2.CreateFromPemFile(certificate, key);
        byte[] pfx = pem.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, null, OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.DefaultKeySet);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static async Task<ComponentCatalogEntry[]> ReadCatalogAsync(IServiceBroker broker, CancellationToken ct)
    {
        using ServiceBrokerClient client = new(ServiceBrokerAggregator.NonDisposable(broker));
        using ServiceBrokerClient.Rental<IComponentCatalogService> service = await client.GetProxyAsync<IComponentCatalogService>(
            ComponentCatalogServiceContract.Descriptor, ct);
        return await (service.Proxy ?? throw new InvalidOperationException("Component catalog service unavailable.")).ReadAsync(ct);
    }

    private static async Task<ComponentCatalogEntry[]> ReadChildAsync(CancellationToken ct)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Application host path unavailable.");
        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(typeof(ComponentBrokerCommand).Assembly.Location);
        }

        start.ArgumentList.Add("framework");
        start.ArgumentList.Add("broker");
        start.ArgumentList.Add("stdio");
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not start component broker peer.");
        try
        {
            ComponentCatalogEntry[] result;
            await using (RemoteServiceBroker remote = await BinaryBroker.ConnectAsync(
                FullDuplexStream.Splice(child.StandardOutput.BaseStream, child.StandardInput.BaseStream), ct))
            {
                result = await ReadCatalogAsync(remote, ct);
            }

            // The peer owns an inherited input pipe. Explicit EOF is required
            // after closing the multiplexed rental; the relay then drains and exits.
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct);
            return child.ExitCode != 0
                ? throw new InvalidOperationException($"Component broker peer exited with code {child.ExitCode}.")
                : result;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
