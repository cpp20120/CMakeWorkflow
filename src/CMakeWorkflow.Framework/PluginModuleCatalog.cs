using System.Reflection;
using System.Runtime.Loader;
using CMakeWorkflow.PluginSdk;

namespace CMakeWorkflow.Framework;

/// <summary>Trusted explicit discovery input. No plugin code is run while building a catalog.</summary>
public sealed class PluginModuleRegistration
{
    public PluginModuleRegistration(ModuleDescriptor descriptor, string assemblyPath)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        Descriptor = descriptor;
        AssemblyPath = Path.GetFullPath(assemblyPath);
    }

    public ModuleDescriptor Descriptor { get; }
    public string AssemblyPath { get; }
}

/// <summary>Metadata-only discovery, followed by explicit, lazy activation of a dependency closure.</summary>
/// <remarks>Paths are trusted application inputs, not a sandbox or a remote code loading facility.</remarks>
public sealed class PluginModuleCatalog
{
    private readonly Dictionary<string, PluginModuleRegistration> registrations;
    private readonly Dictionary<string, string> assemblyIdentities;
    private readonly Assembly[] contracts;

    private PluginModuleCatalog(ModuleCatalog graph, Dictionary<string, PluginModuleRegistration> registrations,
        Dictionary<string, string> assemblyIdentities, Assembly[] contracts)
    {
        Graph = graph;
        this.registrations = registrations;
        this.assemblyIdentities = assemblyIdentities;
        this.contracts = contracts;
    }

    public ModuleCatalog Graph { get; }

    /// <summary>Inspect explicit deployment assemblies without loading plugin code. Unmarked libraries are ignored.</summary>
    /// <remarks>Only trusted paths may be supplied. Assembly metadata is a discovery hint, not an authorization or sandbox boundary.</remarks>
    public static PluginModuleCatalog DiscoverAssemblies(IEnumerable<string> assemblyPaths,
        IEnumerable<Assembly> sharedContracts)
    {
        ArgumentNullException.ThrowIfNull(assemblyPaths);
        ArgumentNullException.ThrowIfNull(sharedContracts);
        using PluginDiagnostics.Operation observation = new("metadata-discovery");
        PluginModuleCatalog result = Discover(assemblyPaths.Select(PluginAssemblyMetadata.Read).OfType<PluginModuleRegistration>(), sharedContracts);
        observation.Complete();
        return result;
    }

    public static PluginModuleCatalog Discover(IEnumerable<PluginModuleRegistration> registrations,
        IEnumerable<Assembly> sharedContracts)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        ArgumentNullException.ThrowIfNull(sharedContracts);
        PluginModuleRegistration[] entries = [.. registrations];
        ModuleCatalog graph = ModuleCatalog.Create(entries.Select(entry => entry.Descriptor));
        Assembly[] contracts = [.. sharedContracts.Append(typeof(IApplicationModule).Assembly).Distinct()];
        if (contracts.Any(assembly => AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.Default) ||
            contracts.Select(assembly => assembly.GetName().Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != contracts.Length)
        {
            throw new InvalidOperationException("Shared plugin contracts must have unique identities in the default load context.");
        }

        Dictionary<string, PluginModuleRegistration> indexed = entries.ToDictionary(entry => entry.Descriptor.Id, StringComparer.Ordinal);
        // AssemblyName reads PE metadata without loading the assembly or executing its initializer.
        Dictionary<string, string> identities = entries.ToDictionary(entry => entry.Descriptor.Id,
            entry => AssemblyName.GetAssemblyName(entry.AssemblyPath).FullName, StringComparer.Ordinal);
        return new PluginModuleCatalog(graph, indexed, identities, contracts);
    }

    public Task<PluginModuleSession> ActivateAsync(string moduleId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        if (!registrations.TryGetValue(moduleId, out PluginModuleRegistration? target))
        {
            throw new ArgumentException($"Unknown plugin module '{moduleId}'.", nameof(moduleId));
        }

        HashSet<string> required = new(StringComparer.Ordinal);
        Stack<ModuleDescriptor> pending = new();
        pending.Push(target.Descriptor);
        while (pending.TryPop(out ModuleDescriptor? descriptor))
        {
            if (required.Add(descriptor.Id))
            {
                foreach (ModuleDependency dependency in descriptor.Dependencies)
                {
                    pending.Push(registrations[dependency.Id].Descriptor);
                }
            }
        }

        return PluginModuleSession.StartAsync(Graph.Ordered.Where(descriptor => required.Contains(descriptor.Id)).Select(
            descriptor => (registrations[descriptor.Id], assemblyIdentities[descriptor.Id])), contracts, cancellationToken);
    }
}
