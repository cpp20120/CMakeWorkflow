using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.PluginSdk;

/// <summary>Static component registration. Generic Host owns service lifetimes and disposal.</summary>
public interface IApplicationModule
{
    ModuleDescriptor Descriptor { get; }

    /// <summary>Registers services and configuration before the application host is built.</summary>
    void Configure(IHostApplicationBuilder builder);
}
