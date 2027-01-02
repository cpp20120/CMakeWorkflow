using System.Collections.ObjectModel;
using CMakeWorkflow.PluginSdk;

namespace CMakeWorkflow.Framework;

/// <summary>Validated immutable application component graph, in deterministic dependency order.</summary>
public sealed class ModuleCatalog
{
    public static Version ContractVersion { get; } = new(1, 0);

    private ModuleCatalog(ModuleDescriptor[] ordered)
    {
        Ordered = Array.AsReadOnly(ordered);
    }

    public ReadOnlyCollection<ModuleDescriptor> Ordered { get; }

    public static ModuleCatalog Create(IEnumerable<ModuleDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        Dictionary<string, ModuleDescriptor> modules = new(StringComparer.Ordinal);
        foreach (ModuleDescriptor descriptor in descriptors)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (!modules.TryAdd(descriptor.Id, descriptor))
            {
                throw new InvalidOperationException($"Duplicate module ID '{descriptor.Id}'.");
            }

            if (!IsCompatible(ContractVersion, descriptor.RequiredContractVersion))
            {
                throw new InvalidOperationException($"Module '{descriptor.Id}' requires contract {descriptor.RequiredContractVersion}; supported {ContractVersion}.");
            }
        }

        Dictionary<string, List<string>> dependents = new(StringComparer.Ordinal);
        Dictionary<string, int> remaining = new(StringComparer.Ordinal);
        foreach (string id in modules.Keys)
        {
            dependents.Add(id, []);
            remaining.Add(id, 0);
        }

        foreach (ModuleDescriptor module in modules.Values)
        {
            HashSet<string> required = new(StringComparer.Ordinal);
            foreach (ModuleDependency dependency in module.Dependencies)
            {
                ArgumentNullException.ThrowIfNull(dependency);
                if (!required.Add(dependency.Id))
                {
                    throw new InvalidOperationException($"Module '{module.Id}' repeats dependency '{dependency.Id}'.");
                }

                if (!modules.TryGetValue(dependency.Id, out ModuleDescriptor? provider))
                {
                    throw new InvalidOperationException($"Module '{module.Id}' requires missing module '{dependency.Id}'.");
                }

                if (!IsCompatible(provider.Version, dependency.MinimumVersion))
                {
                    throw new InvalidOperationException($"Module '{module.Id}' requires '{dependency.Id}' {dependency.MinimumVersion}; found {provider.Version}.");
                }

                dependents[dependency.Id].Add(module.Id);
                remaining[module.Id]++;
            }
        }

        SortedSet<string> ready = new(remaining.Where(pair => pair.Value == 0).Select(pair => pair.Key), StringComparer.Ordinal);
        List<ModuleDescriptor> ordered = new(modules.Count);
        while (ready.Count != 0)
        {
            string id = ready.Min!;
            _ = ready.Remove(id);
            ordered.Add(modules[id]);
            foreach (string dependent in dependents[id])
            {
                if (--remaining[dependent] == 0)
                {
                    _ = ready.Add(dependent);
                }
            }
        }

        return ordered.Count == modules.Count
            ? new ModuleCatalog([.. ordered])
            : throw new InvalidOperationException($"Cyclic module dependency; blocked modules: {string.Join(", ", remaining.Where(pair => pair.Value != 0).Select(pair => pair.Key).Order(StringComparer.Ordinal))}.");
    }

    private static bool IsCompatible(Version available, Version required) =>
        available.Major == required.Major && available >= required;
}
