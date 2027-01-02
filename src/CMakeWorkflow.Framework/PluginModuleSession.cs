using System.Reflection;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CMakeWorkflow.Framework;

/// <summary>One isolated activation of a requested component and its prerequisites. Each component owns a Generic Host.</summary>
/// <remarks>Dispose after all callers have finished. The session waits for in-flight scoped invocations before reverse shutdown.
/// Callbacks must not leak plugin-owned objects or reenter disposal. Collectible loading is not a security sandbox.</remarks>
public sealed class PluginModuleSession : IAsyncDisposable
{
    private readonly List<ActivatedModule> modules = [];
    private readonly Assembly[] contracts;
    private readonly Lock gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? disposal;
    private int activeInvocations;

    private PluginModuleSession(Assembly[] contracts)
    {
        this.contracts = contracts;
    }

    internal static async Task<PluginModuleSession> StartAsync(
        IEnumerable<(PluginModuleRegistration Registration, string AssemblyIdentity)> registrations,
        Assembly[] contracts, CancellationToken cancellationToken)
    {
        PluginModuleSession session = new(contracts);
        try
        {
            using (PluginDiagnostics.Operation observation = new("activation"))
            {
                foreach ((PluginModuleRegistration registration, string identity) in registrations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ActivatedModule module = new(registration.Descriptor.Id);
                    session.modules.Add(module);
                    await module.StartAsync(registration, identity, contracts, cancellationToken).ConfigureAwait(false);
                }

                observation.Complete();
            }

            return session;
        }
        catch (Exception startupFailure)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception shutdownFailure)
            {
                throw new AggregateException("Plugin startup and cleanup failed.", startupFailure, shutdownFailure);
            }

