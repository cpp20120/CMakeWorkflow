using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using ApplicationFramework.TestContracts;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;

internal static class DynamicPluginTests
{
    private static readonly string[] DiagnosticOperations = ["metadata-discovery", "activation", "invocation", "drain-unload"];
    internal static async Task RunAsync()
    {
        ConcurrentQueue<(string Name, ActivityStatusCode Status)> activities = new();
        ConcurrentQueue<double> durations = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "CMakeWorkflow.Framework.Plugins",
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Enqueue((activity.OperationName, activity.Status))
        };
        ActivitySource.AddActivityListener(listener);
        using MeterListener metrics = new();
        metrics.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "CMakeWorkflow.Framework.Plugins" && instrument.Name == "plugin.operation.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        metrics.SetMeasurementEventCallback<double>((_, duration, _, _) => durations.Enqueue(duration));
        metrics.Start();
        string pluginA = Path.Combine(AppContext.BaseDirectory, "plugins", "a", "ApplicationFramework.PluginA.dll");
        string pluginB = Path.Combine(AppContext.BaseDirectory, "plugins", "b", "ApplicationFramework.PluginB.dll");
        Version v1 = new(1, 0);
        ModuleDescriptor a = new("a", v1, v1, []);
        ModuleDescriptor b = new("b", v1, v1, [new("a", v1)]);
        ProbeEvents.Clear();
        PluginModuleCatalog catalog = PluginModuleCatalog.Discover([new(b, pluginB), new(a, pluginA),
            new(new("unused", v1, v1, []), pluginA)], [typeof(IPluginProbe).Assembly]);
        Check(ProbeEvents.Snapshot().Length == 0, "Discovery must not instantiate modules");
        Check(catalog.Graph.Ordered.Select(module => module.Id).SequenceEqual(["a", "b", "unused"]), "Discovery validates dependency order");
        Check(!AssemblyLoadContext.Default.Assemblies.Any(assembly => assembly.GetName().Name is "ApplicationFramework.PluginA" or "ApplicationFramework.PluginB"), "No plugin loaded into default context");

        PluginModuleCatalog discovered = PluginModuleCatalog.DiscoverAssemblies([pluginB, typeof(IPluginProbe).Assembly.Location, pluginA], [typeof(IPluginProbe).Assembly]);
        Check(discovered.Graph.Ordered.Select(module => module.Id).SequenceEqual(["a", "b"]), "PE discovery ignores unmarked shared dependency and orders metadata graph");
        Check(ProbeEvents.Snapshot().Length == 0, "PE discovery executes no plugin code");
        await VerifyUnloadedAsync(await ExerciseAsync(discovered));
        ProbeEvents.Clear();
        RefusedDiscovery([pluginB], "Missing metadata dependency");
        RefusedDiscovery([pluginA, pluginA], "Duplicate metadata identity");
        TextCommandResult commandResult = await PluginCommandInvocation.InvokeAsync(discovered, "b", "fixture.command", v1,
            new TextCommandRequest(["one", "@literal", "--"]), CancellationToken.None);
        Check(commandResult == new TextCommandResult(7, "one|@literal|--") && ProbeEvents.Snapshot().Contains("command-dispose:b", StringComparer.Ordinal),
            "Keyed typed command returns presentation data, preserves raw arguments and disposes scope");
        try
        {
            _ = await PluginCommandInvocation.InvokeAsync(discovered, "b", "fixture.command", new Version(2, 0),
                new TextCommandRequest([]), CancellationToken.None);
            throw new UnreachableException("Incompatible command version admitted");
        }
        catch (InvalidOperationException failure) when (failure.Message.Contains("Incompatible command", StringComparison.Ordinal))
        {
            Check(ProbeEvents.Snapshot().Contains("command-dispose:b", StringComparer.Ordinal), "Rejected version drains scoped command");
        }

        ProbeEvents.Clear();

