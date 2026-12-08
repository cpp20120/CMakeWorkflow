# ADR 0018 — Offline deployment lifecycle

## Scope and authority

Version 1 of the offline lifecycle covers an isolated workspace at its original canonical path. Its current compatibility window is a native epoch-9 ledger upgraded to epoch 10, and stopped backups and restores of either epoch. Legacy SQLite workspaces and native epochs 2–8 keep their existing readers and writers. The default writer policy is unchanged. Version 2 extends the offline protocol to the external roots described below. Live snapshots, relocation and downgrade remain outside its scope.

SQLite remains the operation authority. Epoch 9's stored selection arrays are private admission data. The upgrade projects those arrays into the epoch 10 selection tables without reserializing the accepted snapshot, altering the request digest, or generating new operation IDs. The schema, version and approved upgrade receipt commit in one SQLite transaction. An epoch-9 binary refuses the epoch-10 ledger. Quiescence of older binaries, remote agents, process descendants and independently invoked writers is an operator condition because they cannot all acquire the current deployment lease.

## Publication and refusals

The workspace ledger holds a shared deployment lease while writable. The CLI collector participates for the execution CAS. The stopped lifecycle takes the exclusive lease. The operation ledger must contain durable terminal finalizations for all accepted operations. Missing or mismatched input, plan, report, bound Lore snapshot or mandatory terminal artifact evidence precludes a snapshot. Epoch 10 can acknowledge the same previously approved upgrade from its persisted receipt after verification of the pre-upgrade backup.

The canonical Cap’n Proto manifest captures workspace identity, ledger and catalog versions, the runtime platform, configured store paths, and the sorted workspace file inventory. Files are bound by length and SHA-256. On Unix it also records ordinary permission bits. Preserve the approval digest out of band. Inspection and verification are read-only. Planning may create the lock file but does not change persistence authority. Apply compares the approved inventory under the lease, publishes and verifies the backup, checks the source again, then commits.

Backup and restore copy to a fresh, private staging tree. The staged inventory and operation database are verified before the authoritative destination is published by directory rename. Unix publication synchronizes relevant directories. A crash before publication leaves an unpublished stage. A retry uses a distinct stage. Once the exact inventory is present, a retry verifies it and returns success. Keep the conflicting workspace if an existing destination differs. Retire it only after determining whether any work ran after the snapshot. There is no automatic replay of work absent from the snapshot.

Version 1 refuses existing external Lore, managed tooling, History, experiment, Action Cache and environment state roots. Run attachments and History paths referenced by the ledger must be present inside the workspace. Version 1 refuses links, reparse points and SQLite sidecars. The implemented snapshot captures file bytes and ordinary Unix mode bits. Operators must use a private local directory with appropriate ACLs and same-account restore. ACLs, ownership metadata, hard-link topology, extended attributes and special file types are unsupported.

The storage contract is based on [existing checkpoint durability](../ru/workflows/recovery.md). Runtime and crash evidence, including which platforms were exercised, is in the [P4.F verification report](../persistence/p4-f-storage-lifecycle-verification.md).

## External storage extension

`plan` and `backup` accept `--include-external` as an explicit offline ownership declaration. Use dedicated, non-overlapping configured roots. The recorded roots may live on different local volumes. An SSH deployment runs these commands on the Host with the same storage environment as the stopped Host. Controller data on a separate machine is outside that Host's snapshot. For old writers and processes outside CMakeWorkflow, stop and verify all participants before giving the offline confirmation.

Version 1 keeps the isolated workspace encoding. Version 2 binds the additional configured root paths and each root's complete inventory to the same approval. File roots such as History and Host identity are copied as files. External directory roots may include Unix relative links whose resolved targets stay within the owning root. A shared parent, a redirected root, a live SQLite sidecar, or a divergent destination causes refusal. Backup files remain independent of retention on the live deployment.

Current CAS writers and collectors, Lore capture, managed installs and receipts, the experiment controller and writable History take a shared lease when opening their respective storage. The workspace writer retains its existing lease. The lifecycle takes the applicable external leases exclusively in ordinal path order and checks the approved inventory while holding them. Operation-ledger evidence and History receipts are validated with their native readers. Source-bound vcpkg operations also verify their retained source, environment binding and installed receipt. Managed environment manifests and controller plans receive their existing identity checks.

The restore checkpoint beside each destination records the approved manifest digest. All checkpoints are durable before the first root is published. Restore stages each root on its destination volume and accepts previously published roots only after matching their approved bytes. The workspace is published last. Its checkpoint continues to block writable admission until ledger, root and evidence checks succeed. Its checkpoint is removed last. Each rename is local to a root. The checkpoint is the recovery mechanism between renames. Retry the same approved restore after a crash. An unrelated checkpoint or changed root requires operator review.

Execution inputs, plans, terminal evidence and replay roots remain retained by their owning catalog. History indexes are derived and do not release authoritative documents. Action Cache eviction removes the action row under its CAS lease, after which GC can reclaim the unreferenced payload. Artifact unpin and document release use their existing namespace operations. Lore payloads, managed installations, controller evidence and History receipts are retained for the life of the owned store. This extension adds no implicit expiry or cross-store deletion.


## Host epoch 11

The approved upgrade from 10 to 11 uses a separate plan from 9→10. The
transition and approval receipt commit with the new SQLite schema. Existing
workflow Document Store descriptors stay unchanged. If epoch 10 still has
authoritative CMake JSON snapshots, the plan cannot be applied. Already
retained process JSON inputs are explicitly marked historical and their
original hashes and bytes remain authoritative. New process admissions use
native input frames under epoch 11. Stopped epoch-11 backup and restore verify
the corresponding native evidence at the original canonical paths.
