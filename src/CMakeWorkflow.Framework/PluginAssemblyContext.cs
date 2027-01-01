using System.Reflection;
using System.Runtime.Loader;

namespace CMakeWorkflow.Framework;

internal sealed class PluginAssemblyContext(string path, Assembly[] contracts, bool shareExtensions) : AssemblyLoadContext(isCollectible: true)
{
    private readonly AssemblyDependencyResolver resolver = new(path);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        foreach (Assembly shared in contracts)
        {
            if (AssemblyName.ReferenceMatchesDefinition(assemblyName, shared.GetName()))
            {
                return RequireExactIdentity(assemblyName, shared);
            }
        }

        return shareExtensions && assemblyName.Name?.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) == true
            ? RequireExactIdentity(assemblyName, Default.LoadFromAssemblyName(assemblyName))
            : resolver.ResolveAssemblyToPath(assemblyName) is { } file ? LoadFromAssemblyPath(file) : null;
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
        resolver.ResolveUnmanagedDllToPath(unmanagedDllName) is { } file ? LoadUnmanagedDllFromPath(file) : 0;

    private static Assembly RequireExactIdentity(AssemblyName requested, Assembly shared) =>
        requested.FullName == shared.FullName ? shared :
            throw new FileLoadException($"Incompatible plugin contract {requested.FullName} (host {shared.FullName}).");
}
