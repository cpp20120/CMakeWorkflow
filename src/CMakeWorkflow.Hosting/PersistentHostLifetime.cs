using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using GenericHost = Microsoft.Extensions.Hosting.Host;

namespace CMakeWorkflow.Host.Transport;

/// <summary>Composition root for the persistent CLI Host only.</summary>
/// <remarks>Embedded and private stdio Hosts keep their original ownership and transport lifetimes.</remarks>
internal static class PersistentHostLifetime
{
    internal static async Task RunAsync(string endpoint, IWorkspaceAdministration? administration,
        HostResourceOptions? resources, CancellationToken ct)
    {
        // Do not load arbitrary workspace appsettings, user secrets, or parse CLI arguments a second time.
        HostApplicationBuilder builder = GenericHost.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            Args = []
        });
        _ = ApplicationComposition.Configure(builder,
            [new PersistentHostPolicyModule(), new PersistentHostTransportModule(endpoint, administration, resources)]);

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

// These are ordinary static modules. They never enter plugin discovery or mutate a built provider.
internal sealed class PersistentHostPolicyModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.host.policy", new Version(1, 0), new Version(1, 0), []);

    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder)
    {
        _ = builder.Configuration.AddEnvironmentVariables("CMAKEWORKFLOW_HOST_");
        HostLogging.Configure(builder.Logging, builder.Configuration["LOG_LEVEL"], builder.Configuration["LOG_FORMAT"]);
        // Generic Host's ApplicationStarted does not establish that the RPC endpoint is bound.
        _ = builder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
        // Preserve the existing drain contract: do not dispose the server while children are cleaning up.
        _ = builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = Timeout.InfiniteTimeSpan);
    }
}

internal sealed class PersistentHostTransportModule(string endpoint, IWorkspaceAdministration? administration,
    HostResourceOptions? resources) : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("cmwf.host.transport", new Version(1, 0), new Version(1, 0),
        [new(PersistentHostPolicyModule.Metadata.Id, PersistentHostPolicyModule.Metadata.Version)]);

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
    ILoggerFactory loggerFactory) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using CancellationTokenSource execution = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, lifetime.ApplicationStopping);
        Starting(logger, settings.Endpoint);
        try
        {
            await HostServer.RunAsync(settings.Endpoint, settings.Administration, execution.Token, settings.Resources,
                loggerFactory);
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