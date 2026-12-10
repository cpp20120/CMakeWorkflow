# Assembly dependency inversion — Architecture policy

Status: Phases A–E3b retired all ten original legacy exceptions. F1/F2 harden the project graph
and narrow verified friend access; F3 runtime, analyzer and cross-platform acceptance remains separate.
This complements the [execution engine ADR](Execution-Engine-Architecture-ADR.md).

## Policy and enforcement

An edge `A -> B` means A has a direct `ProjectReference` to B. The current reviewed graph has 36
production projects and 150 direct edges; the Phase A baseline had 25 projects, 67 edges and ten
legacy exceptions. Scope is top-level `src/*/*.csproj`, including the ETW helper and Capnp tools.
The embedded ProjectSdk consumer fixture, tests and benchmarks are not production modules.

[Architecture.Dependencies.targets](../../eng/Architecture.Dependencies.targets) defines direct
permissions, not mandatory references. There is no legacy exception mechanism. New modules and edges
must be reviewed in the same patch. Host and CLI may compose concrete implementations; lower modules
must not depend on the CLI. Keep independent client, evidence, project-model and storage boundaries.

Run from the root (no NuGet package restore, production compilation or native workload is required):

```sh
dotnet msbuild eng/Architecture.proj -t:Validate -m
```

The direct classifier runs before production project build preparation and SDK transitive inclusion.
The explicit gate collects evaluated Release project snapshots, validates completeness, then computes
reachability over the whole production graph with [Architecture.Graph.cs](../../eng/Architecture.Graph.cs)
using the SDK's RoslynCodeTaskFactory. Existing fast-gate CI invokes this command on each OS.
The global check runs in the explicit gate, not on every individual project compilation.

| Diagnostic | Meaning |
| --- | --- |
| CMWFARCH001 | Unregistered production module |
| CMWFARCH002 | Unapproved direct reference |
| CMWFARCH004 | Missing, duplicate or incomplete snapshot, or unregistered endpoint |
| CMWFARCH005 | Dependency cycle (with witness path) |
| CMWFARCH006 | Forbidden reachable module (with witness path) |
| CMWFARCH007 | Production friend without a dependency on its owner, or unapproved SourceTools friend |

CMWFARCH003 is retired. Direct fixtures check registration, allowed/forbidden references and canonical
full paths. Graph fixtures exercise a valid graph, a cycle, an indirect forbidden path, an unregistered
endpoint and a friend grant without a dependency. Existing managed boundary tests independently
inspect CLR assembly references and representative type ownership. SourceTools also has a CLR test for
its exact friend set. Client is permitted to own StreamJsonRpc in the Developer/Administration closure.

This is not a security sandbox or an exhaustive semantic audit. The project graph is evaluated in the
selected configuration before SDK transitive reference synthesis. It does not cover arbitrary binary
references, package internals, reflection or references injected by later build targets. The friend graph
checks evaluated InternalsVisibleTo items for production recipients, not arbitrary AssemblyAttribute
items, source attributes, or test/benchmark access. CLR boundary tests complement it for selected modules.
Other conditional configurations need their own builds. Keep transitive SDK references enabled; a full
semantic inventory must precede any global change to that behavior. Do not copy the repository gate into
an external consumer package.

## Phase A graph (reviewed baseline)

Names use the `CMakeWorkflow.` prefix unless the name is `CMakeWorkflow` or starts with `Capnp.Managed`.
The table is the original Phase A snapshot for comparison. See Phase B1 below for the changes; the MSBuild policy is authoritative for the current graph.

