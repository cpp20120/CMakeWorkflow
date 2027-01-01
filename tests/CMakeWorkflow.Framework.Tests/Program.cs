using System.Diagnostics;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

Version v1 = new(1, 0);
ModuleDescriptor a = new("a", v1, v1, []);
ModuleDescriptor b = new("b", v1, v1, [new("a", v1)]);
ModuleDescriptor c = new("c", v1, v1, [new("a", v1)]);
ModuleDescriptor d = new("d", v1, v1, [new("b", v1), new("c", v1)]);
Check(ModuleCatalog.Create([d, c, b, a]).Ordered.Select(module => module.Id).SequenceEqual(["a", "b", "c", "d"]), "Deterministic diamond order");
Check(ModuleCatalog.Create([]).Ordered.Count == 0, "Empty catalog");
Refused(() => ModuleCatalog.Create([a, a]), "duplicate module");
Refused(() => ModuleCatalog.Create([b]), "missing dependency");
Refused(() => ModuleCatalog.Create([a, new("different-major", v1, new(2, 0), [])]), "contract major mismatch");
Refused(() => ModuleCatalog.Create([new("future-minor", v1, new(1, 1), [])]), "future contract minor");
Refused(() => ModuleCatalog.Create([a, new("incompatible", v1, v1, [new("a", new(2, 0))])]), "dependency major mismatch");
Refused(() => ModuleCatalog.Create([a, new("too-old", v1, v1, [new("a", new(1, 1))])]), "dependency minimum version");
Refused(() => ModuleCatalog.Create([new("loop", v1, v1, [new("loop", v1)])]), "self cycle");
Refused(() => ModuleCatalog.Create([new("x", v1, v1, [new("y", v1)]), new("y", v1, v1, [new("x", v1)])]), "multi-module cycle");
Refused(() => ModuleCatalog.Create([a, new("duplicate-edge", v1, v1, [new("a", v1), new("a", v1)])]), "duplicate dependency");
Check(ModuleCatalog.Create([new("a", new(1, 2), v1, []), b]).Ordered.Count == 2, "Compatible dependency version");
List<ModuleDependency> mutable = [new("a", v1)];
ModuleDescriptor immutable = new("copy", v1, v1, mutable);
mutable.Clear();
Check(immutable.Dependencies.Count == 1, "Descriptor snapshots dependency list");

List<string> events = [];
HostApplicationBuilder builder = CreateHost();
Refused(() => ApplicationComposition.Configure(builder, [new TestModule(b, events)]), "Validate before configuration");
Check(events.Count == 0, "Invalid composition did not invoke modules");
ModuleCatalog catalog = ApplicationComposition.Configure(builder, [new TestModule(b, events), new TestModule(a, events)]);
Check(events.SequenceEqual(["configure:a", "configure:b"]), "Registration follows dependency order");
Refused(() => ApplicationComposition.Configure(builder, []), "Double composition");
using (IHost host = builder.Build())
{
    Check(ReferenceEquals(catalog, host.Services.GetRequiredService<ModuleCatalog>()), "Standard DI catalog registration");
    await host.StartAsync();
    Check(events.SequenceEqual(["configure:a", "configure:b", "start:a", "start:b"]), "Generic Host starts in dependency order");
    await host.StopAsync();
    Check(events.SequenceEqual(["configure:a", "configure:b", "start:a", "start:b", "stop:b", "stop:a"]), "Generic Host stops in reverse order");
}
Check(events.Contains("dispose:a", StringComparer.Ordinal) && events.Contains("dispose:b", StringComparer.Ordinal), "Generic Host disposes module services");

List<string> failedEvents = [];
HostApplicationBuilder failedBuilder = CreateHost();
_ = ApplicationComposition.Configure(failedBuilder, [new TestModule(a, failedEvents), new TestModule(b, failedEvents, failStart: true)]);
using (IHost host = failedBuilder.Build())
{
    bool refused = false;
    try
    {
        await host.StartAsync();
    }
    catch (InvalidOperationException exception) when (exception.Message == "Injected start failure")
    {
        refused = true;
    }
    finally
    {
        await host.StopAsync();
    }

    Check(refused && failedEvents.Contains("start:a", StringComparer.Ordinal) && failedEvents.Contains("stop:a", StringComparer.Ordinal), "Startup failure remains observable and root drains started services");
}
Check(failedEvents.Contains("dispose:a", StringComparer.Ordinal), "Disposal after failed startup");

Console.WriteLine("Application component graph and Generic Host lifecycle PASS");
await DynamicPluginTests.RunAsync();

static HostApplicationBuilder CreateHost()
{
    HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true, Args = [] });
    _ = builder.Logging.ClearProviders();
    return builder;
}

static void Check(bool condition, string description)
{
    if (!condition)
    {
        throw new UnreachableException(description);
    }
}

static void Refused(Action operation, string description)
{
    try
    {
        operation();
    }
    catch (InvalidOperationException)
    {
        return;
    }

    throw new UnreachableException(description);
}

internal sealed class TestModule(ModuleDescriptor descriptor, List<string> events, bool failStart = false) : IApplicationModule
{
    public ModuleDescriptor Descriptor => descriptor;

    public void Configure(IHostApplicationBuilder builder)
    {
        events.Add($"configure:{descriptor.Id}");
        _ = builder.Services.AddSingleton<IHostedService>(_ => new TestService(descriptor.Id, events, failStart));
    }
}

internal sealed class TestService(string id, List<string> events, bool failStart) : IHostedService, IDisposable
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        events.Add($"start:{id}");
        return failStart ? Task.FromException(new InvalidOperationException("Injected start failure")) : Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        events.Add($"stop:{id}");
        return Task.CompletedTask;
    }

    public void Dispose() => events.Add($"dispose:{id}");
}
