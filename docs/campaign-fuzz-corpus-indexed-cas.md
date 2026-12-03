# P5 — indexed corpus payloads

Fresh completed fuzz runs with a final inventory use terminal v8. The existing
canonical inventory document (names and raw SHA-256 digests) binds the unique
payload set retained by the run-local `campaign.native/corpus.cas`. This uses
physical CAS format v3 and a dedicated reference-index schema v2. Ordinary CAS
namespaces remain on reference-index v1. Older collectors reject v2; new ones
include all corpus payload roots. No cross-run deduplication is implied.

Publication copies and verifies each payload, flushes it before publishing the
blob, commits the immutable indexed root as one SQLite transaction, and only
then can the terminal bind the inventory. Terminal publication rechecks the
stored inventory, root and exact payload bytes before writing v8 authority.
Interrupted pre-terminal runs are
not re-executed by this change. A repeated root publication must match the
original root exactly. The completed run's `corpus/`, `final-corpus.json`, and
`report.json` are not read authorities. Merge and failed-input triage restore
verified temporary copies outside the CAS; History verifies roots and payload
bytes without materializing them. Crash artifacts outside the corpus still use
their existing digest-bound files.

Publication, materialization and collection use the same physical namespace
lease. Collection verifies every retained corpus payload before sweeping, even
when optional verification of ordinary artifact payloads is off. An index
version that disagrees with the corpus tables, a missing or inconsistent root,
or invalid retained bytes stops collection before it removes anything. Once a
valid root exists, collection can reclaim orphan blobs and abandoned staging
directories. An interrupted namespace with no committed root refuses
collection until publication establishes the root.

Offline v4 cutover:

```
CMakeWorkflow dagflow fuzz corpus-storage plan RUN PLAN
CMakeWorkflow dagflow fuzz corpus-storage apply RUN PLAN SHA256 BACKUP_FILE --offline
```

Stop all writers before applying. PLAN and BACKUP_FILE must be outside RUN.
The plan binds the exact old terminal and run path. BACKUP_FILE contains the
original terminal bytes, not a second copy of the corpus. The old payloads are
never deleted by migration; retain them until the cutover is verified. For a
v1–v3 digest-bound archive first run the existing `fuzz storage` migration.
Unbound legacy records remain compatibility readers. Existing v4 terminal,
result, inventory, and trial identities are preserved in the v8 binding;
History source identity remains stable. Reapplying the approved plan after
commit verifies the retained CAS without requiring the old corpus directory.
The next History import refreshes the terminal artifact hash for the v8 frame
while keeping the original source identity.

Campaign tests cover deduplication, conflicting roots, missing payloads at
terminal publication, detached temporary copies and cancellation cleanup.
The offline migration fixture checks the original terminal backup, result and
inventory bindings, trial journal identity and stale approval rejection.
The in-process suite injects exceptions at both migration boundaries. The
Linux CLI suite also kills the subprocess at each boundary, reopens the run,
reapplies the approved plan after corpus deletion, and verifies that History
keeps the previous source identity.

The Linux CLI fixture runs real libFuzzer and replays a deliberately failed
input using retained CAS bytes after deleting the working corpus and JSON
projections. It also exercises the production collector with orphan and staged
data, concurrent materialization, missing index rows, a mismatched index
version and same-length payload substitution.

## Acceptance results

On Linux x64 with .NET SDK 10.0.404, the strict Release solution build
(`TreatWarningsAsErrors=true`) and the Campaigns, History and Storage.Documents
suites passed. The NativeAOT CLI fixture passed with Clang 19 and real
libFuzzer. It used the separate recovery build for actual subprocess
termination at `fuzz-corpus-migration-before-commit` and
`fuzz-corpus-migration-after-commit`. After each restart, the fixture checked
the terminal authority and repeated apply with the approved plan. The
pre-v8 collector's version-1 fence was checked in source.
The NativeAOT workflow archive fixture also passed collection and receipt
import for ordinary CAS namespaces. The binary Action Cache fixture passed
with `CMAKE_GENERATOR=Ninja`, including legacy reuse, shared roots and
refusal of corrupt or missing blobs.

Windows and macOS runtime acceptance and power-loss testing remain unverified.
