using ApplicationFramework.PrivateDependency;
using ApplicationFramework.TestContracts;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ApplicationFramework.TestPlugin;

public sealed class Component : IApplicationModule, IAsyncDisposable
{
#if PLUGIN_B
    private const string Id = "b";
    private static readonly ModuleDependency[] Dependencies = [new("a", new Version(1, 0))];
#else
    private const string Id = "a";
    private static readonly ModuleDependency[] Dependencies = [];
#endif

    public Component()
    {
        ProbeEvents.Record($"create:{Id}");
    }

    public ModuleDescriptor Descriptor { get; } = new(Id, new Version(1, 0), new Version(1, 0), Dependencies);

    public void Configure(IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ProbeEvents.Record($"configure:{Id}");
        _ = builder.Services.AddHostedService(_ => new Lifetime());
        _ = builder.Services.AddScoped<IPluginProbe>(_ => new Probe());
        _ = builder.Services.AddKeyedScoped<IApplicationCommand<TextCommandRequest, TextCommandResult>>("fixture.command", (_, _) => new TestCommand());
    }

    public ValueTask DisposeAsync()
    {
        ProbeEvents.Record($"module-dispose:{Id}");
        return ProbeEvents.FailModuleDisposing == Id
            ? ValueTask.FromException(new InvalidOperationException("Injected module disposal failure")) : ValueTask.CompletedTask;
    }

    private sealed class TestCommand : IApplicationCommand<TextCommandRequest, TextCommandResult>, IDisposable
    {
        public ApplicationCommandDescriptor Descriptor { get; } = new("fixture.command", new Version(1, 1), "Fixture command");
        public Task<TextCommandResult> ExecuteAsync(TextCommandRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new TextCommandResult(7, string.Join("|", request.Arguments)));
        }
        public void Dispose() => ProbeEvents.Record($"command-dispose:{Id}");
    }

    private sealed class Probe : IPluginProbe, IDisposable
    {
        public string PrivateVersion => PrivateDependency.PrivateVersion.Value;
        public void Dispose()
        {
            ProbeEvents.Record($"scope-dispose:{Id}");
            if (ProbeEvents.FailScopeDisposing == Id)
            {
                throw new InvalidOperationException("Injected scope disposal failure");
            }
        }
    }

    private sealed class Lifetime : IHostedService, IAsyncDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProbeEvents.Record($"start:{Id}");
            return string.Equals(ProbeEvents.FailStarting, Id, StringComparison.Ordinal)
                ? Task.FromException(new InvalidOperationException("Injected plugin startup failure")) : Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            ProbeEvents.Record($"stop:{Id}");
            return ProbeEvents.FailStopping == Id
                ? Task.FromException(new InvalidOperationException("Injected stop failure")) : Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            ProbeEvents.Record($"service-dispose:{Id}");
            return ProbeEvents.FailServiceDisposing == Id
                ? ValueTask.FromException(new InvalidOperationException("Injected hosted service disposal failure")) : ValueTask.CompletedTask;
        }
    }
}

public sealed class LegacyAuthor : IWorkflowPlugin<string>
{
    public ValueTask<string> CreateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(PrivateVersion.Value);
    }
}
