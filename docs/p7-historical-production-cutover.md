# P7 historical production cutover

## P7.1 authority contracts

P7.1 adds an explicit native authority API to the P6 numerical store.
P7.2 uses this API for single-seed production capture. A native run admits
the existing typed schedule, opens
`HistoricalNumericalStore.OpenAuthorityAsync`, and publishes its native
admission before appending batches.

| Catalog v11 reference | Codec and schema | Bound evidence |
| --- | --- | --- |
| `schedule` | Historical schedule 9/v1 | Exact schedule document already admitted by the command journal, including source identity, order, seed, CPUs, trials, jobs and timeout. |
| `admission` | Historical authority 19/v1 | Schedule document and blob, public schedule hash, measurement-set hash, source snapshot files and digests, original source identity, UTC start, journal version and capture configuration. |
| `numerical/00000` and following | P6 numerical batch 17/v1 | Global ordinals, timing or counter values, and original raw observation digests. |
| `measurement-seal` | Historical seal 18/v1 | Exact schedule and measurement-set identity, verified journal identity, complete batch descriptors and one batch index per expected ordinal. |
| `result` | Historical authority 20/v1 | Admission and seal references, observed CPU, compiler and perf provenance, executable digests, sampling periods and diagnostic report settings. |
| `completion` | Historical authority 21/v1 | Admission, schedule, seal and result references, verified journal and measurement-set identity, observation count, UTC finish and successful terminal status. |

Every document dependency names both its logical document ID and framed blob
digest. The catalog verifies schema and canonical identities. Analytical rows
remain derivable from sealed numerical evidence. Source identity retains the
original ordered source-file digest preimage. Its construction in memory does
not require a persisted JSON manifest.

Catalog v11 is an explicit fresh-store contract. Catalog v10 still supports
the P6 API, and v10 and v11 reject cross-opening. The store verifies and mirrors
the exact admitted schedule during bootstrap. The corresponding SQLite
command journal moves from schema 1 to 2 only when it has an admitted schedule
and no dispatched commands. The schema check rejects older journal clients
even if a JSON projection exists. Populated legacy journals and legacy
authority require a future explicit migration. The existing document-aware
collector recognizes catalog v11 and retains the schedule, every committed
batch, and each authority document via its catalog references.

## Publication and recovery

The existing Document Store lease serializes append, seal, result and
completion publication. Sealing holds that lease through the completeness
check and catalog commit. It walks the ordinal index in order and verifies
each distinct batch once. Every ordinal must appear exactly once in the
referenced batch, and every observation must point back to that batch.
Batch descriptors are ordered by their first ordinal, which supports
sparse batches without changing their grouping. Identical append and seal
retries return the original descriptors. New or regrouped observations are
rejected after sealing, and anonymous reference APIs cannot rewrite v11
authority references.

The seal checks the typed command journal in one ordered snapshot. All
outcomes must be committed and successful. For scheduled measurements, the
label, order, exact argument vector, working directory, environment, timeout
and output declaration must match the admitted schedule. The verifier hashes
retained logs and declared files. It parses timing stdout or counter CSV
from the same verified bytes and compares Float64 bits and optional-field
presence with the batch. The journal identity hashes a versioned,
length-delimited sequence of verified entry digests and schedule identities.

A SQLite transaction freezes the verified journal before the seal reference
can commit. A process stopped between these commits can retry the seal against
the same frozen journal. A staged blob has no standing until its immutable
catalog reference commits. Once the seal exists, identical retries verify
the retained file and do not restore a missing or corrupted blob. Result
publication checks the seal and observation provenance, executable references
and sampling command evidence. Completion verification checks the admission,
source snapshot, result, schedule, frozen journal and sealed batches before
committing the terminal reference. Reopening verifies the same dependencies.

## P7.1 verification

Linux x64 passed the strict Release solution build and the Binary.Capnp,
Storage.Documents, Profiling, History, managed wire and code generation
suites. Cap’n Proto 1.2.0 generated both bindings. The official CLI matched
independently specified canonical seal, admission, result and completion
frames, and the managed codecs rejected the official fixtures with unsupported
versions.

