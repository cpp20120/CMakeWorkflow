# Protocol mutation native persistence (P2)

P2 applies to ordinary protocol mutation, not `--suite queue` or weak-memory.
Fresh invocations publish a typed Cap'n Proto definition before committing the
existing ordered command journal and dispatching any subprocess. The definition
retains source path, suite, compiler, seed, numeric budgets, and the SHA-256 of
the exact embedded mutation catalog consumed by the runner. Source files still
follow the existing mutation harness ownership rules; this is not a new source
snapshot protocol.

The mutation runner accumulates baseline and mutant observations in typed
records. It renders its existing report JSON shape as a projection, preserving
observation order, status strings, numeric durations and output. A terminal
result is published in the per-trial Document Store (catalog v7, codecs 11/12)
then bound to definition, trial evidence and the exact report digest by
completion v5. Public reports and completion JSON are not inputs to native
History. Fuzz v4 and historical schedule catalogs remain at v6. The current
reader preserves v1–v4 campaign completion formats; old readers refuse v5.

The result uses the existing bounded Document Store (16 MiB frame plus header);
results exceeding the limit fail closed. No unknown subprocess outcome is
replayed. An invocation without a baseline observation stays incomplete, and a
failed/canceled invocation may retain partial observed results. P2 does not
introduce general campaign resumption, cross-store collection, or epoch changes.

## Historical conversion

Stop all writers and quiesce the selected run. The supported source is a v2
protocol mutation completion with its original report and ordered SQLite journal.
Older v1 completions remain readable but lack admitted options; conversion does
not synthesize them. Queue mutation is not a P2 migration input.

```sh
CMakeWorkflow dagflow mutation storage plan RUN PLAN
CMakeWorkflow dagflow mutation storage apply RUN PLAN SHA256 BACKUP --offline
```

The approval binds the original terminal, report, exact trial journal and logs,
and typed document bytes. Apply rechecks the approved source under the campaign
lease, stages a standalone archive of the original terminal/report/journal/logs,
then publishes the immutable native documents before atomically replacing the
terminal. The original journal is never rewritten. Its digest and trial ID and
the original terminal/report digest preserve History identity. An unknown
historical catalog digest remains absent, rather than being inferred from the
current executable. Retry after commit checks the same approval, backup and
native documents. Pre-commit published documents are retained for exact retry.
The backup is an archival evidence copy; the original journal's path binding
still applies when restoring it.

## Acceptance

```sh
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Campaigns.Tests -c Release --no-build -- --mutation-codec-tests
dotnet run --project tests/CMakeWorkflow.Campaigns.Tests -c Release --no-build
dotnet run --project tests/CMakeWorkflow.History.Tests -c Release --no-build
```

The checked-in binding must match the official compiler request checked by the
existing Cap'n Proto generator gate. The fixture checks codec roundtrip, invalid
outcomes, repeated invocation isolation, corrupt blob rejection, migration
approval and exceptions before/after commit, preserved historical identity, and
History import without report JSON. These are acceptance requirements, not a
record of passing NativeAOT or cross-platform tests. Real protocol mutation on a
DagFlow source tree and process-kill NativeAOT migration remain additional
acceptance requirements.
