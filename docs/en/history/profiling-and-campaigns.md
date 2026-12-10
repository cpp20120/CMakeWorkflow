# Profiling, replay and DagFlow campaigns

**[English](profiling-and-campaigns.md) · [Русский](../../ru/history/profiling-and-campaigns.md) · [Index](../README.md)**

Profiling is an **explicit workflow around an existing CMake target**. CMakeWorkflow builds targets, gathers separate
uninstrumented timing samples and instrumented captures, and retains artifacts for later analysis. Naming a variant `o3`
or `lto` does **not** enable those compiler flags; CMake and your project control the build.

## Profile variants and captures

```sh
CMakeWorkflow profile run --variant normal=out/normal --variant lto=out/lto \
  --target bench --config Release --repeats 10 --backend auto \
  --mode diagnostic --results-dir out/profiles -- --case chain-4
```

`bench` and its arguments are examples: the executable must exist as a target in both configured trees. Use
`--build-dir` for one tree or repeat `--variant NAME=BUILD_DIR` for comparisons; variant names start with a lowercase
letter and contain lowercase letters, digits and `_`. Each variant must have a distinct name and build directory.
`--preset` can configure a single tree but is ambiguous with multiple variants and is rejected there. Use `--source-dir`
and `--preset` when explicit configure is required.

Main options include `--target`, `--config`, `--backend`, `--mode`, `--repeats` (**1–100**), `--timeout-seconds`
(positive, at most **86,400**), `--results-dir`; arguments after `--` are for the executable. Repetition order
alternates variants, reducing—but not eliminating—order bias. The special `--campaign main-o3-lto` accepts
`--o3-build-dir` and `--lto-build-dir` and defaults to `dagflow_stress_bench`.

## Backends and modes

| OS      | Backend       | Backend-supported capture modes   |
|---------|---------------|-----------------------------------|
| Linux   | `perf`        | `cpu`, `scheduler`, `counters`    |
| Windows | `etw`         | `cpu`, `scheduler`, `counters`    |
| macOS   | `instruments` | `cpu`, `scheduler`, `allocations` |

`--backend auto` selects a host-specific backend. **High-level `profile run` modes are not identical to backend
capabilities**: its parser supports `cpu`, `scheduler`, `counters`, `diagnostic`; the presence of `allocations` in
Instruments does not imply `profile run --mode allocations` works. `profile` nodes inside manifests pass mode through
`options`, validated by the chosen backend. On Linux, higher-level profiling may schedule an additional perf counter
pass when mode is not `counters`.

An installed `perf`, WPR or `xctrace` is not proof that the OS grants necessary privileges, that events can be
collected, or that a capture can be analyzed. In particular, successful `perf stat` does not establish working
`perf record` or scheduler events. A failed capture stays failed even if some partial output could be imported into
History. Cross-backend measurements must not be treated as equivalent without an explicit comparable method.

## Windows PMC overflow counters

Run from an elevated PowerShell with Windows Performance Toolkit (`wpr`, `tracerpt`) installed:

```powershell
wpr -pmcsources
$cli = 'src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll'
dotnet $cli profile run --build-dir out/hello-release --target workflow_demo --config Release `
  --backend etw --mode counters --repeats 1 --pmc-events TotalCycles,InstructionRetired `
  --pmc-interval 65536 --results-dir out/etw-pmc --history-db out/etw-pmc.sqlite -- --hold
```

`--pmc-events` selects 1–4 distinct sources from **this host's** `wpr -pmcsources` output.
The default is `TotalCycles,InstructionRetired`; `--pmc-interval` defaults to 65536 and must satisfy each source's
published range. Unsupported sources, intervals and WPR registration failures fail the capture before target launch.
The backend writes a unique strict WPR `SampledCounters` profile, discovery output and a hashed source/interval
configuration alongside the ETL. Cleanup cancels only the capture's own WPR instance.

For a published vendor-specific memory-stall source, add `--memory-stall-event SOURCE_NAME` using its exact WPR name.
This adds that source to the selected counters and marks its role for `history host-summary`. Windows HAL often
publishes only a subset of CPU events; absence is an unsupported metric. Raw vendor event registration and registry
changes are not performed. Select the event using the CPU vendor's definition; Linux event aliases are not translated.