        using (CancellationTokenSource canceled = new())
        {
            await canceled.CancelAsync();
            try
            {
                await using PluginModuleSession unexpected = await catalog.ActivateAsync("b", canceled.Token);
                throw new UnreachableException("Canceled activation admitted");
            }
            catch (OperationCanceledException)
            {
                Check(ProbeEvents.Snapshot().Length == 0, "Canceled activation executes no plugin code");
            }
        }

        WeakReference[] contexts = await ExerciseAsync(catalog);
        await VerifyUnloadedAsync(contexts);
        string legacy = await PluginLoader.CreateAsync<string>(pluginA, CancellationToken.None);
        Check(legacy == "1.0.0.0", "Legacy IWorkflowPlugin<T> entry point still works");
        ProbeEvents.Clear();
        PluginModuleCatalog mismatch = PluginModuleCatalog.Discover([new(a, pluginA), new(new("b", new Version(1, 1), v1, [new("a", v1)]), pluginB)], [typeof(IPluginProbe).Assembly]);
        try
        {
            await using PluginModuleSession unexpected = await mismatch.ActivateAsync("b", CancellationToken.None);
            throw new UnreachableException("Metadata mismatch admitted");
        }
        catch (InvalidDataException)
        {
            string[] events = ProbeEvents.Snapshot();
            Check(events.Contains("start:a", StringComparer.Ordinal) && events.Contains("stop:a", StringComparer.Ordinal) &&
                events.Contains("module-dispose:b", StringComparer.Ordinal) && !events.Contains("start:b", StringComparer.Ordinal), "Failed activation drains prerequisites and disposes rejected module");
        }

        ProbeEvents.Clear();
        ProbeEvents.FailStarting = "b";
        try
        {
            await using PluginModuleSession unexpected = await catalog.ActivateAsync("b", CancellationToken.None);
            throw new UnreachableException("Startup failure admitted");
        }
        catch (InvalidOperationException failure) when (failure.Message == "Injected plugin startup failure")
        {
            string[] events = ProbeEvents.Snapshot();
            Check(events.Contains("start:b", StringComparer.Ordinal) && events.Contains("stop:a", StringComparer.Ordinal) &&
                events.Contains("service-dispose:b", StringComparer.Ordinal) && events.Contains("module-dispose:b", StringComparer.Ordinal), "Failed hosted service startup drains and releases the dependency closure");
        }
        finally
        {
            ProbeEvents.FailStarting = null;
        }

        ProbeEvents.Clear();
        ProbeEvents.FailStopping = "b";
        ProbeEvents.FailServiceDisposing = "b";
        ProbeEvents.FailModuleDisposing = "b";
        try
        {
            PluginModuleSession session = await catalog.ActivateAsync("b", CancellationToken.None);
            await session.DisposeAsync();
            throw new UnreachableException("Cleanup failure was lost");
        }
        catch (AggregateException failure)
        {
            string[] messages = [.. failure.Flatten().InnerExceptions.Select(error => error.Message)];
            Check(messages.Contains("Injected stop failure", StringComparer.Ordinal) &&
                messages.Contains("Injected hosted service disposal failure", StringComparer.Ordinal) &&
                messages.Contains("Injected module disposal failure", StringComparer.Ordinal), "Simultaneous cleanup failures are all observable");
            string[] events = ProbeEvents.Snapshot();
            Check(events.Contains("stop:a", StringComparer.Ordinal) && events.Contains("module-dispose:a", StringComparer.Ordinal),
                "A failed dependent does not prevent prerequisite shutdown");
        }
        finally
        {
            ProbeEvents.FailStopping = null;
            ProbeEvents.FailServiceDisposing = null;
            ProbeEvents.FailModuleDisposing = null;
        }

        ProbeEvents.Clear();
        ProbeEvents.FailScopeDisposing = "b";
        try
        {
            await using PluginModuleSession session = await catalog.ActivateAsync("b", CancellationToken.None);
            try
            {
                await session.InvokeAsync<IPluginProbe>("b", (_, _) => Task.CompletedTask, CancellationToken.None);
                throw new UnreachableException("Scope disposal failure was lost");
            }
            catch (InvalidOperationException failure) when (failure.Message == "Injected scope disposal failure")
            {
                Check(activities.Last(activity => activity.Name == "invocation").Status == ActivityStatusCode.Error,
                    "Invocation diagnostic includes owned scope disposal failure");
            }
        }
        finally
        {
            ProbeEvents.FailScopeDisposing = null;
        }

