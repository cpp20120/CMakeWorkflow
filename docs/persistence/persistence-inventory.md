# Production persistence inventory

The first table records the baseline at b56f06083a36a67a8d62404e930641b7cbcb4b21. The current authority and exclusions are summarized at the end of this inventory. Public formats and mutable state have independent lifecycle and compatibility constraints.

| Owner and implementation | Existing representation and identity | Mutation and recovery contract | P4 disposition |
| --- | --- | --- | --- |
| CMake and Contracts, WorkflowManifestBytes, WorkflowDefinitionJson, recipe writers | Public workflow JSON schema 1/2. SHA-256 includes original whitespace and final LF. | Create-only generation where used for content addressing. User-authored inputs can change between admissions. | Retain JSON input and exact legacy identity. The separate generated production workflow codec and explicit archive are implemented. |
| Host, ManifestPublication and workspace read paths | Anchored JSON publication under a path authorized by the Host. Exact manifest hash on each boundary. | Create-only, no-follow access, bounded to the authorized workspace. | Explicit bounded binary publication reuses the existing anchored staging path and verifies the exact frame on upload and probe. |
| Host, DurableAcceptanceStore and DurableWorkflowExecutor | SQLite operations.sqlite holds exact JSON snapshot BLOB, request digest, operation ID, base path and selection. Other domain types also use the immutable request ledger. | Idempotent request admission, dispatch authorization, running evidence, reservations, resume claims and finalization have separate transitions. A matching retry retains its original snapshot. | Retain transactional ledger. The archive copies a verified accepted snapshot and commits references without changing the ledger. Fresh epoch-11 Host admissions retain a native workflow document and an empty legacy snapshot BLOB, plus the exact public hash for JSON ingress. Fresh process requests retain a canonical input frame and a separate exact public SHA. Plan authority remains bound to the ledger. |
| Scripting, WorkflowScript and snapshots | Exact-byte workflow JSON snapshots and source bindings. Public contracts provide the location and digest. | Immutable snapshots and retryable commit. Consumers include external runners and Host. | Keep public interchange. Add a typed publication target under the same caller authorization before changing writers. |
| CMake planning and execution | In-memory plan with DTO, graph, paths, toolchain and observations. JSON plan files and RPC results are public projections. | Plans are Host-bound observations, recomputed during durable execution and checked against saved provenance on resume. | Keep public plan projections. Persist and verify the resolved dispatch plan binding as an immutable CAS document in fresh native workspaces. |
| Sources, SnapshotIdentity and LoreSnapshotStore | Content-addressed source manifests and preserved repository files. Canonical Cap’n Proto frame binds logical manifest and physical Lore addresses. Existing v1 digest is reproduced in memory for SDK compatibility. | Immutable content and scoped restore; historical JSON pair read-only. | Preserve IDs. Workflow source bindings carry the original IDs. |
| Tooling, ManagedEnvironmentLocks, ManagedEnvironmentIdentity and NativeVcpkgProjectHook | Versioned JSON locks, candidate and toolchain digests, vcpkg project and environment fingerprints. | Locks bind resolution to toolchain, sysroot and inputs. Lock changes require explicit resolution. | Keep exact identity and existing readers. Profile locks publish only canonical Cap’n Proto with domain-separated identity. V1 publication preserves the original digest using a verified canonical binary equivalent; strict native readers reject the v1 alias. Historical JSON locks remain readable, but new JSON lock publication is retired. |
| Tooling, ToolingPlanApproval, VcpkgProjects and Host provisioning | JSON plan/receipt and domain-separated approval inputs. Exact digest and approved execution policy bind environment mutation. | Prepare, approve, apply and reconcile are different transitions. | Native tooling and dependency approvals compare canonical frames under distinct policies. Native vcpkg publishes a typed receipt and keeps the existing first-receipt pin independent of candidate installation. |
| Host experiment sessions and CLI ExperimentPlan / RemoteProvisionCommand | JSON specification, stage/dependency records, staged inputs and plans with request/source and environment bindings. | Separate experiment and provisioning approvals, replay and audit records. | Native Git experiments use the existing transport and coordinator with a schema-3 controller envelope, staged Cap’n Proto workflow and separate dependency approval. |
| Core CAS files and CasActions, CLI ArtifactCas | Raw exact-SHA blobs. JSON action results and operation artifact receipts are references. Action keys hash execution inputs under their own scheme. | CAS create-only, global store lease, pinned operation and action roots. | The v2 marker fences old collectors. The current collector protects both artifact and document roots in one physical namespace. Keep action keys and receipts. |
| CMake workflow recovery and Host process execution | run.json checkpoints, append-only workflow event log, process running evidence, reports. Exact report and evidence hashes pass to Host. | Checkpoint flush/replace, ordered event evidence, recovery states and terminal evidence checks. | Keep current protocols pending fault-tested changes. Binary immutable payloads must not replace mutable state or append-only evidence by default. |
| History stores and historical reports | SQLite materialized index with measurements and content links. Readers verify historical JSON evidence and retry indexing. | Index updates and errors are recorded without rewriting evidence. | Keep SQLite and legacy evidence. A new report family needs a versioned content link and retry tests. |
| Pipelines and pipeline persistence | SQLite ledger and lifecycle, source bindings and projection documents. GitHub payloads are external JSON. | Transactional claims, attempts and finalization. External webhook delivery IDs and source bindings survive retry. | Keep ledger and public transport. Audit JSON evidence at each owning boundary before introducing an immutable family. |
| Developer, Project SDK, scaffold and engineering kits | User project configuration, portable lock JSON, catalog entries, configuration receipts, generated inputs. | Explicit approval, exact lock and variant digests, compatibility with checked-in projects. | Keep user formats and digests. Workflow schema retains variant, lock and kit hashes as values. |
| CMake, Tooling, Profiling and Campaigns | CMake file API, presets, vcpkg, VS discovery payloads, profiler files, captured measurements, campaign configuration and standard reports. | External producers, user configuration or append-only investigation evidence. | Keep external contracts. Audit private summary and receipt families separately. |
| Host / Client / CLI transport, VS Code, public schemas | JSON-RPC, CLI JSON or Markdown, stdout metric extraction, editor messages and exported reports. | Interoperability API with independent compatibility guarantees. | Intentional JSON and text. No replacement of protocol serialization. |
| Test fixtures and probes | Public JSON, expected digests, malformed inputs, binary golden files and contract fixtures. | Exercise old/new compatibility and recovery. | Keep historical fixtures and add production schema cases. |

