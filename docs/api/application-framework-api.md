# Application Framework API (P16 draft)

These are provisional headless component contracts, separate from the existing Client/Contracts workflow API. The existing packaged `IWorkflowPlugin<T>.CreateAsync(CancellationToken)` contract is unchanged. No domain assemblies are referenced by the framework or PluginSdk.

## `CMakeWorkflow.PluginSdk`

- [`IApplicationModule`](../../src/CMakeWorkflow.PluginSdk/ApplicationModule.cs): `ModuleDescriptor Descriptor { get; }`; `void Configure(IHostApplicationBuilder builder)`. Registration occurs before Generic Host builds its immutable service provider.
- [`ModuleDescriptor`](../../src/CMakeWorkflow.PluginSdk/ModuleDescriptor.cs): constructor `(string id, Version version, Version requiredContractVersion, IEnumerable<ModuleDependency> dependencies)`; get-only `Id`, `Version`, `RequiredContractVersion`, `ReadOnlyCollection<ModuleDependency> Dependencies` (snapshot).
- `ModuleDependency`: constructor `(string id, Version minimumVersion)`; get-only `Id`, `MinimumVersion`. Same major and minimum version; ordinal case-sensitive IDs.

## `CMakeWorkflow.Framework`

- [`ModuleCatalog`](../../src/CMakeWorkflow.Framework/ModuleCatalog.cs): `static Version ContractVersion { get; }`, `static ModuleCatalog Create(IEnumerable<ModuleDescriptor> descriptors)`, `ReadOnlyCollection<ModuleDescriptor> Ordered { get; }`. Invalid identities, duplicate requirements, incompatible or missing dependencies and cycles are rejected before registration. Ordered is an immutable deterministic topological sequence.
- [`ApplicationComposition`](../../src/CMakeWorkflow.Framework/ApplicationComposition.cs): `static ModuleCatalog Configure(IHostApplicationBuilder builder, IEnumerable<IApplicationModule> modules)` validates the graph, registers the catalog in standard DI, then applies modules in graph order. Single composition per builder. Failed configuration requires discarding the builder.

Lifecycle is the standard Generic Host contract; the caller owns start, stop and disposal. See [ADR 0033](../adr/0033-application-framework.md). Dynamic plugins and ServiceHub adapters are later stages rather than guarantees of this API.
