using System.Reflection;
using System.Runtime.Loader;
using Microsoft.VisualStudio.Composition;

namespace CMakeWorkflow.Framework.Mef;

/// <summary>Composes trusted, already activated extensions using VS-MEF. Do not call during pre-activation
/// path discovery: VS-MEF's attributed discovery may instantiate metadata attributes.</summary>
public static class MefExtensionCatalog
{
    /// <summary>Creates a disposable, plugin-owned standard export provider; discovery does not activate exports.
    /// Keep all catalog, metadata, exports and provider references within the owning plugin lifetime.</summary>
    public static async Task<ExportProvider> CreateAsync(Assembly assembly, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        cancellationToken.ThrowIfCancellationRequested();
        AssemblyLoadContext context = AssemblyLoadContext.GetLoadContext(assembly) ??
            throw new InvalidOperationException("The extension assembly has no load context.");
        Resolver resolver = new(new ContextLoader(context));
        AttributedPartDiscovery discovery = new(resolver);
        DiscoveredParts parts = await discovery.CreatePartsAsync(assembly, cancellationToken).ConfigureAwait(false);
        _ = parts.ThrowOnErrors();
        ComposableCatalog catalog = ComposableCatalog.Create(resolver).AddParts(parts);
        CompositionConfiguration configuration = CompositionConfiguration.Create(catalog);
        _ = configuration.ThrowOnErrors();
        return configuration.CreateExportProviderFactory().CreateExportProvider();
    }

    private sealed class ContextLoader(AssemblyLoadContext context) : IAssemblyLoader
    {
        public Assembly LoadAssembly(AssemblyName assemblyName) => context.LoadFromAssemblyName(assemblyName);

        public Assembly LoadAssembly(string assemblyFullName, string? codeBasePath) =>
            context.LoadFromAssemblyName(new AssemblyName(assemblyFullName));
    }
}