| Project | Accepted direct edges | Temporary legacy edges |
| --- | --- | --- |
| `CMakeWorkflow` | `CMake`, `Campaigns`, `Client`, `Core`, `Developer`, `History`, `Host`, `Pipelines.Coordinator`, `Profiling`, `Sources`, `Storage.Documents`, `Tooling` | — |
| `Binary.Capnp` | `Contracts`, `Capnp.Managed` | — |
| `CMake` | `Contracts`, `Core`, `Tooling` | `Binary.Capnp` |
| `Campaigns` | `CMake`, `Core`, `Storage.Documents` | — |
| `Client` | `Contracts` | — |
| `Contracts` | — | — |
| `Core` | `Contracts` | — |
| `Developer` | `Client`, `Scripting`, `Sources` | `CMake`, `Host`, `Pipelines.Persistence`, `Storage.Documents` |
| `EtwStackReader` | — | — |
| `History` | `Contracts` | `CMake`, `Campaigns` |
| `Host` | `CMake`, `Campaigns`, `Core`, `History`, `Profiling`, `Sources`, `Storage.Documents`, `Tooling` | — |
| `Pipelines` | — | `Binary.Capnp` |
| `Pipelines.Coordinator` | `Client`, `Pipelines.Persistence` | — |
| `Pipelines.Federation` | `Client`, `Pipelines.GitHub` | — |
| `Pipelines.GitHub` | `Pipelines.Persistence` | — |
| `Pipelines.Persistence` | `Core`, `Pipelines`, `Storage.Documents` | — |
| `Profiling` | `CMake`, `Core`, `History`, `Storage.Documents` | — |
| `Scripting` | `Client`, `Contracts` | — |
| `Sources` | `Core`, `Capnp.Managed` | — |
| `Storage.Documents` | `Binary.Capnp`, `Core` | `CMake`, `Pipelines` |
| `Tooling` | `Binary.Capnp`, `Core` | — |
| `Capnp.Managed` | — | — |
| `Capnp.Managed.CodeGen` | `Capnp.Managed.Schema` | — |
| `Capnp.Managed.Compiler` | `Capnp.Managed.CodeGen` | — |
| `Capnp.Managed.Schema` | `Capnp.Managed` | — |

## Ownership and migration sequence

No target assembly count is mandated. First extract stable ownership and remove a dependency; split an assembly
only when its responsibilities require a distinct boundary. Do not turn the public SDK Contracts package into
a dumping ground for internal reports, checkpoints, wire DTOs and storage-specific types.

| Phase | Boundary and concrete starting points | Exit criteria |
| --- | --- | --- |
| A | Inventory and MSBuild policy | Gate passes; all current legacy edges explicitly identified for the initial scope. |
| B | Execution evidence and neutral contracts: `CMake/Reporting`, `CMake/Recovery`, `CMake/Execution/WorkflowDispatchBinding.cs`. Separate models from codecs and CMake-specific state. | New neutral evidence ownership; storage and History can consume reports without importing executor implementation. No wire byte changes. |
| C | Document-store mechanisms vs typed repositories/codecs: `Storage.Documents/WorkflowDocuments.cs`, historical/campaign evidence files, `Pipelines/PipelineNativeManifest.cs`. | Generic storage no longer imports CMake or Pipelines implementation; pipeline model/planner no longer imports Capnp. Retire the corresponding exceptions. |
| D | Domain adapters and analytics: CMake domain execution, Profiling, Campaigns, History. Keep the existing Core scheduler/process backend. | History consumes evidence, not Campaigns or CMake executors. No changes to admission or recovery semantics. |
| E | Developer SDK vs workspace administration and local composition: `Developer/Workspaces`, `LocalDeveloperHost`, Host services. | Developer client surface uses client/authoring contracts; composition roots own concrete Host, CMake and storage implementations. Retire the four Developer exceptions or document a narrower independently reviewed boundary. |
| F | Enforcement and compatibility | Inspect friend grants and actual CLR dependencies; enforce the final graph, check solution and package APIs, NativeAOT and all durability/persistence fixtures. |

### Constraints on every extraction

- Preserve manifest schemas, RPC method names and wire shapes, canonical Capnp bytes, content identities,
  storage epochs, CAS addressing, migration receipts and History metric meaning. Any intentional change needs its
  own ADR and compatibility tests, not an incidental architectural rename.
