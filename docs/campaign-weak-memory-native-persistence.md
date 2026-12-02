# P4 — Weak-memory native persistence

Fresh weak-memory admission persists the selected ordered Relacy check plan and
options before dispatch; the runner uses the generated variant snapshot. Result
records retain source digests as observed, compiler version, Relacy revision,
expected and observed checker status, optional counters/configuration, exit code,
timeout, output, build failure and infrastructure error. Version-one definition
implicitly fixes the existing per-check search policy and depth limit of 200.
Successful results require the complete admitted check plan; failed and canceled
results can retain a prefix. A result does not assert a hermetic source snapshot:
compiler input files and adapter artifacts are still external files. No uncertain
subprocess is automatically replayed.

The shared mutation lifecycle uses a separate catalog v9, codecs 15/16, terminal
v7 (campaign remains `weak-memory`). The legacy report is a JSON projection with
its existing fields and ordering. The original report digest is retained during
migration, even when re-rendering uses different formatting. History verifies
native document bindings and trial evidence and needs no report file.

Offline migration:

```sh
CMakeWorkflow dagflow weak-memory storage plan RUN PLAN
CMakeWorkflow dagflow weak-memory storage apply RUN PLAN SHA256 BACKUP --offline
```

Stop all writers. The existing migration infrastructure validates the original
v2 terminal, exact report digest, original journal and logs, approved plan and
backup. It publishes immutable documents before replacing completion. Retains
trial identity, original terminal and report digests; no reconstruction of the
old selected plan or unavailable timeout flags. Version-one and incomplete
unbound archives remain compatibility/refusal paths.

`--weak-memory-codec-tests` exercises codecs and admission prefix validation.
Campaigns.Tests adds corruption rejection, publication, repeated invocation and
both migration commit boundaries. History.Tests imports without public JSON.
Official binding regeneration is wired into the existing Cap'n Proto workflow.
Real Relacy runs, strict compilation, NativeAOT and platform acceptance remain
pending until run against the actual tree. P5–P8 and Host epochs are unchanged.
