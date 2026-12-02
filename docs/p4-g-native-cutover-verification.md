# P4.G native cutover verification

**P4.G production promotion remains open.** Offline migrations now reach
epoch 13, with historical workflow evidence retained under its original
contract. The earlier reconciliation and implementation increments below
record evidence for their original revisions.

## Current status and remaining work

| Phase | Current implementation | Open acceptance |
| --- | --- | --- |
| P4.E | Host workflow input, typed selections, events, checkpoints and reports use the native ledger and retained documents on fresh workspaces. Process admission, launch/exit evidence and terminal commit use separate native formats. History indexes typed reports and profile analysis. Fresh Action Cache uses an indexed namespace. Native script execution and schema-4 Git controller results use retained evidence. | Terminal and History fault combinations across Host, process, controller and transport. Live platform profilers have dedicated gates. External campaign reports retain the exact JSON authority documented in the inventory. |
| P4.F | Offline plan/apply, verified backup and same-path restore support stopped terminal deployments within the applicable layout. Explicit adjacent upgrades cover 9→10→11→12→13. Catalog, CAS and companion stores have independent schemas and leases. | Historical layouts before epoch 9, separate-machine controller storage, coordinated retention, platform/filesystem durability and the full mixed-version runner matrix. |
| P4.G | Epoch 11 is the fresh Host default. Epoch 12 enables incremental CMake checkpoints. Epoch 13 adds authenticated CMake dispatch receipts and remains opt-in. The current Host refuses new workflow/process admissions on historical ledgers. Standalone workflow and ordered-command paths, campaign trial evidence, native Lore and environment locks have production writers. | Epoch 13 recovery and compatibility gates, final historical retirement policy, cross-store retention and production workload measurements. |

| Ledger | Current reader and existing writer | Fresh admissions | Offline operation |
| --- | --- | --- | --- |
| Legacy SQLite, native 2–8 | Existing contracts, including recovery and finalization of accepted operations | Refused by current Host | No supported deployment conversion or backup through this command. Export and archive preserve historical bytes. |
| 9 | Canonical checkpoints, process evidence and native profile analysis. Historical selection remains JSON. | Refused | Backup/restore where eligible. Approved 9→10. |
| 10 | Adds ordered selection rows. | Refused | Backup/restore where eligible. Approved 10→11. |
| 11 | Adds native JSON-origin CMake admission and typed fresh process input. Full canonical CMake checkpoint verification at dispatch. | Default | Backup/restore where eligible. Approved 11→12. |
| 12 | Adds incremental CMake checkpoint rows. Dispatch still verifies the full canonical frame. | `CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS=1` | Backup/restore where eligible. Approved 12→13. |
| 13 | Adds durable CMake dispatch bindings and receipts. Process evidence keeps its own protocol. | `CMAKEWORKFLOW_INCREMENTAL_DISPATCH=1` | Backup/restore where eligible. No downgrade or implicit conversion. |

The ledger directory occupies the legacy database filename in fresh workspaces.
Binary readers reject unsupported application IDs and epochs before writable
initialization. An existing recognized ledger keeps its persisted epoch when
flags change. Pre-lease writers require external quiescence. CAS and document
catalog fences have their own versions. [Persistence inventory](persistence-inventory.md)