- Keep durable acceptance, operation identity, dispatch write-ahead and one-shot resume semantics unchanged.
  Preserve lease ownership and cancellation behavior. There is no cross-store or external-process transaction.
- Preserve the public Client/Contracts package boundary and scripting authoring behavior; review API inventory
  changes. Internal namespaces may initially remain unchanged during a project move to reduce risk.
- Do not introduce generic repository abstractions over unrelated storage invariants. Ports should express
  concrete use cases and be owned by their consumers; typed codecs remain versioned adapters.
- Every phase should have an independent commit and runnable tests. Use the existing Release analyzer and
  NativeAOT gates, targeted storage and fault-injection suites, and the 30 DagFlow authoring-parity cases when
  available. Phase A does not claim that any execution or storage behavior has been revalidated.

Before the Control Plane is introduced, resolve ownership of workspace administration, Host operation authority,
execution evidence and storage. Do not require distributed scheduling or a new persistence protocol as part of
this dependency-only refactor.

## Phase B1 — execution evidence and ordered journal extraction

Current policy: 27 production projects, 89 direct edges (80 accepted, 9 legacy). The increase in direct
references makes existing consumers explicit; the storage-to-executor edge and its transitive path are gone.

- `Execution.Evidence` owns the report model closure: reports, node results, terminal report identity,
  CMake observations, artifact evidence, environment/toolchain identity, event/reconciliation models and
  profile evidence. It depends only on `Contracts`. The existing CMake/Core namespaces remain unchanged
  intentionally; assembly ownership, not a namespace rename, is the boundary. The public Client/Contracts
  package surface is unchanged. The internal implementation assemblies are not binary-compatible with a
  partial replacement: rebuild the complete application.
- `Execution.Persistence` owns the report/checkpoint Capnp codec, the shared source-generated JSON context,
  ordered command journal and its historical verification/parser. It depends on Evidence, Core, Contracts,
  Binary.Capnp and Capnp.Managed, using the existing SQLite package versions; it never depends on the CMake
  executor. Existing code, schema, serialization member
  ordering, SQL and hashing preimages are retained. The checkpoint envelope remains an internal persistence
  type. This is a typed persistence implementation, not a second scheduler or a generic repository.
- Core's physical-directory canonicalizer is the unchanged component-by-component algorithm previously
  owned by `TwoTargetWorkflow`, along with the existing OS-specific path comparer. CMake build leases and
  document repositories share it. No lexical path normalization is substituted for physical identity. The
  ordered command JSON projection calls the same `DurableByteWriter` directly; its previous checkpoint wrapper
  used no recovery-fault callbacks for this call.
- `Storage.Documents -> CMake` is retired from the policy. Storage now consumes Evidence and Persistence;
  it has no direct or transitive dependency on the CMake executor. Its typed repositories still know about
  the ordered journal and pipeline schemas; further domain/storage separation belongs to Phase C.
- CLI, CMake, Campaigns, Developer, History, Host and Profiling explicitly reference the new evidence and
  persistence assemblies they consume; Core references Evidence for its extension result. `CMake -> Binary.Capnp`
  remains legacy debt: dispatch bindings, standalone evidence and historical dispatch are not yet extracted.
  History still uses CMake standalone report loading and Campaigns. Do not remove those policy entries yet.

Verification: the existing Storage.Documents test harness checks the actual CLR assembly owners and references,
not just the MSBuild declarations. Continue to run the NativeAOT document smoke, Host native report/checkpoint
and recovery suites, campaign and History suites, and the original architecture gate. This extraction does not
introduce a storage epoch, migration or new wire schema. Full build/test results must be recorded separately.

## Phase B2 — dispatch binding and standalone persistence

