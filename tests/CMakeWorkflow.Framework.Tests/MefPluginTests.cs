using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using ApplicationFramework.TestContracts;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;

internal static class MefPluginTests
{
    internal static async Task RunAsync()
    {
        ProbeEvents.Clear();
        WeakReference context = await ExerciseAsync();
        Check(ProbeEvents.Snapshot().SequenceEqual(["mef:configure", "mef:metadata", "mef:create", "mef:dispose"]),
            "MEF metadata was read before export activation and provider disposed the export");
        for (int attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(50);
        }
        Check(!context.IsAlive, "Private VS-MEF metadata, provider and extension context must actually be collectible");
        Console.WriteLine("VS-MEF lazy metadata, export disposal and collectible unload PASS");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseAsync()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "plugins", "mef", "ApplicationFramework.MefPlugin.dll");
        Version version = new(1, 0);
        PluginModuleCatalog catalog = PluginModuleCatalog.Discover([new(new ModuleDescriptor("mef", version, version, []), path)], [typeof(IMefProbe).Assembly]);
        Check(ProbeEvents.Snapshot().Length == 0, "Trusted path discovery executes no plugin code");
        await using PluginModuleSession session = await catalog.ActivateAsync("mef", CancellationToken.None);
        Check(ProbeEvents.Snapshot().SequenceEqual(["mef:configure"]), "No export creation during Generic Host startup");
        WeakReference? context = null;
        await session.InvokeAsync<IMefProbe>("mef", async (probe, cancellationToken) =>
        {
            Check(await probe.ReadAsync(cancellationToken) == 42, "MEF extension activation");
            AssemblyLoadContext? loadContext = AssemblyLoadContext.GetLoadContext(probe.GetType().Assembly);
            Check(loadContext is { IsCollectible: true } && loadContext.Assemblies.Any(assembly =>
                assembly.GetName().Name == "Microsoft.VisualStudio.Composition"), "VS-MEF must be plugin-private");
            context = new WeakReference(loadContext);
        }, CancellationToken.None);
        return context ?? throw new UnreachableException("No plugin context observed");
    }

    private static void Check(bool success, string description)
    {
        if (!success)
        {
            throw new UnreachableException(description);
        }
    }
}