| Priority and category | Work and acceptance criteria |
| --- | --- |
| 1. Correctness gate for promotion | The single-node explicit retry can follow checkpoint advancement when the running node still matches its retained receipt. A checkpoint with no receipt, several uncertain nodes, or changed node evidence requires operator handling and cannot authorize retry through this API. Qualify real SSH transport recovery and cancellation at platform-specific dispatch boundaries before default cutover. |
| 2. Migration and compatibility blockers | Run the deployment and archived-writer matrix on Windows and macOS. A distinct SQLite application ID fences earlier writers on ledgers with mixed workflow evidence contracts, including older executables that recognize the same epoch. Keep historical readers and their original evidence contracts. |
| 3. Production readiness gaps | Establish supported release/retention policy for operation pins, History provenance, CAS/Action Cache, Lore, managed tooling, controller and backups. For deployments spanning machines, define quiescence, ownership and coordinated restore. Qualify profiler, deployment and real SSH gates separately. Promote epoch 13 only once the applicable correctness, compatibility and acceptance gates pass. |
| 4. Performance optimizations | Benchmark production Host paths on matched fresh 11/12/13 deployments, varying graph size, density, jobs, batch size and resource contention. Measure scheduler, WAL/DB writes, checkpoint and receipt verification, cold recovery, report/History, CAS and memory. Process checkpoint row storage and authenticated dispatch need a separate design in the process domain with unchanged birth-token, launch/exit and terminal guarantees. [Measurements backlog](p4-persistence-performance.md) |
| 5. External acceptance gates | Live elevated Windows ETW and macOS Instruments require the labelled runners in `p4e-live-profilers.yml`. Run the platform matrix, including NTFS/APFS, on appropriate runners. Real device failure and power loss require a dedicated fixture. Hosted ETW smoke, process kill and injected I/O errors cover separate boundaries. |

### Incremental deployment and reconciliation protocol

Use separate approved `workflow storage plan` and `apply` invocations for
each hop. Existing backup manifests use the same schema with an adjacent
target epoch. A verified pre-upgrade backup publishes before the exclusive
offline writer commits the new schema, evidence discriminator, approval
receipt, migrated application ID and `user_version` in one SQLite transaction. Existing terminal
workflow evidence keeps its canonical-frame or incremental-row contract.
Epoch 13 only writes receipts for newly accepted work. Process, terminal
report, Document Store, History and CAS storage formats keep their own
versions. Companion roots are leased and verified, and their bytes remain
unchanged by apply.

After interruption, SQLite reconciles the rollback journal before the
approved source inventory is checked again. A committed retry verifies the
stored approval and backup. A restore uses the original paths, a vacant or
matching destination and operator confirmation that no later effects exist.
These are ordered publication and ledger commit boundaries across stores.

On the cold recovery path, the current verified checkpoint may supply the
canonical digest for retry when it has one running node and its full node
frame matches the authenticated intent in an attempt-zero receipt. The
decision, actual authorizing receipt and canonical source digest commit
together. Retry still requires explicit quiescence and the one-shot resume
claim. Launch remains outside SQLite. The steady-state gate still reads
only the selected Merkle paths and commits receipt plus latest pointer
before starting a worker.

### Incremental dispatch fault boundaries

The Linux Host fixture runs a real CLI subprocess and separate controller
connections. Each row uses a fresh epoch-13 workspace. The advanced-head
wire fixture also changes the running node evidence to test refusal, then
advances the head with unchanged running intent and retries using the new
canonical digest.

| Injected boundary | Observed state and retry |
| --- | --- |
| Admission committed, reply interrupted | Retry finds the original operation and schedules accepted work once. |
| Before checkpoint commit | No receipt and no external effect. Exact retry returns the authorized operation. |
| Checkpoint committed, before receipt commit | No receipt and no external effect. Exact retry returns the authorized operation. |
| Receipt committed, before launch, including the runner's before-execute hook | Receipt retained and no effect. Exact retry and unadmitted resume cannot launch work. |
| Child has started | The child writes one observed effect before Host termination. Exact retry retains the operation without starting the child again. |
| Exit observed, before durable outcome | One external effect and no finalization. Exact retry preserves uncertainty. |
| Terminal commit, before History | The terminal report is readable after restart and History can finish independently. |
| History committed, before ledger acknowledgement | The same terminal operation is returned and History recovers its acknowledgement. |
| Terminal report computed, before controller receives reply | The transport drops the report reply. Reconnected controllers retrieve the same terminal operation without repeating its effect. |

Parallel CMake execution verified a two-node receipt, serialized contention
on a named resource, and a dependent batch. Native report fixtures covered
cancellation after dispatch. The tests exercise selective authentication and
one-shot resume within the stated operation and quiescence guarantees.

### Current Linux x64 verification commands