The normalized `traces/normalized/CAPTURE.etw-pmc.json` keeps observed sample counts, source IDs and intervals.
An estimate `samples × interval` is emitted only with observed interval activation and target thread-lifetime/PID/time
attribution. Missing samples or interval evidence remain unavailable, and interval changes or unordered events suppress
estimates. Overflow sampling is approximate, affected by sample skid, trace loss and process boundaries; it is not an
exact count. Child processes are excluded. Estimates use `estimated events`, separately from Linux `perf stat` counts;
History refuses mixed event/method/interval totals. CPU and scheduler ETW modes keep their existing WPR profiles.

Generate a reviewable Windows recipe on any host with:

```sh
CMakeWorkflow workflow generate profile --recipe examples/hello/workflows/profile-windows-pmc.recipe.json --output out/windows-pmc.json
```

The same configuration is available in `profile` node `options` (`pmcEvents`, `pmcInterval`, `memoryStallEvent`),
`ProfileRecipeV1`, and SDK `PrepareProfileOptions`. Recipe JSON uses an integer `pmcInterval`; node options use strings.
Reanalysis uses saved ETL/configuration evidence and requires Windows; it does not launch the target again.

The WPR profile follows Microsoft's [PMU recording documentation](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/recording-pmu-events).
Automated XML fixtures cover decoding and attribution; a successful fixture test does not establish hardware PMC
availability or real ETL decoding on a given Windows machine.

## Analyze saved outputs

```sh
CMakeWorkflow profile analyze RUN_DIRECTORY
```

Analyze reads **previously saved captures** rather than rerunning the executable. Depending on the run it may produce
`analysis.json`, timing `comparison.json`, `counter-comparison.json`, normalized CPU stack/scheduler reports, and
references to the raw trace and capture manifests. Some of these artifacts are optional. The command reports an actual
`Profile analysis: PATH_TO_ANALYSIS_JSON` path; integrations must check exit code and returned path rather than scanning
for the newest directory.

## Replay a saved baseline/candidate pair

```sh
CMakeWorkflow profile replay BASELINE_DIRECTORY CANDIDATE_DIRECTORY \
  --node RUN_NODE --backend auto --timeout-seconds 300 --results-dir out/profiles
CMakeWorkflow profile replay BASELINE_DIRECTORY CANDIDATE_DIRECTORY \
  --node api-workloads --case chain-4 --harness 0 --backend auto --results-dir out/profiles
```

For a direct `run` node, replay uses a recorded executable identity. For an `invoke` node, it needs a concrete harness
case with a native replay descriptor and a binary snapshot. Replay checks hashes, argv, workload recipe and affinity; a
baseline and candidate sharing a mutable executable path can be rejected. Missing environment evidence may make replay
impossible. A replay is an **instrumented diagnostic experiment**, not new uninstrumented timing samples. Having two
History entries with the same case name does not prove replayability.