## Identity dependencies

- **Exact workflow integrity and historical provenance.** Recipe/SDK bytes → publication digest → Host request digest and accepted snapshot → planner ManifestHash → runner checkpoint/report → recovery, history and artifact validation. Preserve the legacy value across those edges.
- **Logical documents.** Document kind, schema and codec identifiers domain-separate DocumentId. The catalog binds it to a physical BlobId and optional official CanonicalDigest. No RPC legacy SHA field becomes a DocumentId.
- **Source and environment.** Source snapshot ID, environment-lock SHA, variant/kit locks, dependency inputs and the toolchain fingerprint bind distinct policy domains. The manifest carries these values unchanged.
- **Approval.** Provisioning policy and resolved plan, dependency approvals, and remote experiment stage approval authorize different actions. Migration equivalence has no authority to create or reinterpret approval.
- **Execution.** Request digest, operation ID, workspace identity, selection, result reservation and dispatch/checkpoint evidence decide execution lifecycle. A canonical manifest is only one input.
- **Cache.** An action key includes independently versioned effective execution inputs. A physical digest addresses the output. Adoption must not turn logical identity equality into a cache hit.

## Native execution follow-on

- The workflow and resolved execution plan share the production execution-document CAS. Binary ledger epochs 3 through 5 bind the exact authorized plan DocumentId and a separately versioned dispatch identity. Epoch 2 uses the inline binding. Epochs 4 and 5 can bind the manifest artifact mapping as part of the authorized plan.
- Source request identity binds the Lore snapshot. Recovery reopens the workflow and plan then verifies the operation-owned materialization before dispatch. Source IDs retain their existing contract; new snapshots publish a single native frame after Lore closes.
- The managed tooling store owns binary environment locks and vcpkg receipts under format-scoped identities. A vcpkg receipt contains its approved dependency plan and a separate first-receipt pin. Tooling plans are caller-owned immutable files checked against the current provisioning plan before applying. Execution CAS collection uses the existing shared lease and retention table for workflow and plan roots.
- Fresh binary CMake workflows persist [native terminal reports](../adr/0013-native-terminal-workflow-evidence.md) and [native checkpoints and History links](../adr/0014-native-workflow-checkpoints-and-history.md). Legacy workflows preserve their original reports and recovery formats. The [native workflow event journal](../adr/0012-native-workflow-event-journal.md) is SQLite for fresh binary workflow operations. An opt-in CAS v3 stores Action Cache and artifact manifest references in a SQLite index. See [ADR-0010](../adr/0010-native-artifact-evidence-and-action-index.md). Further verification and deployment decisions are tracked in [ADR-0009](../adr/0009-binary-workflow-execution.md) and the [P4 verification report](p4-binary-execution-verification.md).

## P4.E residual persistence matrix

The P4.C/D baseline for this audit is `6a29258021af0e203c4a828dc8683213a1850e75`. The on-disk authority for each family is listed separately from its public representations.

