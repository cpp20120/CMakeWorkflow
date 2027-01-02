# Application Framework API (P16 draft)

These are provisional headless component contracts, separate from the existing Client/Contracts workflow API. The existing packaged `IWorkflowPlugin<T>.CreateAsync(CancellationToken)` contract is unchanged. No domain assemblies are referenced by the framework or PluginSdk.

## `CMakeWorkflow.PluginSdk`

- [`IApplicationModule`](../../src/CMakeWorkflow.PluginSdk/ApplicationModule.cs): `ModuleDescriptor Descriptor { get; }`; `void Configure(IHostApplicationBuilder builder)`. Registration occurs before Generic Host builds its immutable service provider.
- [`ModuleDescriptor`](../../src/CMakeWorkflow.PluginSdk/ModuleDescriptor.cs): constructor `(string id, Version version, Version requiredContractVersion, IEnumerable<ModuleDependency> dependencies)`; get-only `Id`, `Version`, `RequiredContractVersion`, `ReadOnlyCollection<ModuleDependency> Dependencies` (snapshot).
- `ModuleDependency`: constructor `(string id, Version minimumVersion)`; get-only `Id`, `MinimumVersion`. Same major and minimum version; ordinal case-sensitive IDs.

## `CMakeWorkflow.Framework`

- [`ModuleCatalog`](../../src/CMakeWorkflow.Framework/ModuleCatalog.cs): `static Version ContractVersion { get; }`, `static ModuleCatalog Create(IEnumerable<ModuleDescriptor> descriptors)`, `ReadOnlyCollection<ModuleDescriptor> Ordered { get; }`. Invalid identities, duplicate requirements, incompatible or missing dependencies and cycles are rejected before registration. Ordered is an immutable deterministic topological sequence.
- [`ApplicationComposition`](../../src/CMakeWorkflow.Framework/ApplicationComposition.cs): `static ModuleCatalog Configure(IHostApplicationBuilder builder, IEnumerable<IApplicationModule> modules)` validates the graph, registers the catalog in standard DI, then applies modules in graph order. Single composition per builder. Failed configuration requires discarding the builder.

Lifecycle is the standard Generic Host contract; the caller owns start, stop and disposal. See [ADR 0033](../adr/0033-application-framework.md).

### Dynamic component activation (draft)

- [`PluginModuleRegistration`](../../src/CMakeWorkflow.Framework/PluginModuleCatalog.cs): `(ModuleDescriptor descriptor, string assemblyPath)`, get-only `Descriptor`, `AssemblyPath`. Explicit trusted registration, normalized path.
- `PluginModuleCatalog.Discover(IEnumerable<PluginModuleRegistration> registrations, IEnumerable<Assembly> sharedContracts)`, get-only `ModuleCatalog Graph`, `Task<PluginModuleSession> ActivateAsync(string moduleId, CancellationToken cancellationToken)`. Discovery reads assembly identity metadata without loading code and validates the same module graph. Activation includes only the selected module and transitive prerequisites in deterministic order. The plugin's exported `IApplicationModule` must match the registration. Each activation owns independent hosts; static root DI is not mutated.
- [`PluginModuleSession`](../../src/CMakeWorkflow.Framework/PluginModuleSession.cs): `Task InvokeAsync<T>(string moduleId, Func<T, CancellationToken, Task> invoke, CancellationToken cancellationToken) where T : class`, `ValueTask DisposeAsync()`. Extension types must be interfaces from explicitly shared default-context assemblies. Each invocation owns a standard async DI scope; disposal excludes new invocations, drains existing ones, stops/disposes hosts and module instances in reverse order, and requests collectible unload. The caller must not retain plugin objects or dispose reentrantly inside the invocation. Cancellation is cooperative; no claim of forced termination or a security sandbox.

The explicit dynamic catalog is not an implicit directory scanner or cross-process service registry. Dynamic siblings have separate providers; cross-component calls will use the broker/extension contracts, not root provider mutation. ServiceHub and optional MEF discovery integration remain separate stages.

## Optional Service Broker

Consumers that need versioned local or remote service rentals may reference
`CMakeWorkflow.Framework.ServiceBroker` (not required by the core framework).
Compose `BinaryServiceOffer` registrations with explicit versioned Microsoft
`ServiceRpcDescriptor` and a standard `BrokeredServiceFactory`; the
`BinaryBroker` owns the ServiceHub registrations. Only MessagePack descriptors
with a big-endian length header are accepted. Use Microsoft's `ServiceBrokerClient`
and dispose each rental; the local broker view itself remains composition-owned.

`BinaryBroker.ServeAsync` accepts a caller-authenticated stream and explicitly
approved service monikers. `BinaryBroker.ConnectAsync` returns the standard
`RemoteServiceBroker`. Only services opted into external access and approved for
that connection can be requested. Neither peer can select a different control
formatter or a remote code-loading path. The caller must implement peer
authentication and authorization, and await serving tasks during shutdown.
The broker's disposal revokes local acquisitions and cancels its connections.
The adapter is separate from the CMakeWorkflow binary IR and existing RPC.

## Optional attributed extension discovery

