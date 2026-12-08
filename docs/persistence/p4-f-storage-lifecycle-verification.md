# P4.F storage lifecycle verification

Baseline `382520215121862d65ff5466a8ddfaa220d36a03`. The results below record earlier isolated and multi-store verification. P4.F acceptance remains open. The [current compatibility and acceptance matrix](p4-g-native-cutover-verification.md#current-status-and-remaining-work) includes backup/restore eligibility for epochs 9–13 and the adjacent upgrades through epoch 13.

## Initial isolated-workspace acceptance status

| Gate | Implemented | Outstanding |
| --- | --- | --- |
| F.1 retention and GC | Execution input, plan, report, preparation and replay references use the existing catalog. Collection checks retained document bytes, artifact manifests and action reference metadata under the CAS lease. A dangling catalog reference stops all pruning. Backup also verifies pinned artifact and action payloads in the configured local cache. Backup retention is independent of live CAS. | Coordinated lifecycle across independently managed Lore, tooling, controller and History stores. Explicit release policy for terminal or replay roots across stores. |
| F.2 workspace upgrade | Approved epoch 9 → 10 upgrade with a bound original inventory, pre-upgrade backup, exclusive ledger/collector lease, externally stopped historical writers, transactional selection migration, and a durable approval receipt. | Mixed-deployment upgrade verification beyond the supported isolated topology. Legacy and epochs 2–8 remain readable via their original contracts. |
| F.3 backup and restore | Versioned canonical manifest, exact file digest and inventory checks, staged all-at-once publication, same canonical path and runtime platform, and terminal-only restore with no intervening external effects. External independently configured roots are discovered and refused when present. | Snapshot coordination across supported remote deployment roots, verifiable external tooling/Lore evidence, and retained cross-store History provenance. |
| F.4 failure verification | Separate fault CLI exposes backup and restore publication edges and SQLite upgrade commit edges. Test suite covers process termination, controlled I/O exceptions, competing writers/collectors, corrupted payload, bad approval and stale plan. | Platform-specific synchronization failure and power-loss testing on deployment hardware. Broader retention and publication failure matrix across stores remains open. |
| F.5 platform and SSH | The existing CI matrix runs the new offline lifecycle suite with production NativeAOT and the separate managed fault CLI. | Windows x64/NTFS and macOS ARM64/APFS results require runners. The existing SSH execution regression and the deployment lifecycle acceptance are separate. |
| F.6 integrated acceptance | Local historical-executable scenario exercises upgrade, fencing, exact replay, GC, backup, restore and public JSON export. | Full historical → managed toolchain/vcpkg → real SSH → Host crash/reconcile → History/artifact/GC → restore scenario remains open. |

The storage ownership, approval and transaction boundaries are documented with the operator sequence and rollback through a verified compatible backup. [ADR 0018](../adr/0018-offline-deployment-lifecycle.md) · [Recovery instructions](../ru/workflows/recovery.md#остановка-deployment-upgrade-и-восстановление-backup)

## Upgrade compatibility

| Source layout | Inspect | Backup and restore | Upgrade |
| --- | --- | --- | --- |
| Legacy or native epochs 2–8 | Existing read paths | Refused by the new lifecycle | Refused |
| Native epoch 9, isolated, terminal-only | Supported | Same path and root map | Approved epoch 9 → 10 |
| Native epoch 10, isolated, terminal-only | Supported | Same path and root map | Verify matching receipt on exact retry |
| Active, ambiguous, redirected or independently configured existing external roots | Path/format observations only | Refused | Refused |

External quiescence is required for writers that predate the lease and for sibling stores. The supported snapshot contains a single workspace file tree, with a limit of 16,384 inventory entries. It includes only regular files and directories, rejects SQLite sidecars, and preserves file bytes and Unix permission bits. Filesystem locks, ordinary restart and atomic directory publication are distinct from power-loss guarantees. The restore confirmation requires the operator to establish that no externally observable operation completed after the backup was captured.

## Reproduction

Run from the repository root. The final test argument optionally places deployment state on a specific local filesystem. Without an archived epoch-9 executable the suite runs the current epoch-10 backup and restore path.

```sh
dotnet build CMakeWorkflow.slnx -c Release -warnaserror -m:4 --no-restore
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 -warnaserror -m:3 \
  --artifacts-path /tmp/cmwf-p4f/native-build -o /tmp/cmwf-p4f/native-verified
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -p:PublishAot=false \
  -p:RecoveryFaultInjection=true --artifacts-path /tmp/cmwf-p4f/fault-build \
  -o /tmp/cmwf-p4f/fault-verified -warnaserror -m:3
dotnet tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/CMakeWorkflow.Host.Tests.dll \
  --deployment-lifecycle-tests /tmp/cmwf-p4f/native-verified/CMakeWorkflow /tmp/cmwf-p4f/fault-verified/CMakeWorkflow \
  /tmp/cmwf-p4f/epoch9/CMakeWorkflow
```

The archived Linux x64 epoch-9 executable was retained during P4.E. Its SHA-256 is `d2b24b6a7184f9697a23ed7986bb3053694747da0665bf14253162506bd341b7`. [P4.E archive provenance](p4-e-native-persistence-verification.md) The final ext4 and tmpfs reruns used the managed historical CLI rebuilt from commit `7264d5e12f87bcece353b179ca8d98a72e4ef9fe` in a separate `git archive` tree, with SHA-256 `14f4c9a16b7eeb93042074617b775386139a4b72e8c90e31a14fcdbc67a90cf2`. Its writer selects epoch 9.

## Verification results

The final Release solution build had zero warnings and errors. The final Linux x64 NativeAOT CLI SHA-256 is `791abb9e9e2a74613aa71d37b8ae34900dc74280749ac30e7d5ec140b51c942d`. The final NativeAOT executable passed the offline lifecycle on ext4 and tmpfs, the real tmpfs ENOSPC check and the staged-file `fsync` EIO check.

Official Cap’n Proto 1.2.0 generated the request for `deploymentLifecycle.capnp`. The managed compiler’s `--check` accepted the checked-in binding. The official CLI decoded the current managed CLI’s backup manifest, independently re-encoded it and matched its canonical segment byte for byte. The Document Store suite also ran the existing C++ oracle against stored production workflow frames.

Managed Host and CLI integration passed on Linux. Document Store, History, Tooling, SDK Contracts, pipeline planner, pipeline persistence and child coordinator passed. The Qt and Vulkan SDK ecosystem fixtures passed. Linux x64 NativeAOT passed all nine operation kinds, native preparation, terminal report, History, scripting recovery, Action Cache import and the workflow/fencing matrix with archived executables. The separately compiled process fault suite passed native and legacy process recovery.

The offline lifecycle was exercised with the archived epoch-9 binary on ext4 and tmpfs. The ext4 run initially exposed an inactive SQLite journal after process termination. The recovery path now asks SQLite to reconcile the journal and removes a remaining inactive journal only after verifying that the database exactly matches the approved pre-upgrade bytes. Both filesystem reruns passed. The restored Action Cache returned the original payload. Exact execution replay preserved operation ID and dispatched once. A subsequent distinct request ran successfully.

The real SSH.NET handshake, private workflow, binary recovery, source artifact and native-preparation transport tests passed against Docker OpenSSH. Initially the fault publish lacked the matching Lore native library. The source artifact and native preparation cases passed after copying that library from the production publish to the fault directory. Managed Clang/vcpkg Git execution then passed with the native controller and transport matrix. It reconciled operation `64bffb9930ed4b42971a56c5cea9bb1c` and verified receipt `1068d39f65690d6c878d685f137b9ff9079f4ea3fc016759ea3f8b337823a313`. This is SSH execution acceptance. The single combined run with deployment upgrade and restore remains open.

Linux uses tmpfs at `/tmp` and ext4 at the repository. A separate 4 MiB tmpfs mounted in a private user and mount namespace returned kernel ENOSPC during backup. A 3 MiB temporary reservation left insufficient space to copy a 2 MiB source file. The command returned an error and the backup directory remained absent. Removing the reservation and retrying the same backup produced a snapshot that verified. Windows, macOS and a power-loss test system are unavailable on this workstation.

The Host test runner was invoked with `--binary-operation-kinds-tests`, `--native-preparation-tests`, `--native-report-tests`, `--native-profile-history-tests`, `--import-action-cache-tests`, `--binary-workflow-wire-tests` and `--native-script-recovery-tests`. The process fault runner used `--native-process-tests` with the official compiler and `processEvidence.capnp`, then `--process-recovery-tests`. The SDK fixtures ran through `tests/infrastructure/sdk-ecosystem/run-tests.sh` for `qt` and `graphics`. For the live SSH test, the pinned OpenSSH container was configured with the existing `CMWF_SSHNET_*` settings, including `CMWF_SSHNET_NATIVE_CONTROLLER=1` and `CMWF_SSHNET_TRANSPORT_MATRIX=1`, and the Host test runner invoked with `--sshnet-live-lifecycle-tests binary-experiment`.

## Failure boundaries

| Boundary | Fault test or check |
| --- | --- |
| Retained document reference validation | Insert a dangling retention row with SQLite foreign keys disabled. GC must refuse before pruning an unrelated orphan; after the row is repaired, GC can remove the orphan. |
| Backup staging before publication | Kill the fault CLI after it has written the verified staging tree. Competing backup and Host writer refuse. Retry publishes once under the released lease. |
| Backup before publication, controlled write error | Fault CLI returns an I/O error with no published backup. Production CLI ignores the fault environment variables. |
| Backup verification | Reject an external root, an incorrect approval digest and a payload mutation of unchanged length. |
| Upgrade before commit | Refuse stale plan. Roll back an injected I/O failure. Terminate the CLI with the SQLite transaction open and recover the original or durably committed state using the same approved plan. |
| Upgrade after commit | Error after commit, then verify the persisted approval after restart. The epoch-9 writer refuses the epoch-10 ledger. Exact execution replay preserves operation identity and the effect occurs once. |
| Restore staging or lost response | Reject installation over divergent state. A before-publication fault keeps the original path vacant. An after-publication fault is reconciled by verifying the original path against the approved inventory. |
| Staging file synchronization | `strace -f -yy -e trace=fsync -e inject=fsync:error=EIO:when=1` injected EIO into the staged ledger file flush. The command reported an error, left the backup unpublished and verified successfully on retry. |
| Filesystem capacity | Kernel ENOSPC on a private, size-limited tmpfs. Verify refusal and successful retry after releasing space. |
| Actual power loss and device failure | Unverified. A capacity limit, injected system-call error and process termination exercise distinct boundaries. |


## Multi-store follow-up

| Gate | Result in this increment | Remaining scope |
| --- | --- | --- |
| F.1 | Namespace leases fence current CAS access, Lore capture, managed installation and receipt writes, controller pipeline writes and writable History. Existing catalogs retain execution and replay evidence. Explicit Action Cache release was interrupted and retried before collection. | Separate-machine controller storage requires its own approved snapshot coordination. Lifetime retention applies to Lore, tooling and controller evidence. |
| F.2 | A historical epoch-9 CLI created the source workspace. Native upgrade accepted the approved version-2 inventory. An external root change invalidated the plan. Transaction interruption, recovery and old-writer refusal passed. | Legacy layouts and epochs 2–8 keep their existing behavior. |
| F.3 | NativeAOT staged external directory and file roots and restored at the original paths. Held roots and a pending workspace marker block writes. Post-restore verification includes operation evidence, indexed History provenance, bound Lore, vcpkg receipts, environment locks and native controller evidence where these are part of the captured deployment. | Overlapping or redirected configured roots and controller data on an unmounted separate machine are outside the implemented snapshot. |
| F.4 | Verified interrupted external staging, interrupted restore after one root, an interrupted activation, stale external inventory, corrupt CAS bytes, competing writer/GC and lost response. Repeated real tmpfs ENOSPC and injected file-sync EIO. | Storage-device failure and power-loss verification require a dedicated system. |
| F.5 | Strict Release and Linux x64 NativeAOT passed. The SSH.NET test used Docker OpenSSH with pinned host keys. Windows and macOS CI configuration is preserved. | NTFS and APFS runtime runs await runners. |
| F.6 | Integrated real SSH run upgraded a deployment created by the historical writer, provisioned managed Clang and approved vcpkg, ran the source-bound Git workflow, recovered after Host termination, indexed History, and restored workspace, Lore and tooling. Exact historical replay and subsequent distinct process admission passed. | Controller persistence on physically separate machines without storage available to the offline operator remains outside this protocol. |

Linux artifacts and checks used `--deployment-lifecycle-tests` against the production NativeAOT CLI, a separate fault publish and the historical CLI rebuilt from `7264d5e12f87bcece353b179ca8d98a72e4ef9fe`. State was exercised on ext4 and tmpfs. Release build had zero warnings and errors. Document Store, Action Cache, History, pipeline persistence, Tooling, Host RPC, native report and native preparation tests passed. Cap’n Proto 1.2.0 regenerated the bindings and independently re-encoded the version-2 manifest to identical canonical bytes. Native CLI SHA-256 `ade4d54a37627a93e2545fe17302efa21bdca88941245d8166c08f4f63ece59f`.

The Host-side SSH experiment recovered operation `223c205b22fa49eb9cf9f7317a24679d` and verified receipt `31ccef59efd21565d4b26fd77ef94c0358a54f6d438249542c5c818df3bd8815`. The SSH harness exposes `CMWF_SSHNET_DEPLOYMENT_EPOCH9` for the remote historical executable. The managed tool seed is optional via `CMWF_SSHNET_DEPLOYMENT_TOOL_SEED`. A shared controller volume can be supplied at the same path on the controller and Host through `CMWF_SSHNET_SHARED_DEPLOYMENT_ROOT`. Use the same account identity for both fixture processes. The writable controller store is then included as an independently captured root.