```sh
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true -m:2 --no-restore
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 \
  -o /tmp/cmwf-p4g-native --artifacts-path /tmp/cmwf-reconcile-native-build \
  -p:TreatWarningsAsErrors=true -m:2
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -p:PublishAot=false \
  -p:RecoveryFaultInjection=true -p:TreatWarningsAsErrors=true \
  --artifacts-path /tmp/cmwf-reconcile-fault-build -o /tmp/cmwf-p4g-fault -m:2

host=tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/CMakeWorkflow.Host.Tests.dll
native=/tmp/cmwf-p4g-native/CMakeWorkflow
fault=/tmp/cmwf-p4g-fault/CMakeWorkflow
dotnet "$host" --incremental-checkpoint-tests
dotnet "$host" --execution-engine-tests
dotnet "$host" --workflow-dag-tests

env -u CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS -u CMAKEWORKFLOW_INCREMENTAL_DISPATCH \
  dotnet "$host" --binary-workflow-wire-tests "$native" "$fault"
env -u CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS -u CMAKEWORKFLOW_INCREMENTAL_DISPATCH \
  LD_LIBRARY_PATH=/tmp/cmwf-reconcile-capnp/usr/lib \
  dotnet "$host" --native-report-tests "$native" "$fault" \
  /tmp/cmwf-reconcile-capnp/usr/bin/capnp "$PWD/src/CMakeWorkflow.Binary.Capnp/Schema/executionReport.capnp"
env -u CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS -u CMAKEWORKFLOW_INCREMENTAL_DISPATCH \
  dotnet "$host" --deployment-lifecycle-tests "$native" "$fault"
env -u CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS CMAKEWORKFLOW_INCREMENTAL_DISPATCH=1 \
  dotnet "$host" --incremental-dispatch-fault-tests "$native" "$fault"

env -u CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS -u CMAKEWORKFLOW_INCREMENTAL_DISPATCH \
  dotnet "$host" --incremental-migration-tests "$native" "$fault" \
  /tmp/cmwf-reconcile-epoch9/CMakeWorkflow /tmp/cmwf-p4g-epoch11/CMakeWorkflow \
  /tmp/cmwf-p4g-epoch12/CMakeWorkflow /tmp/cmwf-p4g-epoch13/CMakeWorkflow
```

Binary workflow, native report and deployment lifecycle checks were repeated
with each flag set individually. Native report tests assert epoch 11 with
both flags unset. The archived managed writers were published from
`7264d5e12f87bcece353b179ca8d98a72e4ef9fe`,
`1d01f45a819aa5f7a7c49ac22f9a7b518b0ec6d1`,
`77b193753923f2abefd6cb1364fecc38e2b18eea` and
`efe2d6b78749f727e96ff93d946ce626d000ab0e` using the pinned commands in
the incremental dispatch acceptance workflow. The migration fixture checks
the original checkpoint and report identities, History provenance, CAS
roots, restored source epochs, exact replay and new writer behavior. It also
compares ledger bytes before and after the archived writers are refused.
All three source cases (9, 11 and 12) passed on tmpfs and on ext4. The ext4
command adds `"$PWD/out"` as its last argument. The new migrations cover
termination on both sides of the SQLite commit and validate that damaged
approval metadata, missing report evidence and an unsupported schema are
refused. Linux validation leaves the fresh writer at epoch 11 with the two
explicit opt-ins. The upgraded workflow matrix still needs Windows and macOS
runner results and real SSH acceptance before a cross-platform default cutover.

### Earlier reconciliation verification on Linux x64