Current policy: 27 production projects, 88 direct edges (80 accepted, 8 legacy). The legacy direct edge
`CMake -> Binary.Capnp` is retired. `CMake` still has a **transitive** dependency on binary support through
`Execution.Persistence` and `Tooling`; the executor itself no longer imports the generated wire API or SQLite.
Do not confuse this extraction with full inversion of execution persistence ports.

- `WorkflowDispatchBinding` remains the CMake-specific projection of an admitted plan. It resolves cache
  fingerprints and computes the existing ordinal environment hash, retaining the OS-specific path comparer.
  Only typed projected fields cross into `Execution.Persistence/Execution/WorkflowDispatchBindingCodec.cs`.
  Runtime environment values are not passed to the encoder. Node order, dependency order, manifest artifact
  fields, vcpkg fields, document-plan feature fields and the two identity hash domains are preserved. The
  projection checks the existing maximum node count before allocating the projected list.
- `StandaloneWorkflowEvidence`, `IncrementalCheckpointRows`, `WorkflowCheckpoint` and `RecoveryFaults`
  now belong to `Execution.Persistence`. `StandaloneWorkflowAdmission` remains on the CMake side: it resolves
  cache profiles, constructs/verifies the dispatch plan and invokes the store with admitted bytes. The store
  no longer invokes a CMake planner or reads resolved toolchain state. The existing SQLite initialization,
  schema versions, checkpoint hashes, commits and recovery barrier names are retained. The existing
  `RecoveryFaultInjection` compilation flag follows the moved implementation; normal builds do not enable it.
- `CampaignTrialEvidence` moves to Campaigns, with existing History access and a test-only friend grant for
  History.Tests; the canonical path comparer is the same Core comparer used by the planner. The historical
  ordered dispatcher and its event model move to Profiling, their only production consumer. Their original
  namespaces and source code remain intact. Those domains still have existing binary evidence dependencies;
  domain-specific read-side separation is deferred to Phase D. No new production project references are added.
- Rebuild all implementation assemblies together. Public Client, Contracts and Scripting package APIs are
  unchanged; the public implementation types `WorkflowCommandDispatcher` and `WorkflowDispatchEvent`
  have changed assembly owner, not namespace. An already compiled consumer of those implementation types
  must be rebuilt. No forwarders or additional compatibility packages are introduced in this phase.

Verification gate (in addition to the Phase A and B1 checks):

```sh
dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release -p:TreatWarningsAsErrors=true -- --dispatch-binding-boundary-tests
dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release -p:TreatWarningsAsErrors=true -- --incremental-checkpoint-tests
```

The new dispatch test checks actual CLR assembly ownership and direct assembly references, and compares
canonical bytes and both identity hash domains against the frozen Phase B1 encoder for empty, unmanaged,
managed, source-bound, shared-runtime and cache-profile cases. Existing native standalone authority,
checkpoint/dispatch receipt, campaign, historical capture, recovery fault-injection and NativeAOT tests
remain required acceptance checks. There are no new wire schemas, migration epochs or generated bindings.
The static audit does not substitute for building and running these tests.

## Phase C — pipeline definition and native serialization separation

Current policy: 29 production projects, 94 direct edges (88 accepted, 6 legacy). Both Phase C exceptions
are retired: `Storage.Documents -> Pipelines` and `Pipelines -> Binary.Capnp`.

- `Pipelines.Definition` owns `PipelineDocument`, its stage DTOs, `PipelinePlan`, and the pure
  `PipelinePlanner`. It has no project or package dependencies. The planner is the existing bounded
  static validation and stable dependency-first ordering algorithm, not a dispatch or admission authority.
- `Pipelines` retains JSON authoring (`PipelineManifest`, its source-generated JSON context) and the
  provider-neutral artifact observation types. Its only project dependency is `Pipelines.Definition`.
- `Pipelines.Serialization` owns `PipelineNativeManifest` and depends only on the definition, Binary.Capnp
  and Capnp.Managed. The existing codec invokes the same pure planner for validation; no separate or
  weaker validation algorithm is introduced. All three moved files are unchanged byte for byte.
