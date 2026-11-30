# P4.G native cutover verification

Baseline revision `f092f65a2681c3712dd51271fa43c7eac12264fd`. The cutover
changes through the standalone/campaign increment are retained in the repository. **P4.G acceptance remains open.** P5 has
not started.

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

## Remaining implementation and verification

| Scope | Remaining work |
| --- | --- |
| B.1 standalone | The ordered-command native journal and two-target sequence increment below implements the remaining write-ahead command authority; strict build, runtime and final default-path verification remain open. |
| B.3 campaign | Pipeline child launch through the Host uses native admission in fresh workspaces and the pipeline ledger remains separately owned. Mutation and weak-memory History now verify native terminal documents. Fuzz terminal report and final corpus inventory binding, plus History/triage/merge verification, are implemented in the follow-up below; runtime acceptance, durable campaign definitions and trial orchestration evidence remain open. |
| B.5 historical policy | Historical JSON workspaces stay writable through their compatibility paths. Retirement and the full independently verified old-writer matrix remain open. |
| B.6 inventory | The [persistence inventory](persistence-inventory.md) records remaining standalone and campaign authorities and identifies intentional JSON protocols and projections. |
| External verification | This pass has no current remote CI or live Windows ETW or macOS Instruments results. |

Standalone commands can use separate source, build and results paths. Their
local SQLite file is private to the original run-directory path. It does not
participate in the Host deployment admission barrier. The prepared target
path runs under the calling CMake build's ownership.

P5 remains gated by the open P4.G implementation and acceptance criteria.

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
uncertain outcomes are not successful. It is request-owned, not a durable Host
operation, and has no resume API. A later explicit sequence call is a new run.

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
