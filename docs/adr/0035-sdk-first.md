# ADR 0035: SDK-first application platform (P18–P19)

Status: proposed, incremental. P18.0 baseline recorded; **no CLI capability may be retired until P18 parity has passed**. The requested breaking change is removal of the user-facing CLI, not a second CLI or an argument dispatcher behind an API.

## Qualified baseline

P17 PR [#26](https://github.com/cpp20120/CMakeWorkflow/pull/26) was fully qualified at `99f21014e57239bfc2a286621e750ba836c41b4f` (13/13 workflows). Owner approved the merge; current main is `6f48ce5a06ddab4355d1ff1bdae1c26b8c3bf28b`. [GitHub comparison](https://github.com/cpp20120/CMakeWorkflow/compare/99f21014e57239bfc2a286621e750ba836c41b4f...6f48ce5a06ddab4355d1ff1bdae1c26b8c3bf28b) reports ahead one, behind zero, no changed files. The feature branch `feature/p18-p19-sdk-first` starts at that exact current main. Baseline tree: `75c399a3ea281b9e4adf206b39c59315f2ee27ec`.

- [Push CI](https://github.com/cpp20120/CMakeWorkflow/actions/runs/53304999713) and [PR CI](https://github.com/cpp20120/CMakeWorkflow/actions/runs/53305005334): strict compile/analyzer and full test/publish 6/6 in each, Windows x64, Linux x64 and macOS ARM64, package-only SDK/headless/plugin and independent NativeAOT consumers.
- [P13 managed/R2R live](https://github.com/cpp20120/CMakeWorkflow/actions/runs/53304999698) 6/6, [Docker](https://github.com/cpp20120/CMakeWorkflow/actions/runs/53305005305) 7/7 including external package-only mixed DAG, [provisioning](https://github.com/cpp20120/CMakeWorkflow/actions/runs/53305005314) 5/5, [P10 native service deployment](https://github.com/cpp20120/CMakeWorkflow/actions/runs/53305005301) both Unix OS; SSH, Cap'n Proto and ETW passed. Real dedicated non-admin Windows SCM service-manager acceptance remains a separately documented condition; do not imply this ran.
- [P17 exact paired ABBA artifact](https://github.com/cpp20120/CMakeWorkflow/actions/runs/53304999681/artifacts/18470896208), digest SHA256 `22701c7e990fffd4464f41f8bd44292ec046bcd5f3bf16640fa8850083ffa59c`: SDK 10.0.405, .NET 10.0.16, Linux AMD EPYC 9V74, same runner per pair, candidate R2R size 241,954,897 B (234,262,645 without symbols), CLI catalog 103.308 ms, Host readiness 103.367 ms, settled RSS 83,793,920 B, idle CPU 0 ms/s at resolution, 16 threads, 176 descriptors. Existing 12 scheduler and 30 storage workloads measured ABBA, no sustained scheduler/storage regression; plugin discovery/activation/drain/GC and real broker local/IPC/mTLS raw data retained. These historical figures provide context; final P18/P19 performance uses a fresh paired comparison against this main commit, identical runners, flags and SDK with SDK-native startup/call measurements instead of pretending deleted CLI startup is comparable.

### Source-derived baseline

Run the following from the baseline tree to regenerate the inventory:

```sh
dotnet run --file tools/scripts/p18-source-inventory.cs -c Release -p:TreatWarningsAsErrors=true -- "$PWD" "$PWD/docs/adr/p18-inventory"
```

The engineering tool uses Roslyn syntax and tracked source/project files. It is not a production dependency or a runtime dispatcher.

| Inventory artifact | Baseline scope | Interpretation |
|---|---:|---|
| [Projects and direct references](p18-inventory/projects.tsv) | 48 tracked production project files, 372 project/reference/link records | Actual direct edges incl source links; centralized package versions remain in Directory.Packages.props. See [P17 root dependency graph](0034-production-dependencies.md) for the architecture-level view. |
| [CLI source candidates](p18-inventory/cli-source-candidates.tsv) | 105 source files | Conservative candidates; 44 command-folder C# files plus Program.cs, 7,522 source-text lines in the CLI project; other candidates include real CLI handlers in Hosting/Tooling/History/Campaign/Profiling/CMake, and external tool/worker/app code that must not be deleted merely because it accepts arguments. |
| [Grammar evidence](p18-inventory/cli-grammar-evidence.tsv) | 2,682 source-located literal evidence rows | Parsed routes, patterns, switches, options/comparisons; intentionally overinclusive. These are **not** 2,682 commands or parity claims. Explicitly classify dynamic routes, helper parsers, defaults, combinations, aliases and semantic errors in P18.1. |
| [Public source declarations](p18-inventory/public-source-declarations.tsv) | 869 declaration rows in exported Client/Contracts/Scripting/PluginSdk/Framework/MEF/ServiceBroker projects | Source-level declaration snapshot incl properties/records/interfaces; not a compiled ABI claim; compare with existing [external SDK metadata inventory](../api/public-api.md) and [framework API inventory](../api/application-framework-api.md). Preserve wire schema versions and public SDK contracts unless a concrete necessary change is justified. |

Final CLI file/LOC counts will use this baseline plus verified CLI-only code in secondary assemblies, distinguishing mixed files and retained essential entrypoints from physically removed code. Grammar evidence alone is not a semantic inventory. P18.1 will add checkable capability IDs, source entrypoint, variants/parameters/results/errors/ownership, existing service/SDK mapping, mode and exact qualification evidence. No unverified entry may be marked parity-complete.

## Design and sequencing

The established application component graph, DI scopes and service ownership remain the composition mechanisms. Stateless computation and storage libraries remain libraries. Classify each CLI handler's responsibilities before moving them: existing application operation, transport adapter, offline exclusive administrative operation, client-side composition, or solely argument binding/rendering. Migrate actual uniquely held application policy rather than making an RPC route for each CLI command. Do not send CLI argument arrays, launch a user CLI or parse stdout inside the Client SDK; preserve structured request/result/error/operation handles, async/cancellation/progress/event streams and durable reconnect/recovery. The process launch dependency on `host serve` today is a Host lifetime seam, to be replaced by minimal dedicated executable entrypoints, not a command-language transport. External process adapters are not CLI dependencies on CMakeWorkflow's own user commands.

Maintain typed offline administrative API with explicit exclusive leases, ownership and quiescence. Preserve existing auth, resource governance and binary IR/Cap'n Proto/durable ledger/RPC. NativeAOT compatibility remains on Client and specialized workers; managed application and plugins remain CoreCLR/R2R. Reuse standard Microsoft and P16/P17 infrastructure; no new container, mediator, parallel command framework or CLI compatibility facade.

## Completion gates

- [x] **P18.0** Baseline actual main/graph/contracts/qualifications recorded and independently verified.
- [x] **P18.1** Exhaustive real-source semantic capability matrix, including all subcommands, aliases, parameter variants and error/ownership rules; source evidence reconciled with hand-verified grammar and actual tests.
- [ ] **P18.2** Every application operation in a cohesive application service or explicit offline service with correct lifecycle/ownership; shared implementation used by current CLI and SDK during the migration.
- [ ] **P18.3** Complete typed Client SDK, local/remote, operations/events/cancellation/recovery and offline administration; no hidden CLI invocation.
- [ ] **P18.4** Every matrix entry verified with actual independent package-only clients, real applicable integration modes, examples migrated, consumers identified (including VS Code); qualified P18 completion commit before P19.
- [ ] **P19.1** Physically remove user CLI parser/routing/handlers/help/binding/presentation/deps/executable/artifacts after parity, not a deprecated facade; retain only essential transport/Host/worker/service entrypoints and external tool adapters.
- [ ] **P19.2** Migrate all repository consumers, actions, release/test infrastructure, docs/examples; inventory external integration dependencies and provide programmatic alternatives, no unapproved changes to external repositories. Breaking-change migration guide.
- [ ] **P19.3** Architecture gates enforce no production dependency on CLI, no dispatch in Client, no application policy trapped in executable entrypoints, independent contracts/transport/services/hosting/client, preserve bounded binary contracts.
- [ ] **Final qualification** Strict WAE solution, unit/integration/regression/architecture, actual platform deployment/Docker/SSH/provisioning, published self-contained R2R Windows/Linux/macOS, package-only SDK and NativeAOT consumer, real plugin lifecycle, paired P17 performance comparison (Host RSS, size, startup; typed SDK throughput/latency; scheduler/storage/RPC/durable execution). Report actual deleted commands/files/LOC, API and graph delta, exact SHA CI, raw benchmarks and residual caveats.

One feature branch and one PR, separate verified commits per vertical slice. No automatic merge and no test weakening.

Baseline verification: strict Roslyn inventory runner succeeded twice against the unchanged tracked production tree; the four TSV outputs were byte-identical. Architecture dependency policy passed for 47 governed production projects and all fixtures (the source inventory also includes the separately tracked nested project). The checked P17 merge tree and original full qualification runs above are the controlling pre-P18 runtime evidence. P18.1 capability semantics and actual parity are not claimed by the extractor.

P18.1 source review: all 49 registered prefixes (expanded real declarations, including foreach aliases) reconciled with 372 leaf/behavior rows and common grammar. All 105 conservative source candidates explicitly classified for extraction/retirement versus retained domain algorithms/external processes/transport/worker. The strict inventory validator passes complete source review and exact CLI option-spelling reconciliation; 902 source-located test/consumer candidate references supplement the named baseline test families. The strict `--require-parity` gate intentionally refuses because 372 rows still lack independently qualified parity. No claim of API completeness or removal authorization. See [matrix](p18-inventory/capabilities.tsv), [coverage](p18-inventory/route-coverage.tsv), [candidate disposition](p18-inventory/candidate-disposition.tsv), [test/consumer candidates](p18-inventory/test-and-consumer-evidence.tsv), [shared grammar](p18-inventory/shared-grammar.tsv). The verified tests/links per individual row must be added during vertical API/SDK migration; the validator is an inventory integrity gate, not evidence that tests passed.

### P18.2 slice: trusted plugins and artifact authoring

`CMakeWorkflow.Application` is a managed **controller** package, separate from the
AOT transport client. `TrustedPluginModule` registers `ITrustedPluginService` in
the existing module graph and Microsoft DI. Typed requests cover metadata discovery,
versioned scoped invocation, validated legacy external JSON authoring and canonical
binary workflow composition. `WorkflowArtifactWriter` publishes canonical frames
atomically, preserving create-new semantics and flushing durable bytes. The CLI
only binds/presents results during P18; there is no CLI invocation from application
services. Trust is explicit; collectible ALC is not a security sandbox.

Local strict builds (0 warnings/errors), architecture 48/48, and an independent
package-only consumer passed discovery, literal invocation, incompatible versions,
re-invocation, legacy authoring byte parity, canonical binary comparison, no
overwrite, and cancellation checks using independently built plugin fixtures.
A local preview feed contains the 22-project dependency closure; it is not a
public release. The binary comparison is against the compatibility binder using
the same input and destination directory. Existing lifecycle/unload and real mixed
workflow tests remain in CI. The matrix remains pending until remote qualification
and each row's full evidence are recorded.

### P18.2 slice: script application service and explicit stream transport

`WorkflowScriptModule` exposes `IWorkflowScriptService`, separating trusted
file-based compile, explicit output format export, prepare-only preflight, exact
durable execution preparation, explicit start, and reconnect/recovery. The caller
owns diagnostic streams and chooses connection lifetime. The existing
`LocalDeveloperHost.ObserveOwnedWorkflowAsync` now owns the bounded durable
cancel-and-drain policy for owned local execution; remote handle observation
remains non-owning. Existing historical CMake JSON ingress is explicit only;
new native CMake and Docker authoring continues to stage canonical binary
frames. The CLI only binds connection settings, formats results and selects
the requested start/observation mode while P18 compatibility remains.

`CMakeWorkflowClient.ConnectStreamsAsync` consumes an already authenticated
reliable stream pair, transfers stream ownership, honors a local handshake
deadline and never launches or parses an application CLI. The standard existing
RPC formatter, capability exchange and durable operations are unchanged.
The private stdio Host executable is bootstrapped by the independent consumer
only in the test fixture.

Strict Release builds passed for Client, Application, Hosting and CLI.
The 25-project preview package closure and independent ScriptController
passed real CMake configure/build/CTest, canonical frame digest comparison,
prepare-only no-dispatch, exact durable replay over a newly launched stdio
Host, script compiler diagnostic/argument behavior, process artifact compile,
no-overwrite and cancellation. Local CMake 4.1.2/Ninja 1.13.0; the local
environment disallows Unix-domain sockets, so the real local qualification
uses its existing stdio RPC transport. The managed package-only AOT smoke
with reflection disabled passed direct stdio handshake and operation listing;
local NativeAOT publish is not qualified because the sandbox cannot establish
the MSBuild ILLink task-host IPC (MSB4216/MSB4027). Cross-platform actual
NativeAOT and local persistent-Host/Compose integration remain CI checks.

### P18.2 slice: offline artifact store administration

The existing `CMakeWorkflow.Workspace.Administration.ArtifactCas` implementation
(namespace `CMakeWorkflow.Developer.Workspaces`) is now a public typed
offline/controller API. It exposes explicit indexed initialization,
versioned legacy action/receipt import, finalized SDK operation import, receipt
lookup, verified download, pin/unpin, action-reference release and preview/apply
collection. `ArtifactStoreModule` provides the store factory through standard DI;
the caller chooses an explicit local store root. The CLI and remote stash
bind and present these same APIs. Existing namespace/deployment leases,
source-before-destination order, verified hashes, immutable binary receipt,
SQLite reference transactions, create-new output and fault-injection boundaries
remain the same. No Host or user CLI is launched by the offline package.

Independent CasController consuming only the packaged Workspace.Administration
closure passed both key policies; missing and corrupt legacy payload rejection
without partial receipt commit; concurrent import, retry, immutable legacy
evidence, no new JSON references, verified fetch, no overwrite, tamper and
cancellation refusal; pin/unpin, action-root retention, dry-run and exact
unreachable-blob collection. Independent ScriptController also imported and
verified an actual finalized native workflow report from a live stdio Host.
Strict Workspace.Administration/Application/CLI builds, 48/48 architecture gates,
and 53 exact historical CLI compatibility cases passed locally. Full platform,
fault-injection and external remote parity evidence remain required before
marking the matrix rows qualified.

### P18.2 slice: offline pipeline ledger migration

`IPipelineStorageAdministration` and typed plan/approval/offline apply/result
records expose the existing PipelineLedger migration from
Workspace.Administration. PipelineStorageModule uses standard DI, and the CLI
binds and presents only these typed operations. Planning preserves the ledger
and publishes the exact existing binary approval frame; the SQLite cutover
runs off the caller thread under the existing exclusive deployment lease and
digest/fingerprint checks, verified backup, transaction/receipt and recovery
fault points. No persistence schema or native format was changed.

Independent PipelineStorageController (only the Workspace.Administration
package) passed a historical v2 fixture: exact approval digest, wrong/stale
approval refusal, cancellation, live shared owner lease refusal, verified
unchanged historical backup, native authoritative JSON-column removal, exact
operation/stage/child evidence, one migration receipt and idempotent retry.
Existing pipeline migration/fencing/concurrent admission/recovery/blob integrity
regression also passed. Strict Workspace.Administration/Application/CLI
builds and architecture 48/48 passed. Cross-platform interrupted CLI/SDK
qualification remains in the unchanged CI regression plus the package-only
consumer gate.

### P18.2 slice: workspace authority and offline lifecycle

The existing WorkspaceLifecycleService is now public for capability discovery,
exact archive/retire/restore plans, approved file-plan apply, archive
verification and admitted restore resume. Raw frame apply remains internal;
transition plan creation accepts only a restore or retirement. WorkspaceCatalogAccess
opens the same explicit/configured/default catalog authority and existing fault
hook. WorkspaceAuthorityModule supplies that factory via standard DI to the
current CLI; Node/.NET workspace binders use the same authority API. The already
public catalog retains typed lifecycle migration/inspection/receipt operations.
Native storage, domain leases, quiescence, durable lifecycle intents and
recovery are unchanged.

Independent WorkspaceLifecycleController consuming only the packaged
Workspace.Administration library passed real two-domain native document
archive/verify, nested-path and wrong-approval refusal, retirement with
unchanged original data, restore with divergent destination refused intact,
exact native document identities and unrelated workspace preservation,
restore resume/replay and tamper rejection. Strict WAE Workspace.Administration,
Application and CLI builds plus architecture 48/48 passed locally.
Fault-interrupted restore and remote/persistent Host modes remain full CI
qualification; no CLI-only functionality was removed.

### P18.2 slice: consolidate offline Workspace administration

The preexisting LocalWorkspaceAdministration facade now exposes canonical
retention plan publication/approved application, exact policy revision lookup,
pin/lease observation at a single injected clock, detailed graph scope,
fail-closed generation matching and policy evaluation. Existing collection
planning, approval, execution and recovery APIs are used directly by the CLI;
typed storage probing and adoption review use the same authority facade.
Lifecycle calls are likewise consolidated on the existing facade, with the
native lifecycle engine kept internal instead of adding a second exposed API.

Independent WorkspaceRetentionController package-only verification passed
canonical policy bytes, no overwrite and bad digest refusal, exact activation,
pin/lease observation including clock rollback, incomplete raw graph with
unresolved policy evidence, generation mismatch refusal, coordinated approved
collection, mapped-reader fence, exact native deletion and receipt/resume
replay. Existing native collection planning/execution CLI acceptance passed.
WorkspaceLifecycleController rerun through the consolidated facade passed.
Strict Workspace.Administration/Application/CLI builds, architecture and
53 historical CLI cases passed. Cross-platform/fault/remote and remaining
individual parity cases are still required.

### P18.2 slice: native deployment storage administration

IDeploymentStorageAdministration and the standard DI DeploymentStorageModule
expose native initialization, read-only format inspection, exact reviewed
inventory (including external roots and approval SHA), offline upgrade, backup,
verify and restore. The existing native deployment routines retain their
exclusive lease, exact frame, approval, backup, epoch fence and recovery;
their upgrade/restore result is now typed rather than interpreted from text.
The CLI alone prints the original status messages. Restore requires explicit
confirmation of no later external effects.

Independent DeploymentStorageController package-only verification passed a real
native epoch-11 ledger, canonical plan, wrong/stale digest refusal, epoch-12
upgrade and exact committed replay, pre-upgrade backup and restore to original
vacant path, divergent-state refusal, restore replay, external-store refusal
without opt-in, multi-store backup/verified recovery, and tamper verification
failure. Strict build, architecture48/48 and 53 old CLI cases passed. Historical
writer/operation evidence and fault interruption are still qualified by existing
CI; current local fixture is not a replacement for the full historical run.