- `Storage.Documents` imports the versioned pipeline codec, not the pipeline authoring assembly or
  ledger/coordinator/provider implementations. Its project dependency closure excludes those modules.
  The typed store still knows the pipeline document kind and delegates validation to the codec, which
  in turn depends on the pure definition. This is intentionally not an opaque blob store, nor a claim
  that all typed repository dependencies have been inverted. Publication, canonical verification and
  retention retain their existing semantics and do not require new runtime codec registration.
- `Pipelines.Persistence` explicitly references its existing definition, codec and binary dependencies.
  Admission, migration, ledger SQL, immutable reference names and hashes remain unchanged. No new
  `InternalsVisibleTo`, storage epoch, wire schema, or public SDK type has been added. The moved
  implementation types retain their namespaces; rebuild all consumers together.

Verification in addition to the existing architecture and NativeAOT gates:

```sh
dotnet msbuild eng/Architecture.proj -t:Validate -m
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Pipelines.Tests -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Pipelines.Persistence.Tests -c Release -p:TreatWarningsAsErrors=true -- --pipeline-codec-tests
dotnet run --project tests/CMakeWorkflow.Pipelines.Persistence.Tests -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Storage.Documents.Tests -c Release -p:TreatWarningsAsErrors=true -- --execution-boundary-tests
```

The existing codec suite now also checks CLR assembly ownership and direct references. It retains
canonical roundtrip and exact JSON projection checks, and trailing-byte rejection; the migration suite
retains legacy ledger migration, receipt, interrupted-commit and corrupt-blob checks. The unchanged
source is strong static evidence of compatibility, not a substitute for executing these tests or
an independently captured pre-extraction binary golden fixture. Continue running native migration and
fault-injection CI. The remaining six legacy policy exceptions belong to Phases D and E.

## Phase D — History and campaign evidence boundaries

Current policy: 30 production projects, 102 direct edges (98 accepted, 4 legacy). Both History
exceptions are retired: `History -> CMake` and `History -> Campaigns`. History and Campaigns.Evidence
have no direct or transitive project dependencies on CMake, Campaigns, Profiling, Host or Developer.
The extra explicit references expose existing dependencies previously inherited through the executors.

- `Execution.Persistence/Reporting/WorkflowReportReader.cs` owns the existing standalone checkpoint
  and legacy JSON report reading/validation. `WorkflowQueries` retains its existing public entry points
  as forwarding methods; plan and target resolution stay with CMake. No new report format is introduced.
- `Campaigns.Evidence` owns the typed fuzz documents, report and canonical codecs, mutation and
  weak-memory document validation/projection, indexed corpus payload handling, and trial journal
  verification. History and campaign execution call the same verifier implementations. Journal digest
  inputs, old terminal migration validation, path guards, corpus binding, and LF/CRLF projection checks
  are retained. The corpus physical path still uses the same Core directory identity implementation.
- Trial admission, process dispatch, recovery, mutation execution and fuzz orchestration stay in Campaigns.
  The evidence assembly is a shared persistence component, not a pure domain or a read-only capability:
  it also contains the existing publication helpers used by Campaigns. It still uses Core, typed document
  repositories and binary codecs. New narrowly scoped friend grants preserve the existing internal
  evidence APIs during extraction; further visibility cleanup belongs to Phase F.
- History.Tests explicitly references Campaigns only to produce actual trial journals for its fixtures.
  Its boundary test checks the CLR reference closure of History and Campaigns.Evidence independently of
  the test harness. The regular History suite continues to exercise legacy/native imports and corruption
  rejection. Existing campaign tests cover the same retained evidence and recovery paths.
- `FuzzRunReport` changes implementation assembly owner; its namespace and properties are retained.
  Rebuild implementation consumers. There are no changes to public Client/Contracts/Scripting APIs,
  storage epochs, SQL schemas or Cap'n Proto bindings. The four remaining legacy exceptions belong to E.

