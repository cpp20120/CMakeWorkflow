using System.Collections.ObjectModel;

namespace CMakeWorkflow.PluginSdk;

/// <summary>Required component identity and minimum compatible version (same major).</summary>
public sealed class ModuleDependency
{
    public ModuleDependency(string id, Version minimumVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(minimumVersion);
        Id = id;
        MinimumVersion = minimumVersion;
    }

    public string Id { get; }

    public Version MinimumVersion { get; }
}

/// <summary>Immutable metadata shared by built-in and dynamically discovered components.</summary>
public sealed class ModuleDescriptor
{
    public ModuleDescriptor(string id, Version version, Version requiredContractVersion,
        IEnumerable<ModuleDependency> dependencies)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(requiredContractVersion);
        ArgumentNullException.ThrowIfNull(dependencies);
        Id = id;
        Version = version;
        RequiredContractVersion = requiredContractVersion;
        Dependencies = Array.AsReadOnly(dependencies.ToArray());
    }

    public string Id { get; }

    public Version Version { get; }

    public Version RequiredContractVersion { get; }

    public ReadOnlyCollection<ModuleDependency> Dependencies { get; }
}