| Family, owner and production entry points | On-disk format, authority and retention | Migration prerequisite and target |
| --- | --- | --- |
| CMake execution report and recovery checkpoint, `WorkflowRunner`, `WorkflowCheckpoint`, `WorkflowQueries`, `OperationArtifactReader` | Epoch-7 binary CMake stores a Cap’n Proto checkpoint frame in SQLite and binds its exact digest before worker launch. Epoch-6 or newer binary CMake operations retain the immutable terminal report in the Document Store. Compatibility paths still bind exact JSON evidence. | Separate mutable state and immutable terminal evidence. Preserve all `WorkflowReport` and `NodeResult` fields and historical hashes. Publish the retained document before the terminal ledger transaction. |
| Benchmark evidence, `BenchmarkMetricExtractor`, workflow reports and History imports | Embedded measurements, trial controls, resources and timings in workflow JSON; external stdout metrics remain raw. Trial order and outcome affect comparison. Retain with the producing operation. | Preserve optional metrics, trial ordering, unit and raw observation provenance in versioned report evidence. |
| Profiler capture and analysis, `ProfileSession`, `ProfileJson`, `ProfileReplayCommand`, History imports | Epoch 9 retains History metrics as typed analysis in the canonical execution report. Earlier ledgers index historical profiling JSON. Replay and public profiler output retain their supported trace and JSON formats. | Keep profiler-native trace payloads. Verify immutable capture metadata with the terminal report. Use the typed capture status to distinguish unavailable analysis from measured zero. |
| Artifact catalog and transfer, `OperationArtifactReader`, `ProcessArtifactReader`, `ArtifactCas` | Report-bound catalog and JSON operation receipts. Receipts pin verified artifact SHA-256s. Large artifacts remain raw CAS blobs. | Separate immutable catalog identity from pin lifecycle. Publish after blob validation. Keep public list, chunk and export contracts. |
| Workflow journal, `WorkflowEventJournal`, `OperationEventReplay` | Epoch-5 binary workflows persist typed ordered SQLite events and their artifact descriptors. Earlier and legacy workflows use append-only `events.jsonl`. Event sequence remains distinct from checkpoint SHA and reconciliation revision. | Preserve sequence and write-ahead ordering with append-only SQLite or retained immutable segments. |
| Process lifecycle, `ProcessWorkflowRunner`, `ProcessWorkflowRecovery`, `ProcessEventJournal` | Epoch 8 and later commit canonical process checkpoint frames and typed events in SQLite. Confirmed dispatch retains the exact checkpoint and per-attempt write-ahead intent. OS observations append by attempt. Terminal frame and ledger finalization commit together. Epochs 1–7 preserve their historical JSON and JSONL authority. | Preserve conservative retry eligibility and exact-format checkpoint hashes. The terminal JSON report and report artifact are generated on demand. |
| Recovery authority, `DurableAcceptanceStore`, `BinaryWorkflowRecovery`, `RecoveryRunBinding` | Transactional SQLite operation revisions and digested JSON checkpoint/reconciliation artifacts. Binary execution plans are already retained. A claimed attempt is permanent. | Preserve existing version and provenance checks. Use structured evidence references and preserve the gap between durable intent, OS process launch and observed exit. |
| History evidence and derived indexes, `DurableHistoryIndexer`, `HistoryStore`, `HistoryReports` | Host claims indexing in SQLite after terminal commit. History verifies exact historical `run.json` bytes or uses the verified typed native terminal report. History adds available supplemental analysis and commits independently before Host acknowledgement. | Dispatch indexing by versioned evidence reference. Retain the source until import has been acknowledged and historical policy permits release. Preserve replay after an acknowledgement failure. |
| Action Cache, `WorkflowActionCache`, `CasActions`, `ArtifactCas.CollectAsync` | Legacy JSON and the default fresh CAS v3 SQLite index both bind the action key to an output SHA-256 and size. A shared CAS lease serializes reads, publication, eviction and GC. | Explicit import into an initialized v3 store verifies source blobs, publishes physical content and commits all new action roots together. Legacy stores remain readable with their original keys. |
| Controller and pipeline, `ExperimentPlanner`, `ExperimentPlan`, `ExperimentCommand`, `PipelineLedger` | Controller plan schemas 1–3 retain exact JSON approval contracts. Schema 4 is the default for fresh Git experiment plans and uses a canonical plan frame with a distinct approval hash and a retained workflow Document Store reference. Source ZIP retains its independent identity. Controller approvals, pipeline status, child intent and recovery are SQLite. | The controller owns review and the Host owns execution authority. The pipeline's public manifest bytes retain their exact JSON identity. Child launch evidence, stage transitions and provider delivery identities remain ledger records. |
| Campaigns, `CampaignService`, `FuzzRunCampaign`, profiler campaign readers | Host completion and campaign-generated JSON reports reference artifacts. Some upstream harnesses own those report formats. | Audit each producer. Keep upstream payloads and public evidence. Migrate only private immutable summaries with explicit ownership. |
| Scripting, `WorkflowScript`, workflow snapshots, `ScriptCommand` | Exact JSON snapshots are a supported interchange and the existing SDK hash contract. Binary compose exports a workflow frame. Default `script run` and its `run-binary` alias encode the composed definition in memory and stages the frame through native Host admission. | Keep the script response protocol and public export. Preserve historical JSON hashes. |
| Temporary contract serialization, workflow selection, toolchain fingerprints and planner views | Selection JSON is stored in a ledger column, toolchain projections contribute to existing hashes, and plan DTO views are public. Their compatibility constraints differ. | Preserve old request and fingerprint derivation. Use new versioned preimages when changing authority. Keep intentional public projections. |
| Managed store and Lore, `ManagedEnvironmentLocks`, `VcpkgProjects`, `LoreSnapshotStore` | Binary and legacy managed documents coexist. Binary dependency evidence resides in the managed installation and first-receipt pin. Lore stores source snapshots independently. | Bind recoverable references before considering automatic release. Existing collectors own only their documented namespaces. |

### Host epoch 10 and controller result retention

Fresh epoch-10 binary workflow admissions atomically write the selection count
and ordered node IDs in SQLite with the accepted operation. Serialized
selection JSON still supplies the historical request digest preimage and the
stored column remains readable in earlier epochs. Native execution obtains
the selection from verified typed rows.

