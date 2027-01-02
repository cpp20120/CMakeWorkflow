using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Storage.Documents.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Application;

/// <summary>Registers explicit workspace catalog authority through standard DI.</summary>
public sealed class WorkspaceAuthorityModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("cmwf.application.workspace", new Version(1, 0), new Version(1, 0), []);

    public void Configure(IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.Services.AddSingleton<Func<string?, WorkspaceCatalog>>(_ => WorkspaceCatalogAccess.Open);
    }
}
