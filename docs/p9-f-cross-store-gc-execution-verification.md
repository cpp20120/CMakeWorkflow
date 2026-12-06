# P9.F cross-store collection execution verification

## Native capability

| Store and capability | Execution contract |
| --- | --- |
| Standalone Document Store SQLite schema 2, CAS v2 | `standalone-document-catalog-2/blob-with-descriptors/v1`. Reclaim one approved blob after confirming its exact approved descriptor group is gone. One or more dedicated registered stores may participate. |
| Document Store execution/report schemas 3–5, campaign schemas 6–9, historical schemas 10–12, Workspace evidence schema 13 | Existing typed observation and retention contracts apply. Execution eligibility remains closed. |
| Indexed CAS, action cache, artifact and corpus payloads, Host, Pipeline, History, Experiment Controller, Lore and Tooling | Existing observation only. Shared placement, external authority, unsupported native schema and dependency cycles fail closed. |

## State and effect protocol

1. Reopen the exact published canonical plan and approval. Acquire adopted deployment leases, then registered domain leases in path order, the Workspace Catalog lease and its intrinsic evidence lease.
2. Run P9.E live validation while those leases remain held. Persist an admission intent binding the approval, plan, stable operation and graph projection. Install maintenance checkpoints across the target domains before committing any unit intent.
3. Persist a unit intent, verify its exact native group, commit descriptor pruning with SQLite FULL synchronous settings, confirm descriptor state and record descriptor progress.
4. Verify the remaining blob and reader preconditions, reclaim the approved file and confirm absence. Persist the unit receipt and advance the completed prefix transactionally.
5. Release owned target checkpoints and publish the terminal receipt. Cancellation stops between units and records progress with its fencing intact. Abandonment journals its terminal intent before releasing checkpoints.

Mapped readers hold an open blob stream after opening through the deployment lease. Execution excludes new cooperative readers with the active deployment fence and detects existing readers through an exclusive file-open check. The same fence stays held through unlink. The regular-file checks use Linux `statx`, Darwin's inode64 `lstat` layout and Windows file attributes. [Apple XNU stat ABI](https://github.com/apple/darwin-xnu/blob/main/bsd/sys/stat.h)

| Interruption evidence | Reconciliation |
| --- | --- |
| Unit intent and original group present | Recheck eligibility, membership, length and digest before pruning. |
| Unit intent, descriptors absent and original blob present | Confirm the expected projected graph and resume the descriptor boundary. |
| Descriptor progress and blob absent under owned checkpoints | Confirm that the graph matches that deletion and record the unit receipt. |
| Missing checkpoint, drifted graph, missing blob with surviving descriptor, changed blob or new consumer | Block continuation. An explicit abandonment can close the execution after acquiring the approved target fences. |
| Unit receipt in the completed prefix | Recovery keeps the receipt. A reappearing effect resource blocks further execution. |
| Terminal receipt | Replay the saved outcome using its original operation and exact approval binding. |

Graph proof binds unchanged inventories and independent descriptor and blob partitions. A surviving edge stays in its source's partition, including the edge's identity and existence semantics. Optional edge resolution can follow approved target disappearance. Live coverage and completeness still reject a missing required target. Current retention and remaining native eligibility are checked once per recovery boundary with the current evaluation instant. This protocol operates against cooperative local readers and writers. The authorization boundary extends through each native effect. Independent mutation outside the lease protocol is outside acceptance.

## SDK

```csharp
var id = new CollectionExecutionId(operation);
CollectionExecutionReceipt status = catalog.InspectCollectionExecution(id);
CollectionUnitReceipt first = catalog.InspectCollectionExecutionUnit(id, 0);
```

Typed inspection uses the catalog registry. Production admission and recovery use the CLI coordinator and its offline boundary. Execution evidence stays outside the reference graph. Back up the Workspace Catalog before upgrading schema 3 to 4. Earlier catalog binaries refuse schema 4. Restoring a catalog-only backup while an execution has native effects can lose its recovery proof. Preserve the journal and its target checkpoints together for operational recovery.

## Durability and measurement

The fault CLI interrupts the process before or after admission, the unit intent, descriptor transaction/progress, reclaim, unit receipt and terminal receipt. Recovery checkpoints a matching native SQLite WAL before graph observation. Unix directory synchronization covers the observed unlink before recording the unit result. The guarantee under test is process interruption. Power-loss behavior depends on the filesystem, storage device and operating system.

The native measurement harness uses actual stores and the reviewed apply command with 1, 100 and 1,000 units. The reported end-to-end time includes process startup, coordinated observation, admission, native SQLite commits, reclamation and receipts.

### Linux x64 NativeAOT baseline on ext4

The fixtures used 464-byte-class workflow blobs, one descriptor per document blob and one four-byte orphan in each two-store case. The timed interval begins with starting the native apply process and ends with its terminal receipt. Setup and review occur before this interval. Both registries use SQLite FULL synchronous settings. These are single workstation runs.

| Units | Dedicated stores | End-to-end | Removed file bytes |
| ---: | ---: | ---: | ---: |
| 1 | 1 | 235.36 ms | 464 |
| 100 | 2 | 11.23 s | 45,940 |
| 1,000 | 2 | 113.55 s | 463,540 |

The baseline covers end-to-end execution and the separate restart sample below. It leaves per-stage timing, allocation and peak RSS measurement open. Multiple descriptors and required non-retaining dependencies are exercised by the projected-state model. The real schema 2 fixture uses individual workflow descriptors and an orphan.

## Local acceptance

Linux x64 passed the strict Release solution build with zero warnings and errors, the seeded expected-progress model, official Cap’n Proto regeneration, and the final NativeAOT execution fixture with the isolated recovery CLI. The fixture covered a reviewed schema 3 plan applied after migration to schema 4, a multi-store plan, an orphan blob, an empty plan, protected native content, an explicit Workspace pin, effective and elapsed leases, active readers, an unavailable deployment lease, digest refusal and stale-plan refusal.

The fixture terminated the process at all 15 execution boundaries. It replayed the same terminal receipt, refused a blob that reappeared with its previous digest, and preserved the completed prefix during abandonment. For two units on tmpfs, the resume invocation after reconciliation of an interrupted descriptor commit took 34.37 ms, including process startup. This measurement excludes the preceding reconciliation invocation.

Regression coverage includes the managed P9.A–P9.E fixtures, P9.E native planning, historical Workspace adoption and exact replay for epochs 9–13, native graph and retention, workflow artifacts, Pipeline, History, Tooling and Campaign recovery. Windows x64 and macOS ARM64 execution gates run in the existing CI matrix.