Acceptance (in addition to existing B/C and NativeAOT checks):

```sh
dotnet msbuild eng/Architecture.proj -t:Validate -m
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.History.Tests -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Campaigns.Tests -c Release -p:TreatWarningsAsErrors=true
```

Run the existing native campaign recovery/codec tests in CI as well. Static graph/source verification
is not proof of successful compilation or runtime parity.

## Phase E1 — Developer, local hosting and workspace administration split

Current policy: 32 production projects, 119 direct edges (118 accepted, 1 legacy). Retire
`Developer -> Host`, `Developer -> Storage.Documents`, and `Developer -> Pipelines.Persistence`.
The last two edges are retired in E1 rather than left artificially in place until E2: the entire
cohesive workspace administration implementation moves together. The redundant Developer -> Sources
edge is also removed. Developer still depends on CMake and its lower-level execution persistence/tooling
closure; the remaining CMake dependency and deeper workspace storage/Host ledger boundaries are not
resolved by this extraction.

- `Hosting` owns `LocalDeveloperHost`, including its named pipe/Unix socket bootstrap, cancellation,
  client connection, observation and shutdown. It depends on Host, Client and Contracts; the client
  SDK does not depend on Hosting. Existing callers explicitly opt into this local composition module.
- `Workspace.Administration` owns the entire former Developer/Workspaces group, including the trusted
  RPC adapter, adoption and lifecycle services, retention/collection fences, deployment migration,
  graph inspection, CAS administration and experiment maintenance. It is a privileged local
  composition component, not a pure domain or unprivileged client API. Existing lease acquisition,
  offline checks, receipt verification, native ledger/SQL and path guards are unchanged. It still
  directly consumes Host ledger implementation, storage and pipeline repositories; do not treat it
  as a ready-made tenant-safe distributed control plane. Phase E2 can now address these internal
  administration/ledger boundaries without coupling Developer back to Host.
- All 22 moved C# files retain their original contents and namespaces. `LocalDeveloperHost`,
  `LocalWorkspaceAdministration` and their related public types change assembly ownership. Rebuild
  consumers and add a reference to Hosting or Workspace.Administration as needed; the CLI and the
  existing Developer AOT smoke consumer have been updated. Client, Contracts and Scripting package
  APIs, wire schemas, storage epochs, RPC protocol and CLI syntax remain unchanged. No type-forwarders
  are added, since a forwarder reference would reintroduce the dependency we are removing.
- Developer used the profiling executor assembly for one pure graph node factory. Move that exact
  factory to the existing CMake recipe layer and share it with Profiling. No runtime profiler changes
  or duplicated graph construction rules. This is a transitional owner until the CMake authoring
  boundary is separated in E3. Developer has no direct or transitive ProjectReference to Host,
  Hosting, Workspace.Administration, Storage.Documents, Pipelines.Persistence, Profiling, Campaigns,
  History or Sources. Existing internal access required by moved workspace code follows its new owner;
  obsolete Developer friend grants are retired. Remaining grants will be reviewed in F.

Verification in addition to the earlier phases:

```sh
dotnet msbuild eng/Architecture.proj -t:Validate -m
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Developer.Boundary.Tests -c Release -p:TreatWarningsAsErrors=true
```

The Developer project also rejects forbidden assemblies in its resolved compile reference set. The
managed boundary runner verifies assembly ownership and recursive CLR reference closure of all three
components. Existing workspace lifecycle, adoption, collection, deployment upgrade, CLI/RPC and Developer
NativeAOT smoke suites remain required; the managed boundary runner is not a substitute for them.


## Phase E2a — Shared workspace access and authority port

No project edges are added or removed. The existing policy still has 32 production modules,
119 direct references and one legacy exception (`Developer -> CMake`). This is an ownership
extraction inside already-approved lower-level dependencies, not a claim that the remaining
administration-to-Host dependency is inverted.