Schema-4 experiment plans retain new terminal results using Pipeline SQLite
schema 4 and the existing `ExecutionReport` Cap’n Proto schema 1. The immutable
document is verified and published before the result transaction. The result
row retains the exact public report SHA-256, History observation and ordered
artifact catalog. Schema-3 result rows still verify the original byte payload
against the original hash. JSON and HTML exports can be recreated from local
retained evidence. A pre-retention controller can use the original finalized
Host to capture the result. Comparison requires retained evidence for native
plans. The opt-in controller plan writer and its approval domain are unchanged.

### Uses of JSON in the current production surface

| Classification | Owners and examples | Contract |
| --- | --- | --- |
| Public interchange | Host and Client RPC, workflow/process/pipeline manifests, IDE APIs, developer and project SDK configuration, History import/export, script results | Caller and integration formats with their own compatibility requirements. |
| Public projection | Workflow and experiment report and HTML inputs, artifact listings and chunks, plan and tool diagnostics, profile replay reports | Rendered from verified evidence where a native result exists. Explicit standalone report and analysis commands can consume these formats. |
| Historical compatibility | Host workflow selections and acceptance snapshots for older epochs, process and CMake checkpoints and event files, schema-1–3 controller plans, pipeline-schema-3 retained payload, legacy artifact and cache receipts | Existing readers verify the original identity and preserve exact hashes. Current Host refuses new historical workflow/process admissions; exact retries and recovery of previously accepted operations retain their original contracts. Other legacy families retain their existing policy. |
| Internal immutable typed evidence | Execution and process reports, checkpoints and plan bindings, workflow manifests, artifact manifests, managed environment locks and vcpkg receipts | Cap’n Proto under the owning ledger and store. Virtual JSON report artifacts retain an independent projection hash. |
| .NET process inputs | The process frame binds NuGet source and Host credential-reference names plus the opted-in binlog's retention policy. | Additive `processEvidence.capnp` fields. Previous process frames read with no credential references and the default binlog policy. |
| Internal authoritative mutable state | Host operation transitions, event order and selections, pipeline launches, approvals, provider deliveries, History claims and acknowledgement, indexed CAS roots | Typed SQLite in the native paths. Native target and profile replay retain immutable typed workflow preparations through the Document Store. The legacy endpoints retain their historical private JSON bindings. |
| External tool protocol | CMake File API and presets, compile databases, vcpkg manifest and registry payloads, VS discovery, GitHub events, trace parsers and standalone perf tools | The producer or integration specifies the format. |
| Raw artifact payload | Benchmark stdout and machine-readable trial data, mutation and Relacy harness reports, profiler ETL and trace bundles, fuzz crash inputs and coverage | Preserve byte or directory identity and path authorization. |
| Campaign interchange and standalone History evidence | Mutation and weak-memory `campaign-completion.json` binds externally produced report bytes. Fuzz `report.json` and indexes are explicit inputs to triage, merge and History. | Campaign RPCs are connection-scoped. Native Cap’n Proto completion binds the external report for mutation and weak-memory campaigns. History verifies that binding. Historic directories retain the original marker identity. New fuzz terminal frames bind exact report bytes and the report binds the final corpus inventory digest. History, triage and merge verify native evidence; historical reports remain readable. The campaign trial increment admits definitions and ordered subprocess intent/outcome rows in SQLite, with completion v2 binding the trial digest and captured logs. Runtime verification remains open. |
| Temporary implementation detail | Legacy digest preimages, projected metrics, RPC staging and temporary export files | In-memory encoding or staged transport. Native recovery uses committed evidence. |

The [P4.E report](p4-e-native-persistence-verification.md) records historical verification. The [P4.G report](p4-g-native-cutover-verification.md) tracks the current cutover.


### Final preparation audit

Target and profile replay use the optional version-1 `Manifest.preparation`
section on explicitly opted-in requests in native checkpoint workspaces.
The Document Store owns the immutable request reference. After admission,
the Host ledger owns execution and recovery. Profile replay verifies source
terminal documents and their mandatory executable hashes; snapshotted
harness replay also verifies the raw external manifest hash against the
original native report. No native preparation or retry reads JSON bindings,
workflow projections or `run.json` files.

The older preparation endpoints still publish their documented JSON
manifests and keep historical conflict bindings. Standalone profile replay
reads public workflow reports by design. Recipe, profile and benchmark JSON
preparation remains a public legacy manifest interface. Native CMake
Host execution consumes public JSON manifests through default epoch-11
admission. Standalone workflow execution uses its run-directory SQLite checkpoint. Its JSON report is a projection. Historical standalone directories retain their original checkpoint contract. Provider and tool JSON
payloads, documented campaign completion markers, raw profiling traces,
legacy readers and JSON-RPC remain independently versioned interfaces.

## Offline deployment lifecycle

The workspace operation ledger, execution documents, and workspace-scoped results are inventoried together by `workflow storage`. Its canonical binary manifest binds the workspace ID, canonical path, ledger/catalog formats, configured storage paths, and exact file lengths and hashes. Backup files are self-contained copies and create no retention pins in the source stores. Execution document and artifact CAS collection validates its retained reference metadata under the namespace lease before deleting any candidate.

