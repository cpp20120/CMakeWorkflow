using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Host.Sessions;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Host.Transport;

/// <summary>Composition root for the persistent CLI Host only.</summary>
/// <remarks>Embedded and private stdio Hosts keep their original ownership and transport lifetimes.</remarks>
internal static class PersistentHostLifetime
{
    internal static async Task RunAsync(string endpoint, IWorkspaceAdministration? administration,
        HostResourceOptions? resources, CancellationToken ct)
    {
        HostApplicationBuilder builder = HostApplicationComposition.CreateBuilder(
            new PersistentHostTransportModule(endpoint, administration, resources));

        // AddWindowsService is context-aware: interactive CLI invocations keep ConsoleLifetime.
        if (OperatingSystem.IsWindows())
        {
            _ = builder.Services.AddWindowsService(options => options.ServiceName = "CMakeWorkflow");
        }

        using IHost host = builder.Build();
        IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        PersistentHostService server = host.Services.GetServices<IHostedService>()
            .OfType<PersistentHostService>().Single();
        using CancellationTokenRegistration stop = ct.Register(lifetime.StopApplication);
        try
        {
            await host.StartAsync(ct);
            // RunAsync/WaitForShutdownAsync alone can convert a background failure into a clean exit.
            // Observe the actual listener task so endpoint collisions and startup failures reach the CLI.
            await (server.ExecuteTask ?? throw new InvalidOperationException("Persistent Host was not started."));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}

internal sealed class PersistentHostTransportModule(string endpoint, IWorkspaceAdministration? administration,
    HostResourceOptions? resources) : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("cmwf.host.transport", new Version(1, 0), new Version(1, 0),
        [new(HostPolicyModule.Metadata.Id, HostPolicyModule.Metadata.Version),
            new(HostToolingModule.Metadata.Id, HostToolingModule.Metadata.Version),
            new(HostOperationModule.Metadata.Id, HostOperationModule.Metadata.Version),
            new(HostEcosystemModule.Metadata.Id, HostEcosystemModule.Metadata.Version)]);

    public void Configure(IHostApplicationBuilder builder)
    {
        HostResourceOptions? resolvedResources = resources ?? HostResourceConfiguration.Read(builder.Configuration);
        _ = builder.Services.AddSingleton(new PersistentHostSettings(endpoint, administration, resolvedResources));
        _ = builder.Services.AddHostedService<PersistentHostService>();
    }
}

internal sealed record PersistentHostSettings(
    string Endpoint,
    IWorkspaceAdministration? Administration,
    HostResourceOptions? Resources);

internal sealed partial class PersistentHostService(
    PersistentHostSettings settings,
    IHostApplicationLifetime lifetime,
    ILogger<PersistentHostService> logger,
    ILoggerFactory loggerFactory,
    Func<string, ToolingService> createTooling, HostOperationComposition operations, HostEcosystemServices ecosystems) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using CancellationTokenSource execution = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, lifetime.ApplicationStopping);
        Starting(logger, settings.Endpoint);
        try
        {
            await HostServer.RunAsync(settings.Endpoint, settings.Administration, execution.Token, settings.Resources,
                loggerFactory, createTooling, operations, ecosystems);
        }
        finally
        {
            Stopped(logger);
        }
    }

    [LoggerMessage(EventId = 1000, Level = LogLevel.Information,
        Message = "Starting persistent RPC Host at {Endpoint}.")]
    private static partial void Starting(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Persistent RPC Host lifetime ended.")]
    private static partial void Stopped(ILogger logger);
}