- `Core.Persistence` owns `WorkspaceReadPaths`, `WorkspaceDeploymentLease` and
  `OperationArtifactFile`. Both Host and offline administration use the same path containment,
  lease and descriptor-relative/no-follow file opener. Both partial declarations of
  `OperationArtifactFile` (read and create-only manifest publication) belong to Core,
  sharing the existing private native handle helpers. The Core implementation calls
  `DirectoryIdentity` directly, exactly as the previous `BuildTreeOwnership.CanonicalPath` and
  `WorkflowPlanner.PathComparer` forwarding methods did. No new filesystem policy or weaker
  path checks are introduced.
- `Execution.Persistence` owns `WorkflowLedgerPath`, including the existing legacy file/native
  directory reservation, metadata layout and redirect checks. Layout is distinct from the ledger's
  admission and execution semantics.
- `Core.Authority` owns the internal `IWorkspaceAdministration` port and `ApplicationRefusal`
  exception. Host remains responsible for translating the refusal into the existing RPC error DTO.
  The catalog is still server-selected, never selected by a client-supplied path. Existing internal
  visibility grants are sufficient; no additional grants or public types are introduced.
- `Workspace.Administration` still consumes `DurableAcceptanceStore`, `WorkflowStorageFormats`
  and operation graph evidence from Host. The next E2 slice must separate those ledger capabilities
  without moving RPC or process execution into persistence. This step does not make offline
  administration a distributed tenant-safe service.

Verification in addition to earlier phases:

```sh
dotnet msbuild eng/Architecture.proj -t:Validate -m
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release -p:TreatWarningsAsErrors=true -- --artifact-path-tests
```

The existing artifact test now also asserts CLR ownership, absence of executor/transport references,
read-only layout observation, workspace containment, binary reservation and pending-restore lease
behavior. The existing deployment lifecycle and workspace RPC tests remain required for runtime
compatibility. No RPC error codes, on-disk paths, SQL schema, epoch or wire fields change.

## Phase E2b — Durable operation persistence

- `Operations.Persistence` owns all partial declarations of `DurableAcceptanceStore`, including
  history intents, dispatch receipts, native/process checkpoints and deployment migrations.
- The ledger and its admission/evidence readers retain their original namespaces for source compatibility;
  the public RPC DTOs relocated with the ledger retain their original JSON contracts. Rebuild consumers.
- Host retains RPC transport, dispatch coordination, worker execution, and the public binary submission facade.
  The ledger's source materialization/planning adapter still depends on CMake; this is not yet a domain-neutral ledger.
- Binary admission and History database authorization use shared implementations; the RPC serializer is no longer
  needed to encode persisted node selections. A local source-generated string-array context preserves the same
  camel-case/default non-indented JSON settings (the RPC enum converters do not apply to string arrays).
- Workspace.Administration depends on Operations.Persistence instead of Host. Its compile-time and CLR boundaries
  forbid Host, Hosting and the CLI. Administration may use the Client SDK, including its transitive
  StreamJsonRpc dependency, but must not reference the transport directly. The CLR boundary test allows
  StreamJsonRpc only from Client in the administration closure. The ledger may depend on History, Sources, Tooling and document
  storage but not the Host runtime or profiling/campaign executors.
- Storage epochs, SQL, transaction boundaries, hash algorithms and canonical wire schemas are unchanged.
- The remaining original legacy exception is Developer -> CMake. More granular domain ports are future work.

## Phase E3a — CMake project model and toolchain resolution

- `CMake.ProjectModel` owns File API observation (both `CMakeInspection` partials), build-tree ownership,
  build context observation/validation, target resolution, SDK catalog, variant and Kit evidence,
  toolchain providers and their runtime descriptors. It does not own process dispatch or execution admission.
- Namespaces remain unchanged. The moved SDK catalog and variant evaluator embed the same resources with
  identical logical names; the physical resource/fixture locations are deliberately retained for existing tooling.