        Check(ProbeEvents.Snapshot().Contains("module-dispose:b", StringComparer.Ordinal),
            "Invocation scope failure still permits session drain and unload request");
        await MefPluginTests.RunAsync();
        Check(DiagnosticOperations.All(name =>
            activities.Any(activity => activity.Name == name && activity.Status == ActivityStatusCode.Ok)), "Standard diagnostic activities observe all plugin control-plane operations");
        Check(activities.Any(activity => activity.Status == ActivityStatusCode.Error) && durations.Count > 10 && durations.All(duration => duration >= 0),
            "Diagnostic failure outcomes and elapsed metrics observed");
        Console.WriteLine("Dynamic plugin metadata, lazy activation, dependency isolation, scoped extensions, failure drain, legacy compatibility and collectible unload PASS");
    }

    private static void RefusedDiscovery(string[] paths, string description)
    {
        try
        {
            _ = PluginModuleCatalog.DiscoverAssemblies(paths, [typeof(IPluginProbe).Assembly]);
            throw new UnreachableException(description + " was accepted");
        }
        catch (InvalidOperationException)
        {
            Check(ProbeEvents.Snapshot().Length == 0, description + " must be rejected before activation");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference[]> ExerciseAsync(PluginModuleCatalog catalog)
    {
        List<WeakReference> contexts = [];
        await using PluginModuleSession session = await catalog.ActivateAsync("b", CancellationToken.None);
        Check(ProbeEvents.Snapshot().Take(6).SequenceEqual(["create:a", "configure:a", "start:a", "create:b", "configure:b", "start:b"]), "Prerequisite activation order");
        await session.InvokeAsync<IPluginProbe>("a", (probe, _) =>
        {
            Check(probe.PrivateVersion == "1.0.0.0", "Private dependency A");
            contexts.Add(new WeakReference(AssemblyLoadContext.GetLoadContext(probe.GetType().Assembly)));
            return Task.CompletedTask;
        }, CancellationToken.None);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task invocation = session.InvokeAsync<IPluginProbe>("b", async (probe, cancellationToken) =>
        {
            Check(probe.PrivateVersion == "2.0.0.0", "Private dependency B");
            contexts.Add(new WeakReference(AssemblyLoadContext.GetLoadContext(probe.GetType().Assembly)));
            _ = entered.TrySetResult();
            await release.Task;
        }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task disposal = session.DisposeAsync().AsTask();
        Check(!disposal.IsCompleted, "Shutdown waits for an outstanding invocation");
        try
        {
            await session.InvokeAsync<IPluginProbe>("a", (_, _) => Task.CompletedTask, CancellationToken.None);
            throw new UnreachableException("Invocation admitted during shutdown");
        }
        catch (ObjectDisposedException)
        {
            // Expected: closing excludes new invocations.
        }
        finally
        {
            _ = release.TrySetResult();
        }

        await invocation;
        await disposal;
        string[] events = ProbeEvents.Snapshot();
        Check(Array.IndexOf(events, "scope-dispose:b") < Array.IndexOf(events, "stop:b") &&
            Array.IndexOf(events, "stop:b") < Array.IndexOf(events, "stop:a") &&
            events.Contains("module-dispose:a", StringComparer.Ordinal) && events.Contains("module-dispose:b", StringComparer.Ordinal), "Scoped extension drain and reverse shutdown");
        return [.. contexts];
    }

    private static async Task VerifyUnloadedAsync(WeakReference[] contexts)
    {
        Check(contexts.Length == 2, "Two collectible contexts observed");
        for (int attempt = 0; attempt < 20 && contexts.Any(context => context.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(50);
        }

        Check(contexts.All(context => !context.IsAlive), "Plugin contexts must actually become collectible after shutdown");
    }

    private static void Check(bool success, string description)
    {
        if (!success)
        {
            throw new UnreachableException(description);
        }
    }
}