Direct-run replay also preserves the CPU set recorded by the original node. Both immediate replay and
`Profiles.PrepareReplayAsync` require the two CPU sets to match. Durable preparation returns a manifest to admit
through `Workflows.StartAsync`. See [durable profiling replay](../host/host-ipc.md#durable-profiling-replay-opt-in).

## DagFlow harness

An `invoke` workflow node may set `harnessDirectory`, relative to its **build tree**:

```json
{
  "id": "api-workloads", "kind": "invoke", "context": "runtime",
  "target": "run_dagflow_api_campaign",
  "harnessDirectory": "harness-results/Release/unique-campaign"
}
```

The native target must create `manifest.json`, `summary.json` and `runs.jsonl` in exactly that directory. It must be
**absent or empty before invocation**; fixed reused directories do not prove run-to-output ownership and are rejected.
On success CMakeWorkflow snapshots the three files inside the run's own `harness/<node-id>/` directory and connects them
to the report/events. The extension must use recorded paths, not search arbitrary build directories.

History imports successful, non-warmup raw samples under method `dagflow-harness`, verifying manifest identity and
sample counts. Raw sample units are preserved; a summary fixed-point `scale` does **not** scale the raw `output`
records. Timing data from instrumented diagnostic builds should not be used as normal performance baselines without
comparability evidence.

## Optional DagFlow campaigns

| Command                   | Scope                                                                                                                        |
|---------------------------|------------------------------------------------------------------------------------------------------------------------------|
| `dagflow mutation run`    | Mutation tests: source, suite, seed, cases, steps, timeout, report                                                           |
| `dagflow weak-memory run` | Relacy protocol/model runs: source, protocol, compiler, report; optional `--mutant` keeps baselines and selects one mutation |
| `dagflow fuzz seed`       | Seed generation by fuzz layer                                                                                                |
| `dagflow fuzz run`        | Backend-specific corpus campaign and artifacts                                                                               |
| `dagflow fuzz triage`     | Triage saved fuzz run                                                                                                        |
| `dagflow fuzz merge`      | Merge saved corpus/coverage evidence                                                                                         |

Fuzz backends: `libfuzzer`, `aflpp`, `honggfuzz`; they must match the configured build tree. Fuzz duration range is
**1–86,400 seconds**, input timeout **1–3,600 seconds**, max length **1–1,048,576 bytes**. Coverage merge can actually
execute a fuzzer; it is not merely a file copy. Mutation and weak-memory reports use `campaign-completion.json` with a
report SHA-256 to establish completeness. A partially written report is not a completed campaign; cancellation does not
roll back created outputs or corpora. See [CampaignCommand](../../../src/CMakeWorkflow.Campaigns/CampaignCommand.cs).

## Analysis quality and perf counters

A generated profile workflow can be inspected and replayed through the ordinary engine:

```sh
CMakeWorkflow workflow generate profile --build-dir out/build/release --target bench \
  --config Release --repeats 3 --backend perf --mode cpu \
  --output workflows/profile.json -- --case chain
CMakeWorkflow workflow plan workflows/profile.json
CMakeWorkflow workflow run workflows/profile.json --results-dir out/profile-results
CMakeWorkflow profile analyze RUN_DIRECTORY
```

On Linux, uninstrumented timing is separate from `perf stat` PMU counters and `perf record` sampled stacks. CPU capture
requests `cycles:u` with user call chains; it does not lower `perf_event_paranoid` or request privileged kernel call
chains. Scheduler tracepoints have separate permission requirements. `:u` and `:k` identify user and kernel event
domains. The counter report preserves those names and derives IPC (`instructions / cycles`), cache MPKI
(`1000 * cache-misses / instructions`), and branch MPKI (`1000 * branch-misses / instructions`) only from matching
domains. Multiplexed perf values are reported as scaled estimates with their running percentage; unsupported events are
not zero. These metrics do not have automatic equivalence with ETW or Instruments.

`traces/normalized/*.stacks.json` schema v2 stores root-to-leaf stacks, unweighted sample counts, resolved/unresolved
frame counts, and a `complete`, `partial`, or `no_samples` analysis status. `symbolizedSamples` means at least one frame
was resolved; `fullyResolvedSamples` means every retained frame was resolved. Hot-function `selfSamples` counts resolved
leaf samples, not CPU time or inclusive overhead. Build with symbols for better attribution. `analysis.json`
distinguishes `captureStatus` from `analysisStatus`, includes a compact summary, and records decode failures. If
nonempty perf script output has no recognizable sample headers, analysis fails with a nonzero exit code while preserving
the raw trace. Reanalysis verifies the saved trace hash and atomically replaces analytical outputs; it does not rebuild
or execute the target. A small sample count is descriptive evidence, not a regression verdict.

In stack schema v2, `samples` counts recognized sample headers, while `parsedSamples` counts those with one or more
frames. The analyzer retains up to 96 frames per sample and records any truncation. `droppedDistinctStacks` is a lower
bound if the distinct-stack limit is reached.

Windows CPU profiling records WPR's `CPU` profile, which enables sampled stack walks. Windows CLI publishes include
the `etw-stack-reader` directory. Keep it alongside the CLI so `dagflow profile analyze` can match sampled CPU events to
stack walks in the ETL using TraceEvent. The ETW summary records `cpuSampleSource`; scheduling still comes from
`tracerpt`. Decoded stack addresses count toward `parsedSamples` and remain unresolved. Older `CPU.light` recordings
contain CPU samples without stack walks and require a new capture for stack analysis.

The optional Microsoft TraceProcessing helper reads Windows CPU ETLs directly and
adds process and thread lifetime, clock, module, and loss evidence. The optional
Microsoft Performance Toolkit helper adds a Generic Events table count to Linux
saved perf analysis. See [ADR 0028](../../adr/0028-microsoft-profile-analysis-workers.md)
for helper installation, supported inputs, and qualification results.

The CPU normalizer also accepts `perf script` formats with an inline sampled leaf after the event header. For CPU
captures, `analysis.json` includes `parsedSamples` in the summary. It also includes `reportedSamples` and
`sampleCountMatchesReport` when `perf report` provides a single exact count. A mismatch is marked `partial`, not silently `complete`; a nonempty capture with no decoded stacks is a
failed analysis. Errors from `perf report` itself are also recorded as `analysisStatus: failed`, while the original
trace remains available. An interrupted capture with a manifest but no committed `.results.json` is recorded as
`capture_incomplete` using its `runs.jsonl` status, instead of disappearing from analysis. Partial decoding lists
concrete quality warnings. Re-run `profile analyze RUN_DIRECTORY` against an existing trace after updating
CMakeWorkflow; no benchmark rerun is required.

## DagFlow historical O3/LTO capture: progress and recovery

To regenerate HTML, SVG and sampling summaries from a saved campaign, run
`CMakeWorkflow dagflow profile render-historical DIRECTORY` or call
`client.Profiles.RenderHistoricalAsync(new(directory))` on a Host advertising `profile/renderHistorical`.
The SDK call requires the campaign directory, recorded source and binaries to resolve within the initialized
Host workspace. The response returns Host paths for the HTML and JSON summaries. Rendering uses saved evidence
and can be performed wherever the recorded files are accessible.

```sh
CMakeWorkflow dagflow profile run-historical --source-dir /path/to/DagFlow \
  --output /path/to/new-results --trials 5 --stat-trials 3 --jobs 4
```

The historical capture is Linux-only and requires an admissible `perf record`
(`cycles:u`, DWARF callgraph). The CLI now displays the current stage and command identity, an operation-count progress
indicator and a periodic elapsed heartbeat on stderr. With the default trial counts the protocol has 397 command steps;
**the percentage is completed command operations, not time remaining**. The final SVG/HTML rendering stage is explicitly
reported after those commands. When stderr is redirected, the progress reporter reduces verbosity but still reports
long-running operations. `workflow run` uses the same process dispatcher and emits an elapsed heartbeat for long child
processes.

The historical adapter owns its domain-specific research schedule and a native
`commands.native/journal.sqlite` journal per fresh experiment. `commands.json` is
an export. External process execution and cleanup are delegated to the same
`WorkflowProcessDispatcher` as ordinary workflow nodes. The typed SQLite intent
commits before dispatch; a native resume reads the journal even if the export is
missing. Schema-1 historical directories retain their original journal contract. Progress is an
observer, not another source of truth. The measurement permutation does not turn this protocol into a general
WorkflowDocument DAG or that its
`commands.json` is interchangeable with a regular `run.json`.

On `--resume`, previously succeeded commands are accepted only after executable and argument identity, stdout/stderr
hashes, and declared `perf.data`/counter output hashes are checked. A prior command with an unknown outcome or timeout
is not automatically repeated. Derived flamegraphs may be regenerated from verified saved `perf script` output without
resampling. Keep the complete output folder and use a new one if recovery refuses; never force success by editing
`commands.json`.

### Reproducible measurement schedules

Existing calls retain `python-legacy`, seed `20260930`, strategy `random-interleaved`
and scope `block`, including the exact archived order. Trial counts remain separate
from the PRNG and strategy. Configure/build dependencies and profiler diagnostic
steps are never shuffled; measurements still execute one at a time through the
existing journal-backed process dispatcher.

```sh
CMakeWorkflow dagflow profile run-historical --source-dir /path/to/DagFlow \
  --output /path/to/new-experiment --trials 5 --stat-trials 3 --jobs 4 \
  --shuffle-algorithm pcg64 --seeds 42,1337,2026 \
  --schedule-strategy balanced-blocks --shuffle-scope block
```

- `--shuffle-algorithm`: `none`, `dotnet`, `mt19937`, `pcg32`, `pcg64`,
  `xoshiro256ss`, `xoroshiro128pp`, `splitmix64`, `sfc64`, `philox`, `threefry`,
  or `python-legacy`. Exact variants, seeding, versions and licenses are listed in
  [PRNG implementation notes](../../legal/prng-notices.md).
- `--seeds`: 1..64 distinct comma-separated UInt32 values (0..4294967295).
  `dotnet` accepts 0..2147483647. Default: `20260930`.
- `--schedule-strategy`: see the table below. Default: `random-interleaved`.
- `--shuffle-scope block|global`: default `block`; selecting `shuffle-global`
  defaults the scope to `global`, and explicitly combining that strategy with
  `block` is rejected.
- `--trials` and `--stat-trials`: 1..1000 repetitions **per seed**, independently
  of how many seeds are supplied. `--jobs` only controls native builds.

| Strategy | Measurement order |
| --- | --- |
| `sequential` | Timing trials then counter trials; declared worker/scenario/configuration order, without random draws |
| `shuffle-global` | Shuffle all independent timing/counter observations after all builds; logical block/pair IDs are retained even when scattered |
| `random-interleaved` | Shuffle workload points and the configuration order within each pair; global scope shuffles complete pair groups across trials/phases |
| `randomized-blocks` | Each trial/phase is a complete block containing both configurations for every workload; shuffle observations inside each block |
| `balanced-blocks` | Shuffle workload points and an initial configuration order, then rotate configuration positions between trials; a complete two-trial cycle gives AB/BA balance for every workload |

For randomized/balanced blocks, global scope additionally shuffles **whole blocks**,
preserving their completeness. `none` disables random permutations; a selected
balanced strategy still applies its deterministic position rotation. Timing and
counter phases remain distinct measurement kinds even when global ordering
interleaves them. Diagnostic captures follow all timing/counter prerequisites.

A single seed keeps the existing output layout. Multiple seeds produce
`experiments.json` and separate directories such as `seed-000-42`, `seed-001-1337`
and `seed-002-2026`, each with its own snapshot, manifest, command journal, schedule,
raw rows and summary. Subsequent seeds copy the first experiment's frozen source
snapshot and must match its identity. The parent index does not pool summaries.
**Different seeds are ordering factors, not automatically independent performance
samples.** Each raw row retains its seed, PRNG version, strategy, scope, block ID,
pair ID, measurement-set hash and actual schedule position.

New captures durably save `schedule.json` before measurement dispatch and bind its
exact bytes from `manifest.json`. The schedule records every actual measurement
and the source/workload/configuration set identity. `--resume` loads that saved
order without constructing a PRNG; it checks parameters, set identity, coverage,
hash and the command journal's dispatched prefix. Changing seed/order parameters,
the saved source snapshot, CPU allowance or trial/job counts is refused. Previously admitted commands
still require verified journal outcomes and artifacts; cancellation/unknown effects
never authorize automatic replay. Saved order remains usable when the original
PRNG/runtime version is no longer installed. Newly generated `dotnet` schedules
are runtime-version-specific.

Older archives remain renderable. On explicit resume, a **completed** legacy
archive can migrate the actual order already recorded in its command journal,
without drawing random values. An interrupted old archive with unrecorded future
order cannot safely migrate and is refused; use a fresh output directory. Existing
archives are not silently reinterpreted or imported as the new format.

A successful new capture writes `historical-completion.json`, binding manifest,
schedule, raw rows and summary hashes. `history import` recognizes this format;
recursive import of a multi-seed directory creates one history run per child.
Seed/block/pair provenance stays in measurement workload metadata, rather than
being counted as additional independent replicates. Incomplete or changed evidence
is not imported as completed data.

The tests include reference PRNG vectors, exact legacy ordering, permutations,
complete paired blocks, balance, CLI refusal, saved-order recovery and active
process cancellation. The NativeAOT consumer runs every PRNG and strategy:

```sh
dotnet publish tests/CMakeWorkflow.Profiling.AotSmoke -c Release -r linux-x64 \
  -p:TreatWarningsAsErrors=true -o out/profiling-aot
out/profiling-aot/CMakeWorkflow.Profiling.AotSmoke
```

### Live progress E2E (Linux)

The regular `--resume` smoke only validates progress over already-completed commands. To test the real active path, run
both process-level fixtures:

```sh
dotnet build CMakeWorkflow.slnx -c Release
# 14-second silent process, live TTY/redirected progress, durable resume,
# cancellation of a real shell + descendant, unknown-effect replay refusal:
dotnet tests/CMakeWorkflow.Profiling.Tests/bin/Release/net10.0/CMakeWorkflow.Profiling.Tests.dll --progress-e2e
# Real CLI invoking a silent 14-second CMake/Ninja target; checks that a
# heartbeat appears *before* the CLI exits:
bash tests/infrastructure/progress/run-tests.sh
```

Neither test requires DagFlow, `perf`, elevated privileges or a production historical run. The tests exercise the actual
process dispatcher, not a mocked heartbeat timer. They do not replace the historical O3/LTO acceptance run or the
separate `--recovery` fault-injection suite.