| Storage family | Lifecycle ownership |
| --- | --- |
| Workflow input, preparation, replay and execution plans | The Host publishes immutable documents before publishing authoritative references. Execution references survive History reindexing. |
| Native workflow reports and process evidence | Workflow reports and required output digests are verified from the native evidence. Process checkpoints and finalizations are bound to the original operation. |
| Artifact and Action Cache | The CAS namespace lease covers indexed and legacy receipt reads, action refs, publication and collection. Pinned artifacts and retained action payloads must be valid before collection. |
| Backup | A verified binary manifest and staged, checked file tree are published together. Backup retention is independent of the original stores. |
| Lore, tooling, controller, History, environment | Supported co-located external roots can join an explicitly approved offline inventory under their owner leases. Read the deployment ADR for coverage and exclusions. |

[Offline deployment decisions](../adr/0018-offline-deployment-lifecycle.md) and [verification status](p4-f-storage-lifecycle-verification.md) describe the supported layout and verification limits.


### Ordered external command authority

Fresh historical profiling captures and two-target sequences retain typed command
intent, ordered argv and outcome rows in `commands.native/journal.sqlite` with a
local format version, directory binding and per-entry digest. `commands.json` is
an export, not a native resume input. Historical schedules remain public, with
an exact hash bound to the native journal; schema-1 captures keep their previous
writer and recovery rules. Native schedule/completion schema 2 fences the previous
schema-1 schedule reader. The sequence keeps inherited terminal streams and owns
its invocation evidence under the worker build tree; it does not acquire Host
recovery semantics. These private request-owned journals are outside Host offline
deployment admission, except as files explicitly covered by a supported inventory.

### Current authority and JSON dependencies

