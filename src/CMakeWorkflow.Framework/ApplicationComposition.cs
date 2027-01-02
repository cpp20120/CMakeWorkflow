using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Framework;

/// <summary>Applies validated static modules to an existing standard Generic Host builder.</summary>
public static class ApplicationComposition
{
    /// <remarks>Once configuration starts, a failure invalidates the builder. Discard it rather than retrying.</remarks>
    public static ModuleCatalog Configure(IHostApplicationBuilder builder, IEnumerable<IApplicationModule> modules)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(modules);
        if (builder.Services.IsReadOnly || builder.Services.Any(service => service.ServiceType == typeof(ModuleCatalog)))
        {
            throw new InvalidOperationException("The application composition root is already configured or built.");
        }

        Dictionary<string, IApplicationModule> indexed = new(StringComparer.Ordinal);
        List<ModuleDescriptor> descriptors = [];
        foreach (IApplicationModule module in modules)
        {
            ArgumentNullException.ThrowIfNull(module);
            ModuleDescriptor descriptor = module.Descriptor;
            ArgumentNullException.ThrowIfNull(descriptor);
            if (!indexed.TryAdd(descriptor.Id, module))
            {
                throw new InvalidOperationException($"Duplicate module ID '{descriptor.Id}'.");
            }

            descriptors.Add(descriptor);
        }

        ModuleCatalog catalog = ModuleCatalog.Create(descriptors);
        // Register before invoking modules so recursive/repeated composition is not possible.
        _ = builder.Services.AddSingleton(catalog);
        foreach (ModuleDescriptor descriptor in catalog.Ordered)
        {
            indexed[descriptor.Id].Configure(builder);
        }

        return catalog;
    }
}