A trusted, explicitly activated module can reference
`CMakeWorkflow.Framework.Mef` and use
`MefExtensionCatalog.CreateAsync(ownAssembly, cancellationToken)` to obtain the
standard VS-MEF `ExportProvider`. It validates discovery/composition errors and
uses the module's assembly load context to resolve its private dependencies.
Use standard lazy exports and metadata views; the module's own DI/host lifetime
must dispose the provider, release all export references, and avoid returning
plugin-private metadata objects outside its context.

VS-MEF attributed metadata discovery can execute attribute constructors, so this
API is not used for untrusted or pre-activation path discovery. Only the explicit
module descriptor and PE identity are read before activation.

### Offering a plugin extension over the broker

Declare the versioned RPC interface and scoped plugin interface in shared
default-context contract assemblies. Register a default-context service facade
with the standard ServiceHub factory. Have the facade call
`PluginModuleSession.InvokeAsync<T>` and copy only values conforming to the
shared service contract out of that call; never return a plugin object,
metadata view, provider or private reflection type. This maintains independent
plugin DI scopes and the broker's version/admission policy.

The composing application owns the activated session and registers the optional broker as a standard DI singleton in a static application module.
Dispose the client rentals, revoke admission/close connections and await the
serving tasks before disposing the plugin session. The caller authenticates
external streams before handing them to the broker; the framework does not
implicitly bind a listener or choose a peer identity. See
`tests/CMakeWorkflow.Framework.ServiceBroker.Tests/PluginBrokerIntegrationTests.cs`
for a real local rental and mutually authenticated TCP/TLS loopback example.

## P17 preview: metadata and typed commands

`PluginModuleCatalog.DiscoverAssemblies(assemblyPaths, sharedContracts)` reads the
standard `AssemblyMetadata` keys from the PE, without executing assembly code:
`cmwf.module.id`, `cmwf.module.version`, `cmwf.module.contract` and optional
`cmwf.module.requires.<id>` (minimum compatible version). Supply only explicitly
trusted deployment files. Unmarked dependencies are ignored. Activation still
checks the actual exported module's identity/descriptor; this is not authentication.

An `IApplicationCommand<TRequest,TResult>` exposes a versioned descriptor and
async execution, independently of parser or UI. Command extensions can register
`IApplicationCommand<TextCommandRequest, TextCommandResult>` using standard DI
`AddKeyedScoped` with the command ID as key. The host checks ID and minimum version
before invocation. Example ([package-only plugin](../../examples/plugins/ManagedCommands)):

```text
CMakeWorkflow plugin discover path/to/ManagedCommands.dll
CMakeWorkflow plugin invoke sample.commands sample.join 1.0 --assembly path/to/ManagedCommands.dll -- hello world
```

Multiple explicit `--assembly` paths can supply prerequisite modules. `--` passes
opaque token arguments to the command. The new route uses scoped keyed service
acquisition in its own collectible Generic Host session, never mutates the built
application root, and preserves the legacy `plugin author` entry point.

### Real application component catalog (P17 preview)

`framework components` obtains the actual static application module inventory
through the versioned binary `IComponentCatalogService`; `framework components
--ipc` starts a separate local process with inherited pipes, rents the same service,
closes the peer input and awaits drain. The optional TLS listener is explicit and
serves a single peer: `framework broker listen IP PORT SERVER_CERT_PEM
SERVER_KEY_PEM CLIENT_SHA256`. It reports the selected port and accepts only the
configured client certificate pin. Connect using `framework components --tcp
HOST PORT CLIENT_CERT_PEM CLIENT_KEY_PEM SERVER_SHA256`. The caller must provision
and protect certificate/key files and distribute exact SHA256 certificate pins
out of band. The transport uses OS TLS policy, mutual certificate authentication,
expiry checks and an explicit peer service allowlist, not the global CA store.
Rotate/revoke by changing the configured pin and closing existing connections.
No network listener starts by default, and this read-only broker does not change
the existing public workflow JSON-RPC endpoint or the binary IR/storage.

### Independent preview consumption

The four packages are packable together with matching preview versions:
`CMakeWorkflow.PluginSdk`, `CMakeWorkflow.Framework`,
`CMakeWorkflow.Framework.Mef`, `CMakeWorkflow.Framework.ServiceBroker`.
The [standalone headless example](../../examples/framework/HeadlessApp) and
[managed plugin](../../examples/plugins/ManagedCommands) have package references
only. Pack the four projects with the same preview `PackageVersion` into a local
feed, copy both example directories outside the repo, pass the matching
`FrameworkPackageVersion` and `RestoreAdditionalProjectSources` to `dotnet
publish` for the plugin and `dotnet run` for the headless app. The app expects the
published plugin assembly path. No domain/GUI library or source checkout is
required. These packages are provisional; do not infer stable SDK contracts from
successful integration tests.

A [mixed workflow provider](../../examples/plugins/MixedWorkflowProvider) uses
only the preview PluginSdk and existing domain Contracts package. Register a keyed
`IApplicationCommand<TextCommandRequest, DockerWorkflowDefinition>` in a trusted
module, then invoke `plugin compose-binary MODULE PROVIDER MIN_VERSION OUTPUT
--assembly TRUSTED_ASSEMBLY -- ARG ...`. The app drains the plugin and validates
and writes the existing Cap'n Proto graph; execution is a separate explicit
`workflow docker run` using the existing immutable admission/recovery path.
