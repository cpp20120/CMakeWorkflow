# P0/P1 continuation: correctness and production measurement

This guide covers the P1 qualification harness and its relationship to the [resource baseline](resource-baseline.md).

## Correctness changes

A workflow can commit its terminal ledger row and subsequently throw before the coordinator's normal-return path. Schedule the admitted History intent in the workflow executor's `finally` path, including resume. Repeating an exact terminal request also activates pending History; no new execution or terminal state is synthesized. The History indexer's ledger checks and per-operation lease continue to gate indexing. Unfinalized operations are ineligible.

Required digest-bound native output, snapshot and trace files must still exist when enumerating the terminal artifact catalog. Optional logs and legacy catalog behavior are unchanged. During terminal verification, compare size and last-write metadata on the same no-follow handle before and after SHA-256, in addition to the digest itself. These observations are not a filesystem snapshot or a guarantee against undetectable external modifications. A post-finalization file change refuses current artifact discovery without rewriting the historical terminal outcome.

Added regression coverage: failure injected at `after-terminal-commit` with an enabled History intent (same Host, no reconnect, one external effect); and missing/corrupted source-bound output after successful finalization. Existing 511/512/513 candidate and native report recovery coverage remains required.

## Build and smoke

Run from the checkout root on Linux, using an existing scratch directory on the intended filesystem. Example:

```bash
mkdir -p "$HOME/cmw-scratch"
findmnt -T "$HOME/cmw-scratch" -o SOURCE,FSTYPE,TARGET

dotnet build tests/CMakeWorkflow.Host.Tests -c Release -warnaserror
dotnet build benchmarks/CMakeWorkflow.Performance -c Release -warnaserror
dotnet publish src/CMakeWorkflow -c Release -r linux-x64 -warnaserror -o out/p1-bin/native

TESTS=tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/CMakeWorkflow.Host.Tests.dll
BENCH=benchmarks/CMakeWorkflow.Performance/bin/Release/net10.0/CMakeWorkflow.Performance.dll
NATIVE="$PWD/out/p1-bin/native/CMakeWorkflow"
SCRATCH="$HOME/cmw-scratch"
OUT="$PWD/out/p1-$(git rev-parse --short HEAD)"

dotnet "$TESTS" --host-resource-tests
dotnet "$TESTS" --host-status-tests
dotnet "$TESTS" --durable-artifact-verification-tests
dotnet "$TESTS" --source-binding-tests
dotnet "$BENCH" --self-test
dotnet "$BENCH" --p1 smoke "$NATIVE" "$SCRATCH" "$OUT/smoke"
```

Run the native report fault-injection suite with the normal and separately built fault CLI, capnp compiler and schema as in the repository's existing native-report CI job. The new post-commit History test is included in `--native-report-tests`. Run `--durable-artifact-scaling "$NATIVE" 1024` and `4096` independently. Do not treat successful compilation as proof of these runtime properties.

## P1 qualification cells

```bash
dotnet "$BENCH" --p1 durable "$NATIVE" "$SCRATCH" "$OUT/durable"
dotnet "$BENCH" --p1 rpc     "$NATIVE" "$SCRATCH" "$OUT/rpc"
dotnet "$BENCH" --p1 storage "$NATIVE" "$SCRATCH" "$OUT/storage"
```

`--p1 all` selects all three sections. Each cell has its own one-hour bound and output directory. Ctrl-C stops the current campaign. `plan.json`, `progress.json`, per-cell provenance and raw `results.json` identify completed cells. Use new output directories when repeating. Ordinary `--mode host` and `--mode storage` runs accept `--scratch` for an existing directory or `--scratch-root` to create the directory if needed. The runner deletes the generated per-iteration directories after each run. Local Unix sockets use unique short private directories independently of the selected scratch filesystem. Windows uses a named pipe.

Durable cells: independent inspect DAGs, jobs=4, 1/16/64/256/1024/4096 nodes, three measured rounds and one warmup, with the original warm application policy. The report retains individual admission, SDK terminal observation (including admission), report RPC, History wait/query, status, event replay, runner and node-window timings. Lifecycle measurements include setup and cleanup, not only execution.

RPC cells: 1/4/8/16 clients, jobs=1, 128 measured operations to populate the workspace and measure the mixed lifecycle. Subsequently measure 128 requests per reader per status/report/History RPC, first on the quiescent execution Host and then alongside a separate bounded writer client. Record raw samples, nearest-rank p50/p95/p99/max, throughput, before/after process resources, writer-task activity at wave boundaries and completed writer operations. An active writer task is not proof every individual request overlapped a SQLite write; if the writer finishes early, do not label that wave as continuously contended. The writer is an additional connection, not included in the reader count. Its workload includes admission, execution, terminal publication, History indexing and SDK observation. These are endpoint distributions, not lock-wait or thread-pool measurements. The original 1,000-operation soak remains a distinct reference.

Storage cells: 1/16/64/256/1024/4096 nodes, five measured rounds and one warmup, Document Store, CAS/Action Cache and SQLite microbenchmarks. SQLite synthetic commits explicitly verify WAL and synchronous=FULL. Production ledger journal mode is separately recorded; the production durability policy is not changed. Record the chosen scratch root, mount source/type, retained logical file sizes, Linux process `wchar`/`rchar` (syscall byte counts, including non-storage IO) and `write_bytes`/`read_bytes` (kernel-accounted storage IO, not physical-device write amplification). Unavailable counters remain null. For an NVMe/ext4 comparison, repeat with the same options and a different existing scratch directory on tmpfs, and verify both mount sources. Do not confuse retained file sizes with bytes written. The incremental checkpoint BenchmarkDotNet fixture is unchanged; run it separately with `TMPDIR` pointing at the desired filesystem.

```bash
TMPDIR="$SCRATCH" dotnet "$BENCH" --bdn --filter '*IncrementalCheckpointBenchmarks*'
```

## P1.1 diagnostic attribution

Collect these separately from the normal performance qualification so diagnostic console logging does not distort the primary results:

```bash
CMAKEWORKFLOW_HOST_LOG_LEVEL=Debug CMAKEWORKFLOW_HOST_LOG_FORMAT=json \
  dotnet "$BENCH" --mode host --host-mode nativeaot --host "$NATIVE" \
    --nodes 256 --jobs 4 --operations 1 --iterations 1 --warmup 0 \
    --scratch "$SCRATCH" --output "$OUT/diagnostic-256"
```

Host stderr logs contain event 1108 with operation ID and elapsed phase time: workspace/ledger setup, binary admission, resource reservation to executor, executor validation, verified manifest and planning, toolchain resolution, dispatch authorization, runner, terminal publication and History indexing attempt. Event 1205 reports aggregate checkpoint and event publication timings and counts, separately, for completed runner returns; operation identity is available in the Host log scope. The sums are not additive with the outer runner interval. These are coarse phase timings, not an attribution of every filesystem access or lock. Failed phases may not emit a completed-phase event. The normal log level filters the new debug events. Retain the original `--baseline real` command for fresh CLI/direct-command before/after measurements using both framework-dependent and NativeAOT binaries.

## Qualification evidence

Keep strict Release and NativeAOT build results, cancellation and recovery checks, and raw measurements alongside any before/after comparison. Measuring fixed overhead inside a fresh CLI, individual plan and report phases, request queueing, or SQLite lock waits requires separate instrumentation.
