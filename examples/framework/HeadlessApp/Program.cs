using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using CMakeWorkflow.Framework;
using CMakeWorkflow.Framework.ServiceBroker;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.ServiceHub.Framework;

// A separate application, built only against the four preview packages.
if (args is not [string plugin])
{
    Console.Error.WriteLine("Usage: HeadlessApp TRUSTED_PLUGIN_ASSEMBLY");
    return 2;
}
using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
CancellationToken ct = deadline.Token;
using IHost host = Build();
await host.StartAsync(ct);
try
{
    ModuleCatalog modules = host.Services.GetRequiredService<ModuleCatalog>();
    if (modules.Ordered.Single().Id != "example.headless")
        throw new InvalidOperationException("Independent host did not compose its module");
    PluginModuleCatalog external = PluginModuleCatalog.DiscoverAssemblies([plugin], []);
    TextCommandResult result = await PluginCommandInvocation.InvokeAsync(external, "sample.commands", "sample.join", new Version(1, 0), new(["headless", "plugin"]), ct);
    if (result.ExitCode != 0 || result.Output.Trim() != "headless|plugin")
        throw new InvalidOperationException("Independent command extension failed");
    WeakReference unload = await ExercisePluginAsync(external, ct);
    for (int attempt = 0; attempt < 30 && unload.IsAlive; attempt++)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(50, ct);
    }
    if (unload.IsAlive) throw new InvalidOperationException("External packaged plugin ALC did not unload");

    BinaryBroker broker = host.Services.GetRequiredService<BinaryBroker>();
    using ServiceBrokerClient client = new(broker.Local);
    using ServiceBrokerClient.Rental<IComponentCatalogService> service = await client.GetProxyAsync<IComponentCatalogService>(ComponentCatalogServiceContract.Descriptor, ct);
    ComponentCatalogEntry[] entries = await (service.Proxy ?? throw new InvalidOperationException("Broker did not rent service")).ReadAsync(ct);
    if (entries.Length != 1 || entries[0].Id != "example.headless") throw new InvalidOperationException("Wrong catalog result");
    Console.WriteLine("PASS independent packaged headless app, external keyed plugin, actual ALC unload, ServiceHub component rental");
}
finally
{
    await host.StopAsync(CancellationToken.None);
}
return 0;

static IHost Build()
{
    HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
    ApplicationComposition.Configure(builder, [new ExampleModule()]);
    return builder.Build();
}

[MethodImpl(MethodImplOptions.NoInlining)]
static async Task<WeakReference> ExercisePluginAsync(PluginModuleCatalog catalog, CancellationToken ct)
{
    WeakReference? context = null;
    await using PluginModuleSession session = await catalog.ActivateAsync("sample.commands", ct);
    await session.InvokeKeyedAsync<IApplicationCommand<TextCommandRequest, TextCommandResult>>("sample.commands", "sample.count", async (command, token) =>
    {
        context = new WeakReference(AssemblyLoadContext.GetLoadContext(command.GetType().Assembly));
        TextCommandResult result = await command.ExecuteAsync(new(["a", "b"]), token);
        if (result.Output.Trim() != "2") throw new InvalidOperationException("Wrong command result");
    }, ct);
    return context ?? throw new InvalidOperationException("Plugin context not observed");
}

sealed class ExampleModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("example.headless", new Version(1, 0), new Version(1, 0), []);
    public void Configure(IHostApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IComponentCatalogService, CatalogService>();
        builder.Services.AddSingleton(services => new BinaryBroker([new(ComponentCatalogServiceContract.Descriptor,
            (_, _, _, _) => new ValueTask<object?>(services.GetRequiredService<IComponentCatalogService>()))], new TraceSource("Example.Headless")));
    }
}

sealed class CatalogService(ModuleCatalog modules) : IComponentCatalogService
{
    public Task<ComponentCatalogEntry[]> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(modules.Ordered.Select(module => new ComponentCatalogEntry(module.Id, module.Version.ToString(), module.RequiredContractVersion.ToString(), [])).ToArray());
    }
}
