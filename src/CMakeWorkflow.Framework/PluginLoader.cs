using System.Reflection;
using System.Runtime.Loader;
using CMakeWorkflow.PluginSdk;

namespace CMakeWorkflow.Framework;

/// <summary>Loads an explicitly trusted authoring assembly. Load contexts are not sandboxes.</summary>
public static class PluginLoader
{
    public static async Task<T> CreateAsync<T>(string assemblyPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(assemblyPath);
        PluginContext context = new(path, typeof(T).Assembly);
        try
        {
            Type[] entries = [.. context.LoadFromAssemblyPath(path).GetExportedTypes().Where(type =>
                type is { IsClass: true, IsAbstract: false } && typeof(IWorkflowPlugin<T>).IsAssignableFrom(type))];
            if (entries.Length != 1)
            {
                throw new InvalidDataException($"Expected one public IWorkflowPlugin<{typeof(T).Name}> implementation, found {entries.Length}.");
            }

            Type entry = entries[0];
            IWorkflowPlugin<T> plugin = (IWorkflowPlugin<T>)Activator.CreateInstance(entry)!;
            try
            {
                return await plugin.CreateAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (plugin is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else if (plugin is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
        finally
        {
            context.Unload();
        }
    }

    private sealed class PluginContext(string path, Assembly contract) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(path);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            foreach (Assembly shared in new[] { typeof(IWorkflowPlugin<>).Assembly, contract })
            {
                if (AssemblyName.ReferenceMatchesDefinition(assemblyName, shared.GetName()))
                {
                    return assemblyName.FullName == shared.FullName ? shared :
                        throw new FileLoadException($"Incompatible plugin contract {assemblyName.FullName}.");
                }
            }

            return resolver.ResolveAssemblyToPath(assemblyName) is { } file ? LoadFromAssemblyPath(file) : null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
            resolver.ResolveUnmanagedDllToPath(unmanagedDllName) is { } file ? LoadUnmanagedDllFromPath(file) : 0;
    }
}
