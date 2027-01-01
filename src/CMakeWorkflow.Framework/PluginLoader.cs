using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Framework;

/// <summary>Loads an explicitly trusted authoring assembly. Load contexts are not sandboxes.</summary>
public static class PluginLoader
{
    public static async Task<T> CreateAsync<T>(string assemblyPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(assemblyPath);
        // The same assembly may offer both authoring and application module entries. The SDK now
        // exposes IHostApplicationBuilder, so that abstraction is also part of shared identity.
        PluginAssemblyContext context = new(path, [typeof(IWorkflowPlugin<>).Assembly, typeof(T).Assembly,
            typeof(IHostApplicationBuilder).Assembly], shareExtensions: false);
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

}