The Profiling authority fixture exercises an append racing a seal, identical
and conflicting retries, reopen, collection, unsupported catalogs, and
substituted or missing references. It checks a wrong scheduled command,
tampered retained output, and a typed signed zero changed to positive zero.
It terminates actual child processes immediately before and after the
authoritative seal commit and again before and after the completion commit.
Reopening verifies the previously committed state and the journal freeze.
The same fixture passed as a Linux x64 NativeAOT executable with warnings
treated as errors. These are process-termination tests using retained fixture
evidence. Production perf hardware and device power-loss behavior are outside
this verification.

Run the fixture independently after a Release build:

```sh
dotnet run -c Release --no-build --project tests/CMakeWorkflow.Profiling.Tests -- --historical-authority-tests
```

## P7.2 production capture

Fresh single-seed capture commits catalog v11 admission and opens the v2
journal before the perf permission probe or any capture command. The source
snapshot and schedule fix the profiling configuration, seed, PRNG, affinity
and command order. Build outcomes bind the executable files by digest.
Measurement intents retain that digest before launching the benchmark. The
result retains the verified CPU, compiler and perf observations, both sets of
built executables, sampled periods and report metadata.

The dispatcher verifies the saved journal once on reopen. Each new intent and
outcome uses the existing SQLite transaction and an indexed tail check under
the run lease. Replayed commands must match the next saved intent and pass
the retained output hash checks. Timing uses the exact stdout bytes and perf
stat uses the exact declared CSV bytes. The capture appends at most 128
pending observations per transaction. An interruption can leave committed
commands with unpublished observations. Resume reconstructs those rows from
verified outputs and compares existing ordinals without reassigning them to
different batches.

Production derives the existing summary and sampling periods from the typed
measurement stream. After the final required capture and report commands, it
seals the measurement set, publishes typed result evidence, and commits
native completion. A killed process may leave a seal without completion, and
the restarted capture can verify the frozen journal and finish publication.
Missing or uncertain outcomes stop resume before launch. A run interrupted
before admission publication has no executable authority and requires a fresh
directory. General reconciliation of uncertain effects remains P8.

The single-seed runner writes manifest, schedule, command, summary and
numerical JSON projections only after native completion. The existing
renderer consumes the manifest and summary projections and the derived
flamegraph inputs. A native capture resume can verify completion and
regenerate the metadata and measurement projections. It retains the original
perf data and raw counter CSV alongside the journal-bound logs. It produces no
legacy completion file and rejects one alongside native authority.

## P7.2 verification

The strict Release solution build passed with zero warnings and errors.
Storage.Documents passed with the official C++ oracle. Profiling passed its
schedule, numerical evidence, historical authority and production capture
tests. The existing History regression suite passed.

The focused production fixture completed with 144 observations across three
timing and three counter trials, two profiles, two worker counts and six
scenarios. It checked the 128-row publication boundary, raw SHA-256, signed
zero, fractional counters, missing running percentages and expected
analytical values. The managed suite also compares native and legacy
summaries for the same deterministic measurements.

The fixture terminated real child processes after a measurement intent
commit, after a successful measurement outcome commit, after batch
publication, and after sealing. It verified that the unresolved intent was
not dispatched on reopen, the committed outcome was reconstructed from raw
bytes, and the sealed run could finish terminal publication. Native capture
reopened and regenerated projections after deleting the JSON and JSONL
files. The fixture passed as a strict Linux x64 NativeAOT publish.

Real perf stat returned all seven requested hardware counters. The kernel
denied the DWARF perf recording probe with `perf_event_paranoid=2`, so
end-to-end production acceptance used deterministic profiler outputs.
The interruptions exercise process termination.

## P7.3 integration

History still imports completion versions 1–3. It needs native catalog
discovery, an explicit import marker, verification of all native dependencies,
and typed numerical import with preserved History identities. The standalone
renderer needs verified native admission and result inputs and derivation of
report artifacts from retained command evidence. The existing multi-seed
parent still uses `experiments.json` and legacy children for its source and
resume protocol. P7.3 must switch the children to native admission and teach
the parent to resolve and validate them directly. Approved offline migration
must preserve the original History identity. P7.4 owns integrated performance,
hardware profiling and cross-platform runtime acceptance.
