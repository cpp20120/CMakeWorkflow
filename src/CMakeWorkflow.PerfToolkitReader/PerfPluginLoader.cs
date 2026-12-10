using System.Reflection;
using Microsoft.Performance.SDK;

namespace CMakeWorkflow.PerfToolkitReader;

internal sealed class PerfPluginLoader(params Assembly[] plugins) : IAssemblyLoader
{
    public bool SupportsIsolation => false;

    public bool IsAssembly(string path) => plugins.Any(plugin => plugin.Location.Equals(path, StringComparison.Ordinal));

    public Assembly LoadAssembly(string assemblyPath, out ErrorInfo error)
    {
        error = ErrorInfo.None;
        return plugins.SingleOrDefault(plugin => plugin.Location.Equals(assemblyPath, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("The assembly is outside the pinned plugin locations.");
    }
}
