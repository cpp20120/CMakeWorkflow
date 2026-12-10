using CMakeWorkflow.Core.Authority;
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
        CancellationToken ct)
    {
        // Do not load arbitrary workspace appsettings, user secrets, or parse CLI arguments a second time.
        HostApplicationBuilder builder = GenericHost.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            Args = []
        });
        _ = builder.Configuration.AddEnvironmentVariables("CMAKEWORKFLOW_HOST_");
        string? configuredLevel = builder.Configuration["LOG_LEVEL"];
        LogLevel level = LogLevel.Information;
        if (configuredLevel is not null &&
            (!Enum.TryParse(configuredLevel, ignoreCase: true, out level) || !Enum.IsDefined(level)))
        {
            throw new ArgumentException("Invalid CMAKEWORKFLOW_HOST_LOG_LEVEL.");
        }

        _ = builder.Logging.SetMinimumLevel(level);
        _ = builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        // Generic Host's ApplicationStarted does not establish that the RPC endpoint is bound.
        _ = builder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
        // Preserve the existing drain contract: do not dispose the server while children are cleaning up.
        _ = builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = Timeout.InfiniteTimeSpan);
        HostResourceOptions? resources = HostResourceOptions.Read(builder.Configuration);
        _ = builder.Services.AddSingleton(new PersistentHostSettings(endpoint, administration, resources));
        _ = builder.Services.AddHostedService<PersistentHostService>();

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

internal sealed record PersistentHostSettings(string Endpoint, IWorkspaceAdministration? Administration,
    HostResourceOptions? Resources);

internal sealed partial class PersistentHostService(PersistentHostSettings settings,
    IHostApplicationLifetime lifetime, ILogger<PersistentHostService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using CancellationTokenSource execution = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, lifetime.ApplicationStopping);
        Starting(logger, settings.Endpoint);
        try
        {
            await HostServer.RunAsync(settings.Endpoint, settings.Administration, execution.Token, settings.Resources);
        }
        finally
        {
            Stopped(logger);
        }
    }

    [LoggerMessage(EventId = 1000, Level = LogLevel.Information, Message = "Starting persistent RPC Host at {Endpoint}.")]
    private static partial void Starting(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Persistent RPC Host lifetime ended.")]
    private static partial void Stopped(ILogger logger);
}
