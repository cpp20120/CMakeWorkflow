# P3 — Queue mutation native persistence

Fresh `dagflow mutation run --suite queue` and the existing SDK entry point use
version-one typed queue definitions and results. The definition retains the
compiler, seed, budgets, source directory, the ordered mutation catalog digest,
and the digest of the decoded header text actually used to generate overlays.
The latter is UTF-8 SHA-256 of the string, not an assertion about the exact
original file bytes or the entire source tree. Historical definitions have
neither of these digests; the migration does not reconstruct them from today's
source tree or catalog.

The queue definition and result have distinct codec IDs 13/14. Per-invocation
catalog v8 uses the existing immutable publication and retention rules. Protocol
mutation remains catalog v7; fuzz and historical schedule remain v6. Terminal
v6 keeps `Campaign = mutation` and selects queue-specific readers. Old readers
reject v6. No Host persistence epoch or writer flag changes.

The runner accumulates ordered typed outcomes for the baseline and four variants.
It preserves the existing `PASS`, `TIMEOUT`, `KILLED(assertion)` classification
and CLI exit codes; in particular this cutover does not reinterpret existing
nonzero exits as a newly proven assertion. A compiler failure records the next
variant, observed exit code, timeout and output. A successful result requires all
five outcomes in catalog order. A failed or canceled run can retain an observed
prefix. A run with no observed domain outcomes or compiler failure leaves a
fenced incomplete invocation, not a fabricated completion. Unknown subprocess
outcomes are still not eligible for automatic replay.

The existing native mutation lease, trial journal and terminal publication
protocol are shared rather than forked. Definition publication and journal
admission precede dispatch. Result publication and trial verification precede
terminal replacement. `report.json` retains its existing `compiler`, `seed`,
`cases`, `steps`, and `results` shape. A fresh compile failure before the first
observation now has a native failed terminal and an empty public results map.
History verifies the queue result and definition, trial logs, and the fresh
projection digest without needing the public report. Historical source identity
is retained when importing a migrated terminal.

## Offline migration

The existing commands now support both protocol and queue mutation:

```sh
CMakeWorkflow dagflow mutation storage plan RUN PLAN
CMakeWorkflow dagflow mutation storage apply RUN PLAN SHA256 BACKUP --offline
```

Stop all writers first. The original v2 journal's `suite=queue` chooses the queue
codec; the original report must be exact-digest-bound and match admitted options.
Migration validates the original observation order. It retains the original
terminal identity, trial identity/digest and report digest, and uses the same
immutable publication, backup, approval, fault boundaries and retry checks as
P2. Protocol plans retain their byte format. Historical reports did not record
compiler failure attribution, so migration leaves that field absent rather than
inventing it. Version-one terminals and incomplete runs without a digest-bound
report remain compatibility/refusal paths, not migration input.

## Verification

Focused codec gate: `--queue-mutation-codec-tests` on Campaigns.Tests.
Campaigns.Tests adds publication, repeated invocation, corrupted document refusal,
projection deletion and approved migration across both commit boundaries.
History.Tests adds queue import without a public report. The Cap'n Proto workflow
checks the new generated bindings using its existing official compiler/plugin.
Fixtures exercise persistence with recorded subprocess commands and the production
queue compiler-failure path; real DagFlow mutant executions remain unverified. Strict Release, official schema regeneration, runtime,
platform and NativeAOT acceptance are pending until executed on the actual tree.
