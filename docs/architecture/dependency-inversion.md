# Assembly dependency inversion — Phase A baseline

Status: Phase A gate and Phase B1 evidence extraction implemented; the remaining phases are in progress or proposed. This complements the
[execution engine ADR](Execution-Engine-Architecture-ADR.md). That ADR describes operation authority,
scheduling and domain truth; this document concerns **compile-time project dependencies**.

## Policy and enforcement

An edge `A -> B` means A has a direct `ProjectReference` to B. The baseline covers 25 top-level
`src/*/*.csproj` projects and 67 direct edges (57 accepted for the current phase, 10 explicit legacy edges).
It includes the four projects not listed in the main solution; the embedded `ProjectSdk/ecosystem-v1/Consumer.csproj`
is a generated consumer fixture, not a production module. Tests and benchmarks are not production modules.

The authoritative list is [Architecture.Dependencies.targets](../../eng/Architecture.Dependencies.targets).
An accepted edge is permission, not an obligation or a claim that every type crossing it is well placed.
An explicit legacy edge is a temporary migration debt, with a reason and phase. A new edge or unregistered
module fails the gate; removing a legacy edge without deleting its exception also fails. When introducing
an assembly, review its ownership and allowed dependencies in the same patch. Never promote a legacy edge
just to silence a build failure. Host and CLI may reference concrete implementation assemblies as composition
roots; no lower module may reference the CLI. Keep Contracts, Client, Scripting and Core free of execution
implementation dependencies. Capnp.Managed and its schema/compiler tools remain independent of CMakeWorkflow.

Run from the root (no NuGet package restore, native build or workload execution is required by this target):

```sh
dotnet msbuild eng/Architecture.proj -t:Validate -m
```

The same classifier runs before normal production project build preparation and before SDK transitive reference
inclusion. CI runs the explicit gate on each fast-gate OS, including projects outside the solution. Diagnostics:
`CMWFARCH001` unknown module, `CMWFARCH002` unapproved direct reference, `CMWFARCH003` stale legacy exception.
The fixture suite covers allowed/forbidden references, full-path normalization, lookalike filenames, live and
retired legacy exceptions and unknown modules. It tests classification; ordinary validation emits the errors.

This is not a security boundary or a full semantic architecture audit. The gate inspects evaluated direct
`ProjectReference` items before the SDK synthesizes transitive references. It does not inspect CLR type usage,
package/assembly references, reflection, friend access, generated code or MSBuild targets that mutate references
later. Conditional configurations are covered only when evaluated. The existing graph is acyclic; reviewing new
edges must preserve acyclicity (normal MSBuild graph/build also rejects cycles). Transitive visibility is retained
for now: do not globally disable it until actual type dependencies are inventoried. Friend grants are a separate
part of phase F. The gate must not be copied into an external consumer package or used as an SDK restriction.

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
