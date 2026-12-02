# P5 — indexed corpus payloads

Fresh completed fuzz runs with a final inventory use terminal v8. The existing
canonical inventory document (names and raw SHA-256 digests) binds the unique
payload set retained by the run-local `campaign.native/corpus.cas`. This uses
physical CAS format v3 and a dedicated reference-index schema v2. Ordinary CAS
namespaces remain on reference-index v1. Older collectors reject v2; new ones
include all corpus payload roots. No cross-run deduplication is implied.

Publication copies and verifies each payload, flushes it before publishing the
blob, commits the immutable indexed root as one SQLite transaction, and only
then can the terminal bind the inventory. Interrupted pre-terminal runs are
not re-executed by this change. A repeated root publication must match the
original root exactly. The completed run's `corpus/`, `final-corpus.json`, and
`report.json` are not read authorities. Merge and failed-input triage restore
verified temporary copies outside the CAS; History verifies roots and payload
bytes without materializing them. Crash artifacts outside the corpus still use
their existing digest-bound files.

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

Campaign tests exercise duplicate input payloads, fresh and migrated roots,
projection deletion, byte corruption, missing index rows, and exceptions at
both migration commit boundaries. The production NativeAOT libFuzzer fixture
now deletes the working corpus and runs CAS collection before merge/History.
No epoch promotion, P6 numerical persistence, or shared-store migration is
included. Full compilation and platform/runtime acceptance are required.
