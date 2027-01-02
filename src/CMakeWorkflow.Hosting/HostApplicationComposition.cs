using CMakeWorkflow.Framework;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Tooling.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using GenericHost = Microsoft.Extensions.Hosting.Host;

namespace CMakeWorkflow.Host.Transport;

// All serving entry points select the same functional registrations. Only the
// daemon starts Generic Host's console/SCM lifetime; embedded/stdio callers own
// their transport cancellation and dispose an unstarted host after drain.
internal static class HostApplicationComposition
{
    internal static HostApplicationBuilder CreateBuilder(IApplicationModule? transport = null,
        ILoggerFactory? borrowedLogger = null)
    {
        HostApplicationBuilder builder = GenericHost.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            Args = []
        });
        IApplicationModule[] modules = transport is null
            ? [new HostPolicyModule(borrowedLogger), new HostToolingModule(), new HostOperationModule()]
            : [new HostPolicyModule(borrowedLogger), new HostToolingModule(), new HostOperationModule(), transport];
        _ = ApplicationComposition.Configure(builder, modules);
        return builder;
    }
}

internal sealed class HostPolicyModule(ILoggerFactory? borrowedLogger) : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.host.policy", new Version(1, 0), new Version(1, 0), []);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder)
    {
        _ = builder.Configuration.AddEnvironmentVariables("CMAKEWORKFLOW_HOST_");
        if (borrowedLogger is null)
        {
            HostLogging.Configure(builder.Logging, builder.Configuration["LOG_LEVEL"], builder.Configuration["LOG_FORMAT"]);
        }
        else
        {
            // DI does not dispose a caller-owned singleton instance.
            _ = builder.Services.AddSingleton(borrowedLogger);
        }

        _ = builder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
        _ = builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = Timeout.InfiniteTimeSpan);
    }
}

internal sealed class HostToolingModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.host.tooling", new Version(1, 0), new Version(1, 0), []);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder)
    {
        // Preserve the verified installer's long-lived, 10-minute download
        // client and User-Agent. No network request or worker starts here.
        _ = builder.Services.AddSingleton(_ => VerifiedCMakeInstaller.CreateDownloadClient());
        _ = builder.Services.AddSingleton<ICMakeInstaller, VerifiedCMakeInstaller>();
        _ = builder.Services.AddSingleton(services =>
            HostServer.CreateToolingFactory(services.GetRequiredService<ICMakeInstaller>()));
    }
}


internal sealed class HostOperationModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.host.operations", new Version(1, 0), new Version(1, 0), []);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder)
    {
        _ = builder.Services.AddSingleton<IHostOperationDomain>(_ => new CMakeOperationDomain());
        _ = builder.Services.AddSingleton<IHostOperationDomain>(_ => new ProcessOperationDomain());
        _ = builder.Services.AddSingleton(services => new HostOperationComposition(services.GetServices<IHostOperationDomain>()));
    }
}
