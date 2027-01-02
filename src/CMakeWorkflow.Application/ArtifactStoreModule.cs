using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Application;

/// <summary>Registers explicit local artifact-store authority through standard DI.</summary>
public sealed class ArtifactStoreModule : IApplicationModule
{
    public ModuleDescriptor Descriptor { get; } = new("cmwf.application.artifacts", new Version(1, 0), new Version(1, 0), []);

    public void Configure(IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.Services.AddSingleton<Func<string, ArtifactCas>>(_ => directory => new ArtifactCas(directory));
    }
}
