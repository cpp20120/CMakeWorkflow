using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Application;

/// <summary>Registers offline deployment storage administration via standard DI.</summary>
public sealed class DeploymentStorageModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("cmwf.application.deployment-storage", new Version(1, 0), new Version(1, 0), []);

    public void Configure(IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.Services.AddSingleton<IDeploymentStorageAdministration, DeploymentStorageAdministration>();
    }
}
