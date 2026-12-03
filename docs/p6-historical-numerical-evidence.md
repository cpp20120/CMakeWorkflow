# P6 historical numerical evidence

## Existing measurement semantics

Historical capture runs timing and perf stat in separate subprocesses, in the
retained global schedule order. Timing stdout for idle-burst reports p50
(`time_us`), p99 and max in microseconds. Other scenarios multiply median,
min and max in milliseconds by 1000 and preserve throughput in million tasks
per second. An unavailable field is absent. Zero remains an observation.

Perf stat uses semicolon-delimited CSV. The archived counts are doubles as
reported by perf, including scaled or fractional counts. The producer
normalizes page-faults:u to page-faults. The optional running value is a
percentage in the producer's units. These observations provide neither raw
integer hardware counts nor evidence of continuous scheduling.

Summary calculates trial medians, min and max of trial medians, IPC,
branch- and cache-miss percentages per trial before aggregation, and the
minimum available counter running percentage (zero when all are absent).
Paired timing changes match the same scenario, workers and trial across
profiles. History checks the saved schedule position and uses schedule,
block, pair, seed and workload identity to place samples and identify recipes.
The current production reader verifies the manifest, summary, ordered
command journal and timing/counter JSONL against the completion authority.

## Native contract

`historicalNumerical.capnp` v1 defines a schedule-bound batch with up to 128
observations in increasing global ordinal order. Each observation is a timing
or an enumerated set of seven perf counters. Numerical fields are Float64
with explicit presence for optional values. A present signed zero and an
absent field have different encodings. Canonical verification rejects
nonfinite values, malformed union/presence combinations and unsupported
versions. Encoding sorts counter identities and rejects duplicates.

The journal's admitted schedule supplies the definition of each ordinal.
A batch binds the schedule's logical document ID and framed blob SHA-256.
Trial, profile, workers, scenario, pair, block, seed, PRNG and
measurement-set identity come from the verified schedule. The batch cannot
supply alternative placement metadata. Each observation additionally carries
the SHA-256 of exact raw timing stdout or perf CSV bytes. The two payload kinds
identify the raw protocol. Attestation of the raw file and journal outcome
belongs at production admission in P7.

## Publication and reads

A run-local `historical.numerical` Document Store uses catalog v10. It retains
a byte-identical copy of the admitted typed schedule once and introduces
codec 17 for numerical batches. Earlier catalogs retain their original
versions. Collectors that understand v10 use the existing Document Store
retention roots. Earlier collectors reject its catalog version.

The store flushes and verifies the immutable batch blob before one SQLite
transaction publishes its descriptor and all ordinal retention references.
The indexed names use fixed-width decimal ordinals. The schedule determines
the only valid kind at an ordinal. A repeat of the same canonical batch is
idempotent. Publication with an overlapping ordinal bound to a different
batch is refused, including regrouping existing rows into a different batch.
Writers may publish sparse batches, or batches in any order, with up to 128
rows per commit.

A point read opens one indexed batch and verifies its frame, schedule and
ordinal references. Streaming enumerates references in fixed-size pages and
loads only batches touched by the current page. Full validation walks all
published references, checks each batch and reports completeness only when
every admitted ordinal is present. During concurrent append an incomplete
stream can omit rows inserted behind its cursor. Completeness is an explicit
check, and no completion marker is written by this store. An interrupted
pre-commit blob has no authoritative references. An interrupted post-commit
batch remains discoverable on reopen.

## Production integration still required in P7

Production capture and History still use the existing completion and JSONL
authority. P7 must bind typed observations to verified raw journal outcomes,
seal the complete set in the production completion protocol, choose its
retention and migration policy, and switch History through a versioned reader
with historical compatibility. Typed JSONL projections are available for
comparison and export. They are outside the native reader's dependency chain.

## Local benchmark

The typed end-to-end harness runs with:

```sh
dotnet run --project tests/CMakeWorkflow.Profiling.Tests -c Release --no-build -- --numerical-benchmark
```

One Linux x64 run used .NET SDK 10.0.404, a four-vCPU quota on Xeon 8573C
and an overlayfs temporary directory. The workload used the historical
global shuffle with equal numbers of timing and counter trials. Native
publication used batches of up to 128 and excluded one-time schedule
admission from its latency and batch-payload count. Native retained bytes
include the mirrored schedule, catalog and CAS files. The JSONL retained
column measures numerical files only.

| Observations | Native batches | JSONL retained bytes | JSONL cumulative rewrite bytes | Native batch payload bytes | Native retained bytes |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 48 | 1 | 24,354 | 303,467 | 10,184 | 58,829 |
| 480 | 4 | 244,010 | 29,398,701 | 100,640 | 263,525 |
| 48,000 | 375 | 24,774,070 | 297,176,755,290 | 10,059,000 | 23,251,133 |

Cumulative rewrite bytes sum exact encoded prefix lengths. The harness
timed all prefix rewrites for 48 and 480 observations. At 48,000 it timed
a full buffered JSONL write plus one final counter-file rewrite (290 ms).
The 297 GB figure is a logical estimate, with no filesystem or device write
amplification measurement. Native batch bytes exclude SQLite journal and
metadata writes. JSONL parsing also excludes the production History
completion checks that the harness does not perform.

| Observations | JSONL one-pass write ms | JSONL all rewrites ms | Native publish ms | JSONL full parse ms | Native verified full read ms | JSONL / native last-ordinal read ms, 20 calls |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 48 | 7.9 | 9.0 | 28.2 | 10.8 | 29.2 | 35.7 / 107.9 |
| 480 | 9.9 | 92.4 | 60.5 | 13.0 | 23.0 | 177.9 / 109.0 |
| 48,000 | 1,514.2 | unmeasured | 5,608.9 | 496.4 | 5,811.0 | 2,893.6 / 223.2 |

At 48,000 observations, managed allocations for one-pass JSONL write and
native publication were 239 and 445 MB. Full parse and full verification
allocated 114 and 215 MB. Twenty point reads allocated 2,443 and 7.94 MB.
Cumulative process peak was 514 MB, including schedule construction and the
benchmark fixtures for both formats. These are single-run observations. Point
lookup benefited from the index at larger sizes, while verification and catalog
overhead were visible in native full reads and small runs.

## Verification

The strict Release solution build passed with zero warnings and errors.
Managed wire and code generation tests and the binary codec suite passed.
The official Cap’n Proto 1.2.0 compiler regenerated the bindings, and the
C++ oracle matched the canonical numerical frame from independently
specified Float64 values. The codec rejected the official v2 fixture.

Storage.Documents, Profiling and History suites passed. Focused numerical
tests covered conflict, missing and corrupt evidence, catalog fencing,
retention, restart and actual child-process termination before and after
the catalog reference commit. NativeAOT Document Store smoke on Linux x64
published, reopened and verified signed zero, range and presence through an
indexed lookup. The profiling fixture reproduced the original JSONL bytes
from raw observations and confirmed that the existing History reader
returned the same workload identities, units and sample placement. A
separate typed fixture verified timing medians and ranges, IPC, cache and
branch miss percentages, counter running percentages and paired changes.

Windows and macOS runtime acceptance and device-level power-loss testing
remain unverified.