- Path comparisons call `Core.Persistence.DirectoryIdentity.PathComparer` directly, identical to the existing
  `WorkflowPlanner.PathComparer` forwarding property. No new path or lease semantics are introduced.
- Developer and CMake reference ProjectModel. CMake retains WorkflowPlanner, recipe authoring, workflow runner,
  compiler-cache execution, environment provenance, native vcpkg hook publication and toolchain admission.
- The compile-time ProjectModel guard and managed boundary test forbid dependency on CMake runtime, Host,
  Developer, operation persistence and RPC. The original Developer -> CMake legacy exception remains
  until E3b removes the remaining authoring/planning dependencies.
- Existing friend consumers of relocated internal types retain access for source compatibility; a narrower
  friend-assembly audit belongs to final enforcement. No wire or persistence schema changes.

Verification:

```sh
dotnet msbuild eng/Architecture.proj -t:Validate -m
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Developer.Boundary.Tests -c Release --no-build
dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release --no-build -- --sdk-catalog-tests
```

## Phase E3b — Workflow authoring and local source tools

- CMake.Authoring owns graph validation, plan projections, prerequisite indexing, recipe factories,
  manifest writing and their shared artifact helpers. CPU-set and cache-profile syntax checks have one
  implementation; runtime admission and compiler-cache registry resolution remain in CMake.
- CMake.SourceTools owns source formatting, both partial declarations of SourceFormatting and the
  file selection/backends. Local tool execution does not need the workflow executor.
- Developer references these modules and ProjectModel, not CMake. Its build-time and CLR closure
  gates reject CMake runtime. The last original legacy exception is removed.
- CMake retains workflow runner, runtime admission, dispatch, recovery, reporting integration and
  the executing TwoTargetWorkflow recipe. Namespaces and persisted formats remain unchanged;
  rebuild consumers of relocated public types. Friend grants are intentionally conservative until F.

Verification: Architecture.proj Validate, strict solution build, Developer.Boundary.Tests,
Host.Tests --workflow-dag-tests and the existing developer lifecycle / NativeAOT CI suite.


## Phase F1/F2 — final graph policy and conservative encapsulation audit

The direct policy has no legacy exemptions. The explicit graph gate independently verifies selected
transitive boundaries, all production cycles, snapshot completeness, and production friend reachability.
This prevents approving a new direct edge that accidentally reconnects a previously separated subsystem.
The graph currently contains 36 projects and 150 edges, with no cycles or original legacy exceptions.

Encapsulation decisions:

- SourceTools now grants internal access only to CMake (the execution-only FormatRequest.ReadGuard)
  and Developer (FormatFiles.Language and FormatFiles.IsEligible). All 11 other grants were removed.
  The remaining consumers use the public formatting API, and no implementation member was promoted
  to public to make this change. Its four direct references are retained for actual contract, filesystem,
  process/tooling and build-model uses.
- The other production friend grants have an existing graph path to their owner. Reachability is a
  necessary condition, not evidence that every grant is used. Do not delete the remaining grants based
  on names or textual search alone: shared internal members, generated code and test/benchmark
  consumers require semantic compilation checks. Existing grants outside SourceTools are retained.
- Keep the existing public Client/Contracts surface, linked SDK sources, namespaces and assembly
  identities. Authoring still consumes WorkflowJson from Execution.Persistence and evidence types;
  do not remove its direct references merely because ProjectModel also references them.
- No production algorithm, serialization schema, SQL or runtime dispatch code changes in F1/F2.
  F3 must validate the final compiled and published artifacts, including strict analyzers, fault injection,
  NativeAOT and supported OSes. The new graph task itself must also execute successfully on the SDK.

## Microsoft profile analysis workers

`EtwStackReader` and `PerfToolkitReader` have no production project references
or incoming production references. The architecture gate limits TraceProcessing
and Toolkit package references to their respective workers. See
[ADR 0028](../adr/0028-microsoft-profile-analysis-workers.md).
