using CMakeWorkflow.Framework;
using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Host.Sessions;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Node.Tooling;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Profiling.Capture;
using CMakeWorkflow.Profiling.Workflows;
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
        ILoggerFactory? borrowedLogger = null, IEnumerable<IApplicationModule>? additionalModules = null)
    {
        HostApplicationBuilder builder = GenericHost.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            Args = []
        });
        IApplicationModule[] modules = transport is null
            ? [new HostPolicyModule(borrowedLogger), new ToolingPlatformModule(), new HostToolingModule(), new HostEcosystemModule(),
                new HostWorkflowServiceModule(), new HostOperationModule()]
            : [new HostPolicyModule(borrowedLogger), new ToolingPlatformModule(), new HostToolingModule(), new HostEcosystemModule(),
                new HostWorkflowServiceModule(), new HostOperationModule(), transport];
        _ = ApplicationComposition.Configure(builder, additionalModules is null ? modules : [.. modules, .. additionalModules]);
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

internal sealed class ToolingPlatformModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.tooling.platform", new Version(1, 0), new Version(1, 0), []);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder)
    {
        // Shared by CLI and Host composition roots. Each root owns the same
        // standard client/installer registrations for its lifetime.
        _ = builder.Services.AddSingleton(_ => VerifiedCMakeInstaller.CreateDownloadClient());
        _ = builder.Services.AddSingleton<VerifiedCMakeInstaller>();
        _ = builder.Services.AddSingleton<ICMakeInstaller>(services => services.GetRequiredService<VerifiedCMakeInstaller>());
        _ = builder.Services.AddSingleton<Func<string?, NodeToolchainService>>(services =>
        {
            VerifiedCMakeInstaller installer = services.GetRequiredService<VerifiedCMakeInstaller>();
            return store => new NodeToolchainService(store, installer);
        });
        _ = builder.Services.AddSingleton<Func<string?, DotNetToolchainService>>(services =>
        {
            VerifiedCMakeInstaller installer = services.GetRequiredService<VerifiedCMakeInstaller>();
            return store => new DotNetToolchainService(store, installer);
        });
    }
}

internal sealed class HostToolingModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.host.tooling", new Version(1, 0), new Version(1, 0),
        [new(ToolingPlatformModule.Metadata.Id, ToolingPlatformModule.Metadata.Version)]);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder) =>
        _ = builder.Services.AddSingleton(services =>
            HostServer.CreateToolingFactory(services.GetRequiredService<ICMakeInstaller>()));
}

internal sealed class HostEcosystemModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.host.ecosystem", new Version(1, 0), new Version(1, 0),
        [new(ToolingPlatformModule.Metadata.Id, ToolingPlatformModule.Metadata.Version)]);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder)
    {
        _ = builder.Services.AddSingleton<NodeEcosystemProvider>();
        _ = builder.Services.AddSingleton<DotNetEcosystemProvider>();
        _ = builder.Services.AddSingleton(services => new HostEcosystemServices(
            services.GetRequiredService<NodeEcosystemProvider>(),
            services.GetRequiredService<DotNetEcosystemProvider>(),
            services.GetRequiredService<Func<string?, NodeToolchainService>>(),
            services.GetRequiredService<Func<string?, DotNetToolchainService>>()));
    }
}


internal sealed class HostOperationModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.host.operations", new Version(1, 0), new Version(1, 0),
        [new(HostWorkflowServiceModule.Metadata.Id, HostWorkflowServiceModule.Metadata.Version)]);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder)
    {
        _ = builder.Services.AddSingleton<IHostOperationDomain>(services => new CMakeOperationDomain(services.GetRequiredService<HostWorkflowServices>()));
        _ = builder.Services.AddSingleton(ProcessLaunchProvider.CMake);
        _ = builder.Services.AddSingleton(ProcessLaunchProvider.DockerHttp);
        _ = builder.Services.AddSingleton(ProcessLaunchProvider.DockerChild);
        _ = builder.Services.AddSingleton(ProcessLaunchProvider.Literal);
        _ = builder.Services.AddSingleton(services => ProcessLaunchProvider.DotNet(services.GetRequiredService<Func<string?, DotNetToolchainService>>()));
        _ = builder.Services.AddSingleton(services => ProcessLaunchProvider.Node(services.GetRequiredService<Func<string?, NodeToolchainService>>()));
        _ = builder.Services.AddSingleton(services => new ProcessLaunchCatalog(services.GetServices<ProcessLaunchProvider>()));
        _ = builder.Services.AddSingleton<IHostOperationDomain>(services => new ProcessOperationDomain(services.GetRequiredService<ProcessLaunchCatalog>()));
        _ = builder.Services.AddSingleton(services => new HostOperationComposition(services.GetServices<IHostOperationDomain>(), services.GetRequiredService<HostWorkflowServices>(), services.GetRequiredService<ProcessLaunchCatalog>()));
    }
}


internal sealed class HostWorkflowServiceModule : IApplicationModule
{
    internal static ModuleDescriptor Metadata { get; } = new("cmwf.host.workflow-services", new Version(1, 0), new Version(1, 0),
        [new(HostToolingModule.Metadata.Id, HostToolingModule.Metadata.Version)]);
    public ModuleDescriptor Descriptor => Metadata;

    public void Configure(IHostApplicationBuilder builder)
    {
        _ = builder.Services.AddSingleton<IProfileProcess, ProfileProcess>();
        _ = builder.Services.AddSingleton<IWorkflowToolchainProvider>(services =>
            new WorkflowToolchainProvider(services.GetServices<IWorkflowToolchainProfileProvider>()));
        _ = builder.Services.AddSingleton<Func<string?, string?, IWorkflowToolchainProvider>>(services =>
        {
            IWorkflowToolchainProfileProvider[] extensions = [.. services.GetServices<IWorkflowToolchainProfileProvider>()];
            return (sourceId, sourceRoot) => HostWorkflowServices.CreateBoundToolchain(sourceId, sourceRoot, extensions);
        });
        _ = builder.Services.AddSingleton(services =>
        {
            IServiceScopeFactory scopes = services.GetRequiredService<IServiceScopeFactory>();
            return new HostWorkflowServices(services.GetRequiredService<Func<string?, string?, IWorkflowToolchainProvider>>(),
                services.GetRequiredService<IWorkflowToolchainProvider>(),
                (nativeEvidence, nativeAnalysis, ct) => CreateProfileAsync(scopes, nativeEvidence, nativeAnalysis, ct));
        });
    }

    private static async ValueTask<HostProfileLease> CreateProfileAsync(IServiceScopeFactory scopes,
        bool nativeEvidence, bool nativeAnalysis, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AsyncServiceScope scope = scopes.CreateAsyncScope();
        try
        {
            ProfileBackendCatalog catalog = ProfileBackendCatalog.CreateDefault(
                scope.ServiceProvider.GetRequiredService<IProfileProcess>(),
                scope.ServiceProvider.GetServices<IProfilerBackend>());
            return new HostProfileLease(ProfileWorkflowExecutor.Create(catalog, nativeEvidence, nativeAnalysis), scope);
        }
        catch (Exception startupFailure)
        {
            try
            {
                await scope.DisposeAsync();
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("Profile provider activation and cleanup failed.", startupFailure, cleanupFailure);
            }

            throw;
        }
    }
}