Fresh Host admission defaults to epoch 11 and requires epoch 11 or later.
The flags only select the epoch of a new ledger. The [cutover matrix](p4-g-native-cutover-verification.md#current-status-and-remaining-work)
records existing writer behavior and the supported offline upgrades.

Offline 11→12 and 12→13 upgrades record the historical CMake evidence
contract per finalized operation in SQLite. Retained canonical frames and
incremental rows keep their identities. The marker controls checkpoint and
dispatch readers on migrated ledgers. Existing operations keep their
original dispatch evidence and new operations use the persisted target epoch.

| Path | Current authority |
| --- | --- |
| Fresh durable Host CMake and process | Canonical workflow documents and process input frames, typed selection/event/state rows and native recovery. CMake report documents become authoritative through ledger finalization. Process terminal frame and finalization commit together. JSON RPC, report projections and exact ingress hash remain part of the public interface. |
| Historical Host workflow/process | Ledger-held JSON acceptance and selection where required by the original epoch, plus compatibility `run.json`, `events.jsonl`, process intent/exit and JSON report paths. Historical History import verifies original report bytes and may consume supplemental JSON analysis for pre-native profiling. These paths can still recover and finalize accepted operations. |
| Modern History | `DurableHistoryIndexer` verifies the terminal document, then commits the SQLite index separately and acknowledges it in the ledger. Post-commit retry re-imports the verified source. Schema 8 is current and schema 7 remains readable. |
| Standalone and scripting | Fresh standalone workflow recovery uses run-directory SQLite. `script run` stages native Host input and follows the selected Host epoch. Public snapshot export and historical standalone reports keep their JSON formats. Compatibility target/profile preparation can still retain private JSON bindings. |
| Pipeline and controller | Fresh pipeline ledger v5 retains canonical Cap’n Proto manifests in a sibling pipeline Document Store. SQLite binds the operation and original JSON digest to the document ID, framed blob digest and canonical digest. Child intent, lifecycle, evidence references and pinned provider attempts use separate SQLite fields. JSON manifest projections are rendered only for boundary callers. The default CLI schema-4 controller retains typed plans and results. The public SDK `ExperimentPlanner.CreateAsync` still publishes an exact JSON approval plan, and CLI compatibility modes can still create JSON controller envelopes. |
| Campaigns and ordered commands | Fuzz completion v4 binds canonical definition, result and corpus documents in a run-local Document Store. Protocol mutation v5 and queue mutation v6 retain typed definitions and results in per-trial Document Stores. History verifies the retained documents and trial evidence. Weak-memory completion v7 retains typed admitted options, selected checker plan, and observed results. Typed SQLite intent/outcome journals preserve observations across all these adapters. Historical capture binds the native schedule in its ordered command journal before dispatch. |
| CAS and Action Cache | Fresh indexed namespaces retain SQLite action/operation roots and typed artifact manifests. Physical blobs use exact SHA-256. Current receipt and action writers require indexed CAS v3. Legacy v1/v2 readers remain available. On a workflow cache miss, a legacy namespace is rejected before the cached child runs. Indexed collectors refuse mixed legacy operation receipts and validate retained reference metadata. |
| Lore and tooling | New Lore snapshots and managed environment locks use canonical documents. Historical JSON entries retain their original compatibility identity. Lifetimes remain independently managed. |

The native stores publish verified immutable content before committing durable
references. These are separate transactions across the Document Store, ledger
and History. A failed publication can leave retained or unreferenced bytes.
CAS collection protects known roots under a lease. Retention and deletion
across owners still require an explicit policy.

### Pipeline manifest lifecycle

Fresh pipeline ledgers use application ID `0x434d5750` and schema 5.
`pipeline_manifests` references the canonical manifest in
`<ledger>.documents` using Document Store catalog schema 5. The public
admission digest retains the SHA-256 of the existing serialized JSON
contract. The native canonical segment digest, exact framed blob SHA-256,
and domain-separated Document ID are recorded independently. The retention
key binds the operation and its public digest. Provider run and attempt IDs
are typed rows. Child operation, child request and evidence references keep
their existing identities. The GitHub adapters poll or reconcile by the
existing correlation identity. The Pipeline ledger has no separate webhook
delivery table.

Historical ledger schemas 1–4 can be read through the compatibility reader.
Opening one for execution requires an explicit upgrade. Stop the owners of the
ledger before applying. Experiment ledgers also take the existing exclusive
deployment lease. Generic callers own quiescence beyond SQLite write locking.

```text
CMakeWorkflow pipeline storage plan LEDGER PLAN
CMakeWorkflow pipeline storage apply LEDGER PLAN SHA256 BACKUP --offline
```

The plan approves the source path, format and logical SQLite snapshot. Apply
rechecks that snapshot, publishes a verified standalone backup and immutable
documents, then commits the native references and writer fence together.
The offline transaction uses SQLite rollback journaling so a committed cutover
reopens directly after process termination. The normal writable ledger enables WAL.
Source JSON bytes survive in the backup. A retry of a committed migration
checks the backup and retained documents before returning success.

### Fuzz and historical schedule storage

New fuzz runs publish a typed definition before the first subprocess intent.
The ordered SQLite journal binds its DocumentId and framed BlobId. Fuzz
completion v4 binds the canonical typed result and final corpus inventory.
Completion v8 adds a run-local indexed CAS for the exact payloads named by
that inventory. The Document Store verifies descriptor, blob and canonical
content on read. V8 consumers verify CAS retention, and merge and failed-input
triage use detached copies. History verifies the payloads without creating a
corpus view. V4 still checks the run-owned corpus files, and earlier readers
retain their original bound JSON or v3 binary inventory. The v8 JSON report
and final inventory are public projections.

A new historical capture publishes its typed schedule before recording the
reference and blob digest in one ordered-journal transaction. Resume verifies
the recorded source identity, affinity, timeout, trial counts and
measurement-order prefix. History reads the typed schedule for native
captures with legacy completion v3, which can be imported without
`schedule.json`. Fresh single-seed capture now commits native authority in
catalog v11 and uses v2 of the ordered journal. The legacy History reader still
imports versions 1–3. It does not discover v11 completion until P7.3.

Use the explicit, approved migrations on stopped fixture or operator-owned
runs. Each plan prints its approval SHA-256, which apply requires.

```text
CMakeWorkflow dagflow fuzz storage plan RUN PLAN
CMakeWorkflow dagflow fuzz storage apply RUN PLAN SHA256 BACKUP --offline
CMakeWorkflow dagflow fuzz corpus-storage plan RUN PLAN
CMakeWorkflow dagflow fuzz corpus-storage apply RUN PLAN SHA256 BACKUP --offline
CMakeWorkflow dagflow profile historical-storage plan RUN PLAN
CMakeWorkflow dagflow profile historical-storage apply RUN PLAN SHA256 BACKUP --offline
```

Fuzz migration requires an exact digest-bound terminal report and inventory.
It accepts completion v1–v3 and archives the original terminal, report and
inventory bytes. Historical schedule migration requires a v2 schedule,
recorded execution conditions and an ordered SQLite journal. It archives the
manifest, schedule, journal and available completion before recording the
new reference. Neither path draws new scheduling randomness or synthesizes
historical observations. Apply verifies the approved source and its backup,
then publishes the immutable document before committing authority. Retries
verify the retained result. Older fuzz binaries refuse v4 completion.
Older capture writers fail the journal schedule-digest check after migration.

### Remaining domain cutovers

| Domain | Production paths and remaining dependency |
| --- | --- |
| Protocol mutation | Fresh completion v5 retains typed definition and result documents in a per-trial catalog v7. History verifies them and the trial journal without the public report. Approved offline migration supports v2 with original journal and report; v1 remains a compatibility reader. See [P2 protocol mutation persistence](../campaigns/campaign-mutation-native-persistence.md). Acceptance remains pending. |
| Queue mutation | Fresh completion v6 retains typed definition and ordered outcomes in a per-trial catalog v8. The public campaign name and `results` report remain unchanged; observed compile failures are additionally native evidence. The existing mutation storage plan/apply commands recognize historical v2 queue reports and preserve their identities. See [P3 queue mutation persistence](../campaigns/campaign-queue-mutation-native-persistence.md). Acceptance remains pending. |
| Weak-memory | Fresh completion v7 retains typed definition, selected check plan and result in per-trial catalog v9. History imports without JSON. Offline migration supports digest-bound v2 and preserves historical unknown plan/timeout fields. See [P4 weak-memory persistence](../campaigns/campaign-weak-memory-native-persistence.md). Acceptance remains pending; safe incomplete trial recovery remains open. |
| Corpus payloads | Fresh final corpus inventories use terminal v8 and an immutable indexed CAS root in the run-local namespace. Publication and collection verify retained payloads. Ordinary CAS namespaces retain reference-index v1. Offline v4 cutover retains earlier identities and leaves legacy payloads in place. V1–v3 can first use the existing fuzz migration. Linux x64 CLI and process-termination acceptance passed. See [P5 indexed corpus and acceptance](../campaigns/campaign-fuzz-corpus-indexed-cas.md). |
| Historical measurements | Fresh single-seed capture uses catalog v11 admission, P6 batches, a verified measurement seal, result evidence and terminal completion. Journal v2 binds committed raw stdout and declared perf output. JSON and JSONL files are compatibility projections. History, standalone rendering, native multi-seed series and approved offline migration use the P7 authority. [P7 authority contracts and integration](../history/p7-historical-production-cutover.md) |

### Incomplete campaign recovery

The campaign journal binds the typed definition, the selected trial ID, the start
timestamp and execution-input identities at admission. Its ordered intent and
outcome rows bind command arguments, captured output, the executable digest and
declared compiler outputs. An intent without a committed outcome blocks further
dispatch. A committed failure remains an observed failure.

Protocol mutation, queue mutation and weak-memory resume share the existing
per-output writer lease and rebuild observations from verified command outcomes.
They retain generated sources and build products within the trial directory.
Protocol mutation result format v2 can record a build failure before or during
baseline verification in its ordered baseline list. The frame layout and
existing v1 values and identities are preserved.

Fuzz runs retain the initial corpus payloads and an immutable typed inventory
bound to the build outcome. Replay uses that inventory's ordinal name order.
The fuzzer's committed outcomes bind typed corpus and crash inventories. The
final corpus continues to use the existing indexed CAS root and collection
rules. An uncertain fuzz process leaves its working corpus and crash artifacts
available for investigation. The terminal format, output directory and trial
identity stay fixed when resuming publication.

The active trial pointer and per-trial completion frame fence projection repair
in a shared output directory. Public reports and inventories are projections.
Historical inspection reads the P7 schedule, measurement prefix, seal and
completion and uses the existing historical capture and series resume paths.
See [P8 recovery and verification](../history/p8-incomplete-trial-recovery.md).
| SDK and CLI | `ExperimentPlanner.CreateAsync` retains its published exact `plan.json` approval identity. CLI `ExperimentCommand` defaults to typed schema 4 and still offers schema 1–3 compatibility modes. A shared internal typed contract and exact legacy approval adapter are prerequisites for changing the SDK writer. |

`cas TARGET import-receipts LEGACY_STORE` copies operation roots from a distinct
v1/v2 namespace into an initialized v3 namespace. The source remains available
with its historical JSON bytes. Both stores are leased, payload bytes are
verified, and new SQLite roots commit together after durable blob publication.
A retry checks immutable identity and preserves existing destination pins.
`import-actions` is separate and requires the original action key policy. The
commands are additive copies. They provide no shared deployment approval,
joint cutover transaction or standalone backup receipt.

## Provisioning approval claims

The typed provisioning plan is a caller-owned schema 1 JSON document with an
approval SHA-256. For plans with inspect-only actions, Tooling creates a single
`attempts/<operation-id>.sha256` file in the provisioning resource directory
before applying any action. Creation is exclusive and the reviewed digest is
flushed before provider execution. The claim blocks replay. It records no
installer success, rollback state or workflow admission. Keep it with the
approved plan for read-only reconciliation. Resource lease files in the same
directory coordinate process ownership and retain stable paths.

Existing tooling plans, managed store content, v1/v2 environment locks,
dependency receipts and Host Fix session approvals retain their existing formats
and identities. The [provisioning architecture](../en/toolchains/provisioning.md) describes the
new plan, claims and provider recovery guarantees.


## P9.A local Workspace authority

| Artifact | Identity and transaction boundary |
| --- | --- |
| Local `workspace.sqlite` | Application ID `0x434d5757`, version 1. An immediate SQLite transaction commits the Workspace revision, local administrative ownership, deployment placement, bindings and mutation receipt. |
| Workspace evidence Document Store | Separate catalog schema 13, codec 25 and canonical Workspace evidence schema 1. Descriptors, exact adoption plans and receipts are retained by immutable content-addressed reference before the catalog transaction commits. |
| CLI Workspace projections | Version 1 JSON for commands, inspection, plans and receipts. The canonical plan frame and its exact SHA-256 authorize offline apply. |
| Existing execution and companions | Domain readers and writers retain their formats and identities. The catalog records canonical placements and checks schema signatures. Offline adoption reuses the ADR 0018 leases and inventories. |

See the [local Workspace authority ADR](../adr/0021-logical-workspace-authority.md) and [P9.A verification](../workspace/p9-a-workspace-authority-verification.md).

## P9.B federated resource references

The Workspace graph joins typed resource identities across registered authorities at inspection time. Workspace ownership and bindings come from the existing P9.A SQLite v1 records. Ledger, CAS, Document Store, Lore, Tooling, History, pipeline/controller and campaign readers project their own references. The dedicated indexed corpus v2 layout is recognized as a separate storage capability. No new authoritative graph persistence or Workspace schema migration is required. The projection includes provider coverage, offline consistency, and per-reference resolution and retention semantics. See [ADR 0022](../adr/0022-federated-workspace-reference-graph.md) and the [verification report](../workspace/p9-b-workspace-reference-graph-verification.md).

## P9.C Workspace retention observations

| Artifact | Producer and lifetime |
| --- | --- |
| Root evidence | Existing committed Workspace mutation receipts, Document Store references and pins, indexed CAS action/manifest/corpus records, Host admission and dispatch evidence, and supported domain publications. Production inspection enumerates their original identities and existing lifecycle state. |
| Reference observation generation | Version 1 canonical Cap’n Proto envelope with SHA-256 sections for scope and native observations. Derived and verified in memory under offline leases. The generation expires as evidence of current state when its observation boundary ends. No catalog migration, stored graph, or durable generation record is introduced. |
| Coverage, classifications and witnesses | Version 1 CLI JSON and typed Document Store graph projections. Reconstructable from the current domain readers and optional explicit multi-Workspace scope. Unresolved authority and uncertain recovery stay explicit. |

See the [authority and coverage matrix](../workspace/p9-c-workspace-retention-roots-verification.md) and [ADR 0023](../adr/0023-reference-completeness-and-retention-roots.md).

## P9.D Workspace retention authority

Workspace Catalog schema 2 adds immutable Cap’n Proto intent and receipt frames, transactionally indexed policy revisions and activations, and mutable pin and lease heads. Frames have stored SHA-256 checks and a versioned encoding. The explicit offline migration extends the existing SQLite authority without rewriting P9.A Workspace evidence. The Document Store role-2 pin reserved for a supported Workspace hold is a separate native effect under the owning store lease. Its exact name binds catalog, Workspace, hold kind and ID. Pending effects remain visible and reconcilable.

The P9.C generation has a v2 envelope for retention inventory and lifecycle facts. Evaluation binds that generation separately to an observation time and clock contract. Results and root witnesses are derived on each read. [ADR 0024](../adr/0024-workspace-retention-authority.md) · [Native enforcement and verification](../workspace/p9-d-workspace-retention-policies-verification.md).

## P9.E Workspace collection planning

| Authority | Persistence and identity | Lifecycle |
| --- | --- | --- |
| Collection plan registry | Workspace Catalog SQLite schema 3, `collection_plans`. Canonical `workspaceCollection.capnp` frame keyed by exact SHA-256. | Explicit offline upgrade from schema 2. Immutable frame. Registry is excluded from graph generation. |
| Publication and review approval | `collection_receipts`, keyed by operation UUID. Canonical receipt binds catalog, capability, exact plan SHA-256 and declared principal for approval. | Transactional capture with Workspace revision checks. Exact replay returns the same receipt. |
| Plan export | User-selected Cap’n Proto file outside registered storage and the Workspace Catalog. | Publish exclusively after registry commit. Replay can recreate a missing export from the exact stored frame. |
| Live verification | Typed JSON observation referencing the plan and the current graph generation. | Read under offline leases. Target storage and approval stay immutable during this protocol. |

See [ADR 0025](../adr/0025-cross-store-collection-planning.md) and [P9.E verification](../workspace/p9-e-cross-store-gc-planning-verification.md).

## P9.F Workspace collection execution

| Authority | Persistence and identity | Lifecycle |
| --- | --- | --- |
| Execution journal | Workspace Catalog SQLite schema 4, `collection_executions` and `collection_execution_units`. Canonical `workspaceCollectionExecution.capnp` intent and progress evidence. | Explicit offline upgrade from schema 3. Operation UUID binds one reviewed plan and its approval. A completed prefix and immutable terminal receipt survive process restart. |
| Durable native fence | Existing deployment maintenance sidecar at each target store. Bytes bind the execution intent digest. | Install before native writes. The owning execution may recover the native SQLite WAL while holding the exclusive deployment lease. Completion and explicit abandonment remove exact owned checkpoints. |
| Native collection state | Standalone Document Store SQLite schema 2 and CAS v2 blob file. | Descriptor prune commits before physical reclamation. Exact membership, blob hash, length, retention and reader checks guard the transition. |

See [ADR 0026](../adr/0026-fenced-collection-execution.md) and [P9.F verification](../workspace/p9-f-cross-store-gc-execution-verification.md).

## P9.G Workspace lifecycle

| Authority | Persistence and identity | Lifecycle |
| --- | --- | --- |
| Archive | Private directory, canonical `workspaceLifecycle.capnp` manifest, verified native roots and selected immutable Workspace evidence. | Explicit exact plan review and staged publication. The original Workspace Catalog remains required for restoration. |
| Lifecycle journal | Workspace Catalog SQLite schema 5, `workspace_lifecycle` intent and canonical receipt rows. | Explicit offline migration from schema 4. Archive leaves the revision unchanged. Restore and retirement advance the original Workspace revision. |
| Native maintenance | Existing deployment maintenance checkpoints bound to the reviewed restore or retirement. | Adopted retirement fences Host admission. Restore keeps exact checkpoints until every root and the catalog receipt are verified. |

See [ADR 0027](../adr/0027-workspace-archive-restore-retirement.md).
