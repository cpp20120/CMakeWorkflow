using System.Reflection;
using Microsoft.Performance.SDK;
using Microsoft.Performance.Toolkit.Plugins.PerfDataExtension;

namespace CMakeWorkflow.PerfToolkitReader;

internal sealed class PerfPluginLoader : IAssemblyLoader
{
    private static readonly Assembly PluginAssembly = typeof(PerfDataProcessingSource).Assembly;

    public bool SupportsIsolation => false;

    public bool IsAssembly(string path) => string.Equals(path, PluginAssembly.Location, StringComparison.Ordinal);

    public Assembly LoadAssembly(string assemblyPath, out ErrorInfo error)
    {
        if (!IsAssembly(assemblyPath))
        {
            throw new InvalidOperationException("The assembly is outside the pinned perf plugin location.");
        }

        error = ErrorInfo.None;
        return PluginAssembly;
    }
}