            throw;
        }
    }

    /// <summary>Borrow a registered extension through a default-context, explicitly shared interface and an owned DI scope.</summary>
    public Task InvokeAsync<T>(string moduleId, Func<T, CancellationToken, Task> invoke,
        CancellationToken cancellationToken) where T : class => InvokeCoreAsync(moduleId, null, invoke, cancellationToken);

    /// <summary>Borrow a keyed Microsoft DI extension from an owned plugin scope.</summary>
    public Task InvokeKeyedAsync<T>(string moduleId, string key, Func<T, CancellationToken, Task> invoke,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return InvokeCoreAsync(moduleId, key, invoke, cancellationToken);
    }

    private async Task InvokeCoreAsync<T>(string moduleId, string? key, Func<T, CancellationToken, Task> invoke,
        CancellationToken cancellationToken) where T : class
    {
        using PluginDiagnostics.Operation observation = new("invocation");
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        ArgumentNullException.ThrowIfNull(invoke);
        cancellationToken.ThrowIfCancellationRequested();
        if (!typeof(T).IsInterface || !contracts.Contains(typeof(T).Assembly))
        {
            throw new InvalidOperationException("Extension interfaces must belong to explicitly shared contract assemblies.");
        }

        IHost host;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            host = modules.Find(module => string.Equals(module.Id, moduleId, StringComparison.Ordinal))?.Host ??
                throw new InvalidOperationException($"Module '{moduleId}' is not active in this session.");
            activeInvocations++;
        }

        try
        {
            await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
            {
                T extension = key is null ? scope.ServiceProvider.GetRequiredService<T>() : scope.ServiceProvider.GetRequiredKeyedService<T>(key);
                await invoke(extension, cancellationToken).ConfigureAwait(false);
            }

            // Successful completion includes disposal of the owned DI scope.
            observation.Complete();
        }
        finally
        {
            lock (gate)
            {
                activeInvocations--;
                if (activeInvocations == 0 && disposal is not null)
                {
                    _ = drained.TrySetResult();
                }
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is null)
            {
                // Always leave the lock before running any plugin shutdown code.
                disposal = DisposeCoreAsync();
                if (activeInvocations == 0)
                {
                    _ = drained.TrySetResult();
                }
            }

            return new ValueTask(disposal);
        }
    }

    private async Task DisposeCoreAsync()
    {
        using PluginDiagnostics.Operation observation = new("drain-unload");
        await drained.Task.ConfigureAwait(false);
        List<Exception> failures = [];
        for (int i = modules.Count - 1; i >= 0; i--)
        {
            Task cleanup = modules[i].DisposeAsync().AsTask();
            // Observe every task and keep draining in dependency order, even after failed cleanup.
            await cleanup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (cleanup.Exception is { } error)
            {
                failures.AddRange(error.InnerExceptions);
            }
            else if (cleanup.IsCanceled)
            {
                failures.Add(new TaskCanceledException(cleanup));
            }
        }

        modules.Clear();
        if (failures.Count != 0)
        {
            throw new AggregateException("One or more plugin modules failed to stop or dispose.", failures);
        }

        observation.Complete();
    }

    private sealed class ActivatedModule(string id) : IAsyncDisposable
    {
        private PluginAssemblyContext? context;
        private IApplicationModule? instance;

        internal string Id { get; } = id;
        internal IHost? Host { get; private set; }

        internal async Task StartAsync(PluginModuleRegistration registration, string identity, Assembly[] contracts,
            CancellationToken cancellationToken)
        {
            context = new PluginAssemblyContext(registration.AssemblyPath, contracts, shareExtensions: true);
            Assembly assembly = context.LoadFromAssemblyPath(registration.AssemblyPath);
            if (assembly.FullName != identity)
            {
                throw new FileLoadException($"Plugin assembly identity changed after discovery: {registration.AssemblyPath}.");
            }

            Type[] entries = [.. assembly.GetExportedTypes().Where(type => type is { IsClass: true, IsAbstract: false } &&
                typeof(IApplicationModule).IsAssignableFrom(type))];
            if (entries.Length != 1)
            {
                throw new InvalidDataException($"Expected one public IApplicationModule in '{registration.AssemblyPath}', found {entries.Length}.");
            }

            instance = (IApplicationModule)Activator.CreateInstance(entries[0])!;
            if (!Matches(registration.Descriptor, instance.Descriptor))
            {
                throw new InvalidDataException($"Plugin module '{Id}' metadata differs from its discovered registration.");
            }

            HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                DisableDefaults = true,
                Args = [],
                ApplicationName = Id
            });
            instance.Configure(builder);
            // The outer application owns process signals; the inner host is explicitly started/stopped.
            _ = builder.Services.AddSingleton<IHostLifetime>(_ => new ExplicitLifetime());
            Host = builder.Build();
            await Host.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            IHost? host = Host;
            Host = null;
            IApplicationModule? module = instance;
            instance = null;
            PluginAssemblyContext? loadContext = context;
            context = null;
            List<Exception> failures = [];
            try
            {
                if (host is not null)
                {
                    await ObserveCleanupAsync(StopOwnedAsync(host), failures).ConfigureAwait(false);
                    await ObserveCleanupAsync(DisposeOwnedAsync(host).AsTask(), failures).ConfigureAwait(false);
                }

                await ObserveCleanupAsync(DisposeOwnedAsync(module).AsTask(), failures).ConfigureAwait(false);
            }
            finally
            {
                loadContext?.Unload();
            }

            if (failures.Count > 0)
            {
                throw new AggregateException($"Plugin '{Id}' cleanup failed.", failures);
            }
        }

        private static async Task StopOwnedAsync(IHost host) =>
            await host.StopAsync(CancellationToken.None).ConfigureAwait(false);

        private static async Task ObserveCleanupAsync(Task cleanup, List<Exception> failures)
        {
            await cleanup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (cleanup.Exception is { } error)
            {
                failures.AddRange(error.InnerExceptions);
            }
            else if (cleanup.IsCanceled)
            {
                failures.Add(new TaskCanceledException(cleanup));
            }
        }

        private static bool Matches(ModuleDescriptor expected, ModuleDescriptor actual) =>
            actual is not null && expected.Id == actual.Id && expected.Version == actual.Version &&
            expected.RequiredContractVersion == actual.RequiredContractVersion &&
            expected.Dependencies.Select(dependency => (dependency.Id, dependency.MinimumVersion)).OrderBy(dependency => dependency.Id, StringComparer.Ordinal)
                .SequenceEqual(actual.Dependencies.Select(dependency => (dependency.Id, dependency.MinimumVersion)).OrderBy(dependency => dependency.Id, StringComparer.Ordinal));

        private static async ValueTask DisposeOwnedAsync(object? value)
        {
            if (value is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (value is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    private sealed class ExplicitLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => cancellationToken.IsCancellationRequested
            ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
