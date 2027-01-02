# 0033. Headless-first application framework (P16)

Status: proposed; staged implementation and qualification. Baseline: merge `59f39cc59ab306d80ff781d91d9cf731e1774ed4`.

## Inventory and decision

The existing `Framework` references only `PluginSdk`; it implements an explicitly trusted, one-shot authoring loader. `PluginSdk.IWorkflowPlugin<T>` is already a packaged contract and must continue to work. `Hosting/PersistentHostLifetime.cs` already uses Generic Host, explicit prefixed environment configuration, typed host resource settings, structured logging, Windows Service integration and an infinite drain timeout. `Host` and `Client` already use StreamJsonRpc 2.26.150. `Host` and `CMake` use Logging.Abstractions 10.0.0. Do not duplicate these components or alter their semantics.

| Microsoft component | Decision |
| --- | --- |
| [Generic Host](https://learn.microsoft.com/en-us/dotnet/core/extensions/generic-host) (`Microsoft.Extensions.Hosting`, 10.0.0 existing) | Retain `HostApplicationBuilder`, `IHost`, `IHostedService`, `IHostedLifecycleService`, `IHostApplicationLifetime`; module registration is a pre-build layer, not a second host/lifetime. |
| DependencyInjection, Configuration, Options, Logging, Diagnostics | Use the existing service collection/provider, scopes/keyed registrations, configuration providers, options validation, logging and `ActivitySource`/`Meter`. Never build a provider from a module. Application policy (e.g. configuration prefix, redaction, shutdown budgets) stays at the consuming composition root. Do not load arbitrary workspace appsettings by default. |
| [ASP.NET Core Generic Host](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/generic-host) | Reuse the non-web Extensions packages already carried by R2R. No `Microsoft.AspNetCore.App` FrameworkReference in this phase: no HTTP endpoint is required and the additional self-contained shared framework must be justified by measured need. ASP.NET adapters can live outside the core. |
| [Microsoft.VisualStudio.Composition (VS-MEF)](https://github.com/microsoft/vs-mef) | Existing metadata discovery, catalog, composition and lazy exports are candidates for an optional adapter. Evaluate its catalog/discovery and unload roots with a real collectible-context fixture before adding a dependency. Do not implement a general-purpose MEF engine, or turn the standard DI container into a mutable plugin registry. Static modules use explicit registration. |
| [Microsoft.ServiceHub.Framework.IServiceBroker](https://learn.microsoft.com/en-us/dotnet/api/microsoft.servicehub.framework.iservicebroker) | Reuse the public ServiceHub broker contracts and monikers/descriptors for versioned services, local proxy acquisition and explicitly approved remote connections. Investigate the cross-platform framework/connection packages independently of Visual Studio shell and its service process manager. Broker is an adapter boundary; do not import VS infrastructure into the core. |
| [StreamJsonRpc](https://github.com/microsoft/vs-streamjsonrpc) and existing CMakeWorkflow binary protocol | Keep current RPC endpoint and Cap'n Proto wire contracts unchanged. For new broker transports select/qualify an appropriate binary formatter and descriptor; JSON RPC defaults alone are not authorization to introduce JSON into internal data paths. Do not add a competing broker or RPC stack. |
| [.NET assembly loading](https://learn.microsoft.com/en-us/dotnet/core/tutorials/creating-app-with-plugin-support) | Retain `AssemblyLoadContext` and `AssemblyDependencyResolver`; explicit trusted locations, exact shared contract identities, private dependencies, separate activation DI scope/provider and cooperative unload. [Unloadability](https://learn.microsoft.com/en-us/dotnet/standard/assembly/unloadability) must be verified via weak references, not just `Unload()` returning. This is not a security sandbox. |

## Layering and contracts

`PluginSdk` contains domain-free module identity, version, dependency and extension contracts; it may reference only needed Microsoft abstractions. `Framework` owns catalog validation, deterministic dependency ordering, composition adapters and the plugin runtime. Neither can reference CMakeWorkflow domain projects, GUI or transport implementations. Consumers choose the modules at their root. Existing SDK and binary IR remain independent. Project dependency gates remain authoritative; verify negative edges for each boundary.

One model describes ID, module version, required SDK contract version and explicit required dependency versions. IDs are ordinal case-sensitive. A dependency requires the same major and at least the declared version; SDK major must match and required version must not exceed the supported version. Reject duplicates, missing dependencies, mismatches and cycles before configuration or activation. Catalog order is deterministic for the same graph. The graph describes component prerequisites, not execution DAG nodes.

Static modules run configuration once in graph order, before `Build`. They register standard services/options/hosted services; no custom service container. Generic Host owns lifecycle, DI disposal and cancellation; consuming roots must stop on startup failure and preserve their existing drain/exit contract. A failed configuration invalidates that builder; it is not retried on partially configured state.

Dynamic discovery and activation is separate: discover metadata without executing arbitrary entry code, validate against the same catalog model, then explicitly activate through a collectible context. No runtime mutation of root service registrations. Per-plugin activation owns its lifetime and references; a broker or extension point resolves a versioned contract, not arbitrary services from a plugin's provider. Retain the one-shot `IWorkflowPlugin<T>` entry point. Host-owned objects and delegates must not retain plugin types after release. Drain leases, stop/dispose plugin-owned scopes, drop references, then request unload; failed cooperative shutdown must be reported rather than silently called successful. Stronger isolation requires an external process.

## Stages and acceptance

1. Inventory, domain-free static component model/catalog/composition root, positive and negative graph tests and dependency gates. Keep existing application behavior initially.
2. Integrate the persistent Host with standard composition. Confirm identical prefixed configuration, logging, service lifetime, shutdown/fault semantics and production acceptance. Prefer direct standard registration over wrapper APIs.
3. Dynamic discovery, version negotiation, typed extension points, explicit activation/lazy ownership, isolated private dependency versions, cancellation/failure/real unload tests; preserve old authoring plugins.
4. Evaluate and integrate ServiceHub framework with StreamJsonRpc through an optional adapter. Verify local and external services, authorization, exact descriptor/formatter, disconnect/revocation/disposal, version compatibility. Do not replace domain RPC or wire contracts.
5. Measure and qualify all affected paths. Compare exactly the baseline above with the candidate using the same machine, SDK, RID, Release/publish flags and fresh directories. Use `benchmarks/measure-persistence-startup.cs <published-cli> --settled` (Linux; 2 warmups + 7 samples, first successful socket connection, 2 s settle, 1 s CPU window); report entire size and symbol-excluded size; alternate baseline/candidate measurements. Use existing `benchmarks/CMakeWorkflow.Performance` BenchmarkDotNet scheduler cases with identical parameters and environment, retain raw reports. Record measured values and machine limits, not estimates. Run strict ordinary CI on Windows/Linux/macOS and retain independent NativeAOT consumer gates. Unexpected regression requires diagnosis, not weaker assertions or suppressed diagnostics.

Until these stages pass their corresponding gates, P16 is not complete. No new JSON payload or changes to scheduler, Cap'n Proto, durable ledger, existing RPC or SDK contracts are in scope.

## P16 package inspection (before adoption)

The NuGet artifacts were inspected, rather than assuming Visual Studio must accompany the libraries:

- [Microsoft.ServiceHub.Framework 4.11.220](https://www.nuget.org/packages/Microsoft.ServiceHub.Framework/4.11.220) ships a `net8.0` implementation usable by .NET 10. Its nuspec declares the same StreamJsonRpc 2.26.150 already used by Host/Client, VS-MEF >= 18.9.63, ServiceHub analyzers, and additional MessagePack/transport dependencies. The assembly exposes `IServiceBroker`, `ServiceBrokerClient` rentals, `ServiceBrokerAggregator` and `GlobalBrokeredServiceContainer`. Prefer these to a new broker registry, proxy cache, or service factory.
- [Microsoft.VisualStudio.Composition 18.9.99](https://www.nuget.org/packages/Microsoft.VisualStudio.Composition/18.9.99) also ships `net8.0`; its package brings MEF and threading/serialization dependencies. Evaluate the version pulled by ServiceHub first, keep VS-MEF outside the static core until collectible discovery/release is verified, and record the incremental deployment size.
- Important: the [pinned ServiceHub source](https://github.com/microsoft/vs-servicehub/blob/991fb20f92577db7b563c9a660c5e074d87f8747/src/Microsoft.ServiceHub.Framework/FrameworkServices.cs#L28-L32) constructs the standard `RemoteServiceBroker` control descriptor with **UTF8** (JSON), even when a service itself selects MessagePack. Do not call a default remote connector and claim an all-binary path. Require a negotiated binary control descriptor plus binary service descriptors, or keep external activation pending until an explicitly qualified non-JSON transport exists. This restriction does not change the existing public CMakeWorkflow JSON-RPC endpoint or its binary IR payloads.

These are package/API observations, not live broker or MEF unload qualification. No new package is linked into the production distribution solely as a result of this inspection.


## Dynamic activation increment

The first dynamic path accepts explicit trusted registrations (descriptor + DLL path), reads assembly identity via the standard `AssemblyName.GetAssemblyName` metadata API, validates with the same `ModuleCatalog`, and defers loading until a selected dependency closure is activated. Each dependency gets a collectible `AssemblyLoadContext`, `AssemblyDependencyResolver`, and independent standard Generic Host. Shared SDK/extension assemblies must be explicitly supplied from the default context and match assembly identity; Microsoft.Extensions contract assemblies are resolved from the default context when shared by the module model. Private dependencies remain resolved through the plugin's own dependency metadata. Existing `IWorkflowPlugin<T>` remains supported through the same load-context implementation with its original model/SDK sharing and the now-public Hosting.Abstractions identity (needed when one assembly exports both authoring and application entries); other Extensions dependencies remain private for legacy authoring. No runtime execution authority is added to authoring plugins.

`IApplicationModule` registration occurs in the private builder before Build; the outer application owns process signals. A session exposes scoped typed callbacks using standard async DI scopes; shutdown excludes new invocations, drains active calls, stops/disposes hosts and modules in reverse closure order, requests collectible unload, and reports cleanup failures. It does not force-unload active code or guarantee that deliberately retained plugin references are collectible. This is explicit trusted path discovery; the optional VS-MEF and ServiceHub increments build on it below. Cross-module dependencies currently establish activation/lifecycle order, not a mutable global provider or implicit cross-plugin service visibility.

## Optional binary ServiceHub increment

`Framework.ServiceBroker` references the actual Microsoft ServiceHub framework (4.11.220) and pins VS-MEF 18.9.99 to satisfy the declared dependency without approximate-version resolution. Neither the core Framework, CLI nor existing Host references this adapter. Broker registrations and activation use `GlobalBrokeredServiceContainer.Proffer`, clients use `ServiceBrokerClient` rentals, and transport uses Microsoft's `MultiplexingRelayServiceBroker`, `RemoteServiceBroker`, StreamJsonRpc and Nerdbank multiplexing. There is no second service registry or proxy cache.

Service descriptors must explicitly identify a version and select MessagePack plus a four-byte big-endian size. The versioned control channel uses `ServiceJsonRpcPolyTypeDescriptor` with NerdbankMessagePack, reusing the public Microsoft RemoteServiceBroker shape provider and RPC target metadata. The default UTF8 control descriptor is not used. Tests read actual frames emitted by the exact production control and representative service descriptors, verify the length header and decode the MessagePack map; an integrated local and paired-stream relay test exercises negotiation, factory activation and service calls. The local view uses in-process pipes and the selected descriptor too, so no implicit JSON fallback is possible.

Transport authentication and per-peer authorization belong to the caller. There is no network listener, peer-directed activation of DLLs or automatic service discovery. Only explicitly external-enabled registrations that intersect the caller's approved exact monikers are available on a connection; peer-provided credentials are not an authorization source. Intrinsic ServiceHub authorization/manifest services must not be exposed over this path. The local bootstrap denies protected operations. External policy filters the service requests and availability notifications, leaving actual proxy/transport/activation machinery to Microsoft. Host shutdown revokes acquisitions and cancels connection lifetimes; composition owners await their serving tasks and dispose clients/rentals before disposing dependent resources.

This increment qualifies in-process and paired-duplex-stream behavior; the subsequent integration below additionally qualifies authenticated TCP loopback and plugin sessions. Deployment, real two-machine networking and production certificate management still require consuming transport integration. No domain RPC, IR, ledger or scheduler protocol was changed.

## VS-MEF extension discovery increment

The optional `Framework.Mef` adapter uses VS-MEF 18.9.99 `AttributedPartDiscovery`,
`ComposableCatalog`, `CompositionConfiguration.ThrowOnErrors` and the real
`ExportProvider` factory. Its resolver is bound to the owning assembly load context;
it does not use a process-global MEF resolver. The resulting provider, metadata and
exports belong to the plugin lifetime. Consumers compose and dispose that provider
inside their existing Generic Host/DI lifetime, rather than maintaining a second
global component registry.

There is an important distinction between **pre-activation module discovery** and
**attributed extension discovery**. The pinned
[VS-MEF discovery source](https://github.com/microsoft/vs-mef/blob/05ae063c9757839541726cb861abb6e8485baef1/src/Microsoft.VisualStudio.Composition/Configuration/AttributedPartDiscovery.cs)
reads attribute instances and metadata properties; custom attributes can execute code.
Consequently VS-MEF is used only inside an explicitly activated trusted module.
Pre-activation discovery continues to use trusted descriptor inputs and PE assembly
identity without loading/initializing plugin code. No user-supplied arbitrary DLL
is scanned in the process-wide default context.

The plugin-private fixture discovers metadata with a lazy MEF export, reads metadata
before creating the export, verifies disposal via the host-owned provider and proves
that the collectible ALC (including VS-MEF itself) becomes unreachable after shutdown.
The core and CLI still do not reference the optional MEF adapter.

## Broker and plugin lifetime integration

The representative qualification uses a default-context service facade whose
versioned RPC contract is declared in a shared contract assembly. ServiceHub's
standard factory creates the facade lazily; each call borrows the activated
plugin session's scoped extension via `InvokeAsync<T>`. Only a shared result
crosses the session and RPC boundaries. The factory and relay never retain
plugin-private types or service provider instances. The composing application
registers the broker as a standard Generic Host DI singleton through an
ordinary static application module, owns the session and broker, disposes rentals/connections, revokes broker
admission, awaits serving tasks, then drains and disposes the session.

The strict test exercises the same service through local ServiceHub rentals
and real TCP loopback with caller-provided mutually authenticated TLS
(`SslStream`, short-lived test certificates with exact peer SHA-256 pins).
Unapproved service versions cannot activate a facade. Both calls dispose
their scopes and the plugin's ALC is proven collectible after broker shutdown.
This qualifies real TCP/TLS loopback, not a deployed listener, production
certificate management, or authentication across independently deployed hosts.

## Windows listener qualification correction

The published Windows in-flight RPC smoke exposed a pre-existing named-pipe
accept race: a readiness client can connect and close before the server issues
`ConnectNamedPipe`. Win32 documents
[`ERROR_NO_DATA` (232)](https://learn.microsoft.com/en-us/windows/win32/api/namedpipeapi/nf-namedpipeapi-connectnamedpipe)
for this state. Treat only that precise HRESULT from the wait as an abandoned
prospective connection, dispose the unaccepted pipe and retry with a fresh
instance under the same accept slot. Other errors still propagate and the retry
honors the Host cancellation token. The regression creates and closes the
first Windows client before starting its accept, then verifies a new client
can connect and transfer bytes. This does not change RPC, scheduler or ledger
contracts; the production comparison is rerun for the corrected tree.

## Process observation ownership qualification correction

The macOS resource-governance integration exposed a pre-existing concurrency
hazard in the process backend. A resource sampler refreshed the very
`System.Diagnostics.Process` instance whose lifecycle owner awaited exit
and read the exit code. The [.NET 10 implementation of Refresh](https://github.com/dotnet/runtime/blob/v10.0.16/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.cs)
clears its cached exited state; concurrently reading exit information is
therefore unsafe. The sampler now receives the PID and birth identity as
values, not the owner's Process. Linux observations check the root start
counter before traversing procfs; other platforms acquire a fresh independent
Process view, verify the birth token and observe only that view. No cached
exit state is shared with lifecycle supervision. Missing/changed identity
ends sampling rather than attributing another process. Resource telemetry
remains best-effort; exact child exit codes and failure propagation remain
strict. The backend regression includes concurrent groups of short children
with distinct nonzero exits across sampling intervals and checks exact
completion evidence. No scheduler, durable ledger or wire contract changes.