The GitHub run at the audited revision was manual and enabled epoch 13.
It passed the checkpoint/receipt, NativeAOT, crash/reconcile/resume and
terminal replay checks. The revised workflow isolates the two opt-ins, adds
the default run and verifies epoch-13 offline restore. Main CI already
packages Linux, Windows and macOS NativeAOT, runs default workflow recovery
on Linux and Windows and runs offline deployment on all three platforms.
The fast gate now includes the existing scheduler scaling and DAG tests.
[GitHub run](https://github.com/cpp20120/CMakeWorkflow/actions/runs/46676464943)

The local build used .NET 10.0.114 and official Cap'n Proto 1.5.0. Strict
Release and Linux x64 NativeAOT passed. The managed fault publish was kept
separate. The runtime matrix used fresh fixture directories in each case.

```sh
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true -m:2
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 \
  -o /tmp/cmwf-reconcile-native --artifacts-path /tmp/cmwf-reconcile-native-build \
  -p:TreatWarningsAsErrors=true -m:2
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -p:PublishAot=false \
  -p:RecoveryFaultInjection=true -p:TreatWarningsAsErrors=true \
  --artifacts-path /tmp/cmwf-reconcile-fault-build -o /tmp/cmwf-reconcile-fault -m:2
```

In the commands below, `host` is
`tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/CMakeWorkflow.Host.Tests.dll`.
`native` and `fault` are the `CMakeWorkflow` executables in the publish
directories above. `capnp` is the official executable and `schemas` is
`$PWD/src/CMakeWorkflow.Binary.Capnp/Schema`.

| Commands | Result |
| --- | --- |
| `dotnet "$host" --incremental-checkpoint-tests`, `--execution-engine-tests`, `--workflow-dag-tests` | Passed. Covers dirty write counts, authenticated partial reads and receipt tampering, exact batch and scheduler scan regressions. |
| `dotnet "$host" --binary-workflow-wire-tests "$native" "$fault"` | Passed with both flags unset, with `CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS=1`, and with `CMAKEWORKFLOW_INCREMENTAL_DISPATCH=1`. Concurrent same-request admission, SIGKILL before the next effect, explicit recovery and no replay of the completed effect passed. |
| `dotnet "$host" --native-report-tests "$native" "$fault" "$capnp" "$schemas/executionReport.capnp"` | Passed with the same three settings. Verified default epoch 11 with flags unset, canonical frame/receipt separation, kill/retry around terminal commit, exact replay, missing and corrupt evidence, success/failure/cancellation and official frame checks. |
| `dotnet "$host" --deployment-lifecycle-tests "$native" "$fault"` | Passed for all three settings with terminal workflow evidence, exact replay after same-path restore, external roots and Action Cache release/collection. Unsupported upgrade planning refused. |
| `dotnet "$host" --deployment-lifecycle-tests "$native" "$fault" /tmp/cmwf-reconcile-epoch9/CMakeWorkflow`, repeated with `"$PWD/out"` as the final argument | Passed on tmpfs and ext4 with the managed writer rebuilt from `7264d5e12f87bcece353b179ca8d98a72e4ef9fe`. Exercised approved 9→10→11, stale approval, interrupted transaction, old-writer refusal, same-approval retry and historical workflow/process replay. Retry after commit now takes external leases before verifying live evidence. |
| `dotnet "$host" --native-profile-history-tests "$native" "$fault"`, `dotnet "$host" --native-script-recovery-tests "$native" "$fault" src/CMakeWorkflow.Scripting/CMakeWorkflow.Scripting.csproj` and `dotnet "$host" --binary-operation-kinds-tests "$native"` | Passed. Verified native Linux profiling and History without legacy sidecars, script replay following terminal publication and Host termination, and all nine CMake kinds through current JSON and binary admission. Script and operation-kind cases also passed on epoch 13. |
| `dotnet "$host" --process-domain-wire-tests` and the separately compiled fault harness with `--durable-persistence-tests`, `--process-recovery-tests`, `--native-process-tests "$capnp" "$schemas/processEvidence.capnp"` | Passed. Includes native process birth/launch/exit and hard-kill recovery, duplicate resume and process-domain lost receipt. |
| `dotnet tests/CMakeWorkflow.IntegrationTests/bin/Release/net10.0/CMakeWorkflow.IntegrationTests.dll "$native" --artifacts` and the same runner with `"$fault" --recovery` | Passed. Covers standalone artifact authority and conservative retry or success after explicit reconciliation. |
| `dotnet run --project tests/CMakeWorkflow.Storage.Documents.Tests/CMakeWorkflow.Storage.Documents.Tests.csproj -c Release -p:TreatWarningsAsErrors=true` | Passed. Covers document identity, compatibility, retention, corruption and cross-process leases. The History, pipeline ledger, pipeline child coordinator and campaign test executables also passed. |

Linux fixture results cover specific fault boundaries. The full mixed-version
archived matrix, live Windows/macOS profiling, the real SSH deployment/controller
scenario, and power-loss and storage-device behavior remain unverified in this
reconciliation. The previous reports record earlier runs under their own
revisions.

## Host authority and compatibility

- JSON workflow admission validates the exact bytes before native publication.
  The typed submission must round-trip through the canonical Cap’n Proto codec
  without a change in meaning. The ledger binds the original SHA-256 and
  manifest path alongside the independent DocumentId, BlobId and canonical
  digest. Selection, History policy and source binding remain part of request
  identity. The existing dispatch plan binds the admitted representation.
- Exact workflow retry verifies the retained document in the existing catalog
  for both ingress formats. The original submission file may be absent.
  Binary and JSON-origin request domains remain separate. Concurrent
  admissions compare the committed input descriptor before returning.
- Epoch 11 is the writer fence for the new authority. An older writer cannot
  interpret an empty legacy snapshot as the admitted workflow or process
  input. Fresh Host workspaces claim the native ledger directory. Existing
  workspaces and cache namespaces retain their format. Binary epochs 2–10
  continue to read and replay their retained evidence. Fresh JSON CMake
  admission into an older native ledger requires the supported offline
  upgrade.
- Offline upgrades 9→10 and 10→11 require separate approved plans and receipts.
  Epoch 11 preserves binary workflow identities. The upgrade rejects retained
  authoritative CMake JSON snapshots. It explicitly marks previous process
  snapshots as historical, preserving their bytes and hashes. New process
  operations use a versioned Cap’n Proto invocation graph in the ledger,
  bound by a frame digest and the original exact public SHA. Dispatch,
  checkpoint confirmation, recovery, replay and deployment verification
  verify the admitted process input.
- A fresh Action Cache initializes CAS v3 under the namespace lease. Initialization
  records a restartable intent, commits the catalog and reference index, and
  publishes the format marker last. Existing cache key policy, payload hashes,
  legacy layouts, explicit import, and collector fencing are preserved.

## Linux x64 verification

| Verification | Observed result |
| --- | --- |
| Strict Release solution build and Linux x64 NativeAOT CLI publish | Passed with warnings treated as errors. Fault injection used a separate managed publish and test build. |
| Managed Host RPC, CLI, SDK catalog and source binding | Passed. Includes disconnect and reconnect, single execution, cancellation, History retry, default JSON workflow replay with lost source and missing native input refusal, and explicit recovery from captured source. |
| Independent .NET SDK | Packed Contracts, Client and Scripting to a local NuGet feed. The Linux x64 NativeAOT consumer passed package dependency audit and Host IPC smoke with typed start, events, artifacts, cancellation and reconnect. |
| Default process RPC | Passed after removing the original JSON. A corrupt native frame refused exact replay. The external effect ran once. |
| Native process recovery fault suite | Passed after fixing the transaction binding in the resume claim. The suite exercised process launch evidence, hard kill, concurrent resume ownership, event and report projection, and official canonicalization. |
| Nine CMake kinds, native preparation and reports | Passed. Includes native target/profile preparation interruption, report publication failure, exact recovery, artifact download, and corrupt report refusal. |
| Action Cache | Passed fresh default indexed initialization, indexed eviction and missing-index collector and initializer refusal, corruption and missing payload refusal, historical key reuse, and interrupted explicit import. |
| Offline deployment | Passed isolated and multi-store lifecycle tests with the epoch-9 producer. Includes separately approved 10→11 upgrade, rollback journal recovery, historical process replay after source deletion, and approval retry. |
| Native scripting and pipeline recovery | Default scripting recovered a published report with the same operation and a single effect. The file-based scripting CLI and external fragment smoke passed. Pipeline manifest, persistence, coordinator, GitHub and federation test executables passed. |
| Profile History | Passed indexing and retry with missing or corrupt JSON projections. A corrupt native report refused verification. |
| Archived compatibility | Historical producer and actual epoch-2 through epoch-7 executables passed compatibility and old-writer fence tests. The epoch-9 producer passed deployment upgrade. A retained epoch-10 executable refused the epoch-11 fence. The archive directories and local verification scratch contained no epoch-8 executable or binary matching the previously recorded size. The retained Git history jumps from epoch 7 at `f37e06f` to epoch 9 at `9495194`; no exact epoch-8 source revision was found in refs or reflogs. |
| Campaign and SDK ecosystem | Campaign test executable and Linux core SDK ecosystem passed. |
| Real OpenSSH and SSH.NET | Default native Git controller experiment passed managed toolchain and vcpkg preparation, Host interruption and recovery, native terminal evidence, retained receipts, and transport loss across request and result boundaries. Operation `416ce3af62e4423c97a856ed92a642bb` retained vcpkg receipt `341747db82f7d990df24696f0ba79effc9da8d3f54b1fe1685624213bd9d0e8b`. The SSH Host deployment scenario also passed with an epoch-9 producer, approved 9→10 upgrade, multi-store restore, exact replay without a second effect, and safe new admission. |
| Wire and generated schema | Managed wire tests and all nine schema regeneration checks, official C++ wire and schema evolution, and MSBuild generator regression passed. |


### Reproduction

Set `CLI` and `FAULT` to the production Linux x64 NativeAOT and separate
`RecoveryFaultInjection=true` executables. Set `EPOCH9` to the retained
historical executable. The tests create and remove their own workspaces.

```sh
dotnet build CMakeWorkflow.slnx -c Release -warnaserror
tests=tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/CMakeWorkflow.Host.Tests.dll
dotnet "$tests" --durable-workflow-wire-tests
dotnet "$tests" --process-domain-wire-tests
dotnet "$tests" --binary-operation-kinds-tests "$CLI"
dotnet "$tests" --deployment-lifecycle-tests "$CLI" "$FAULT" "$EPOCH9"
dotnet "$tests" --native-profile-history-tests "$CLI" "$FAULT"
```

The native process hard-kill and resume test needs a fault-enabled test
executable and the official `capnp` compiler. Pass `--native-process-tests`
with the compiler and `src/CMakeWorkflow.Binary.Capnp/Schema/processEvidence.capnp`.
The live SSH test uses `--sshnet-live-lifecycle-tests binary-experiment`
with the existing pinned OpenSSH fixture, separate production and fault
executables, and a managed-toolchain store.

## Standalone and campaign residual increment

Standalone `workflow run` and the local target and profiling adapters use
the existing workflow planner, dispatch-binding codec, runner and checkpoint
codec. A run directory owns `run.native/evidence.sqlite`. Its immutable
admission holds the canonical workflow and dispatch documents with verified
hashes. SQLite commits the write-ahead checkpoint. The existing local run
and build-tree leases still govern execution. The public `run.json` is a
projection. Report lookup, History import and replay use native evidence when
the native namespace exists. Legacy run directories can still be read and
reconciled. Standalone commands have no Host operation handle and no
background recovery after the CLI exits.

Profile replay uses the existing prepared replay graph. It verifies the
original evidence and executable identity before capture. Each pass uses the
same workflow execution admission as other `profile_snapshot` nodes.
Prepared target calls made by a CMake bridge continue to use their caller's
ownership arrangement.

Mutation and weak-memory campaign completion binds the exact external
report in a canonical Cap’n Proto document. History verifies this binding
before importing the external report. Campaign `report.json` remains an
external tool payload. `campaign-completion.json` is a projection for these
native runs and continues to serve historical directories.

## Standalone and campaign boundaries

Standalone commands can use separate source, build and results paths. Their
local SQLite file is private to the original run-directory path. It does not
participate in the Host deployment admission barrier. The prepared target
path runs under the calling CMake build's ownership.

The following increments describe their original verification state. The
current acceptance backlog is above.

### Fuzz terminal evidence follow-up (verification pending)

New fuzz runs claim a `campaign.native` namespace before publishing a report.
The existing canonical CampaignTerminal document binds the exact terminal
`report.json` bytes. The report retains its public schema version and carries
`NativeEvidenceVersion` and the exact `FinalCorpusSha256` when a final inventory
was produced. The inventory and report are written before the completion frame.
Triage and merge verify the frame and the report bytes before use; merge and
failed-input triage also verify the bound corpus inventory. A missing completion
in a fenced directory refuses rather than falling back. A retained native report
also refuses when its namespace is removed. Historical fuzz reports without the
native marker remain readable. History retains the fuzz format and artifacts and
binds its source identity to both the native completion and report.

This increment adds campaign and History regressions for report substitution,
corpus/inventory substitution and missing completion. Strict Release, NativeAOT,
real fuzz execution and all regression tests are **not yet run** for this change.
This does not introduce a durable campaign scheduler or claim crash-resume of
fuzz trials. The interleaved target sequence, historical profiling scheduler and
final legacy writer policy remain open. P4.G is not closed; P5 is not started.

### Typed fuzz inventory and indexed CAS receipt import

Fuzz completion v3 binds the exact digest of
`campaign.native/final-corpus.capnp`. Merge, failed-input triage and History
verify that inventory by digest and canonical encoding. Earlier runs retain
their original inventory readers. The reports still bind exact JSON; the
typed inventory is scoped to the run directory.

Current writers publish operation receipts and action results in indexed CAS
v3. Offline import verifies legacy blobs before publishing new references.
Receipt import commits the SQLite reference batch under the namespace lease.
The source is retained, and a pre-commit interruption can leave reclaimable
blobs in the destination. The cross-platform CI gate runs the corpus codec
fixture, and the NativeAOT archive test uses the existing fault-injection CLI
to interrupt receipt import before commit.

Local Linux x64 acceptance passed against the default Host configuration.
The archive fixture checked missing and corrupt blobs, interruption before
the reference transaction, concurrent retry, retained payload collection
and an Action Cache hit after import. A separate legacy producer fixture
generated the action reference with an archived epoch-9 CLI, then restored
the cached output with the current NativeAOT CLI. Campaign and History
fixtures accepted the typed corpus without its JSON export and refused
modified evidence. Windows and macOS results remain runner acceptance.


### Ordered-command journal and interleaved sequence follow-up (verification pending)

Fresh historical captures and `workflow sequence` use typed SQLite command and
argument rows under `commands.native/journal.sqlite`. Dispatch follows committed
intent; completion records observed exit status, elapsed time, output hashes and
available process resources. Native resume verifies the journal and captured
outputs without trusting `commands.json`, which remains an export. Unknown
outcomes refuse automatic repetition. Historical capture binds the exact saved
schedule digest before dispatch, and schedule/completion schema 2 distinguishes
native runs from schema-1 archives. The immediately preceding schedule reader
rejects schema 2; actual archived executable acceptance is still pending.
History verifies native command evidence against the completion digest. Public
measurement schedules, manifests and raw profiler payloads retain their formats.

The two-target adapter keeps the existing build-tree ownership and inherited
terminal streams. Each invocation writes an independent journal under the worker
build tree `.cmakeworkflow/sequences/<id>`, preserving build/run/build/run order
and binding each built executable hash to its run. Nonzero exits stop the sequence;
uncertain outcomes are not successful. It is request-owned and has no Host
resume API. A later explicit sequence call is a new run.

Added regressions for projection substitution/deletion, missing or modified SQLite,
changed timeout, History import without the projection, missing native namespace,
sequence order and nonzero exit. No strict build, NativeAOT or runtime verification
has been performed for this increment. Durable campaign definitions/trial evidence,
final legacy writer policy and acceptance remain open. P5 is not started.

### Campaign definition and trial increment (verification pending)

Mutation, queue mutation, weak-memory and fuzz run paths admit an immutable
option map into the existing ordered SQLite journal before subprocess dispatch.
Each invocation owns a distinct trial namespace. A completed negative exit can
be followed by another trial; an incomplete intent cannot. Completion v2 binds
the definition and ordered trial evidence, including captured output digests.
History and fuzz consumers verify the binding. Historical completion v1 remains
readable. No automatic campaign resume or distributed scheduler is introduced.

The campaign regression exercises negative and positive observed outcomes and
refuses substituted trial output. Compilation, runtime tests and schema
regeneration remain pending. Legacy writer retirement and final acceptance
remain open. P5 is not started.

### Historical admission retirement (verification pending)

The current Host refuses new workflow and process admissions on historical
ledgers with `native_admission_requires_epoch_11`. The transactional identity
lookup precedes the fence, so historical exact retries and conflicting IDs
retain their existing behavior. Previously accepted operations continue under
their original evidence contracts. Offline upgrades 9→10→11 remain explicit;
epoch 10 is no longer an admission destination. Historical test inputs are
seeded by test-only code or archived executables. The SSH deployment fixture
upgrades through both epochs before fresh admission.

This is an implementation increment, not an acceptance record. Strict build,
runtime, archived-writer matrix and external platform acceptance remain to be
verified before closing P4.G and starting P5.


## Pipeline manifest cutover

Pipeline ledger v5 is the production default. The native stage and provider
paths open the retained manifest, verify its framed blob, canonical segment
and logical document identity, then work with the typed pipeline graph.
Public JSON keeps the existing admission digest and is rendered on demand.
The coordinator reuses existing stage revisions, child correlation IDs and
lost-reply recovery. Provider attempts retain their exact pinned run and
attempt IDs with typed SQLite rows. Evidence references keep their external
formats.

Historical versions 1–4 require the approved offline migration. The old
ledger and exact historical manifests remain in a standalone verified backup.
The migration publishes immutable documents before committing the schema fence,
references and backup receipt in SQLite. An interruption before commit leaves
the old ledger authoritative. An interruption after commit can be retried
with the same approval and backup. See the [storage commands and compatibility
details](persistence-inventory.md#pipeline-manifest-lifecycle).

Local Linux x64 verification passed with strict Release build and the
existing Pipeline, persistence, coordinator, GitHub and federation suites.
The persistence fixture migrated formats 1–4, exercised concurrent admission
and verified historical result and provider attempt identities. It rejected
absent and corrupted retained blobs. An archived pre-cutover writer created a
format-2 ledger and refused the same ledger after the NativeAOT CLI upgraded it.

The NativeAOT acceptance used the existing fault-injection build to kill
apply before the SQLite commit and again after commit. The first kill retained
the historical authority. The second allowed a retry with the same plan and
backup. CI runs the codec fixture in the cross-platform fast gate and this
acceptance in the existing NativeAOT jobs. Windows and macOS results await
those runners.


## Fuzz results and historical schedule authority

Fuzz completion v4 retains separate definition, terminal result and final
inventory documents. Native merge, triage and History can open the run
without report or inventory projections. The historical migration retains
the original result digest and terminal identity for History. Trial reads
verify the existing SQLite intent and outcome records without materializing
a campaign JSON command projection.

Historical capture binds the typed schedule to its existing command journal.
The offline upgrade validates the actual saved order and archives the
digest-bound schedule and original SQLite journal. The historical History
adapter reuses the saved measurement order and keeps its existing units and
sample identity. The capture manifest and numerical JSONL evidence remain
dependencies of historical History import.

The remaining campaign-wide cutover includes typed mutation and weak-memory
results, indexed-CAS corpus payload retention, typed historical numerical
evidence and domain-specific reconciliation for unresolved subprocess
outcomes. See the [persistence inventory](persistence-inventory.md#fuzz-and-historical-schedule-storage).
