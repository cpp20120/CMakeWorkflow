# CLI reference

**[English](cli.md) · [Русский](../../ru/reference/cli.md) · [Index](../README.md)**

The CLI command contract is implemented by [routing](../../../src/CMakeWorkflow/Commands/CliApplication.cs) and its subcommand handlers;
[Program.cs](../../../src/CMakeWorkflow/Program.cs) owns process cancellation and exit diagnostics. Below,
`CMakeWorkflow` denotes a published executable or a launcher on PATH; for source development use
`dotnet src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll` instead. Replace all uppercase placeholders with real values and quote
paths with spaces.

## Build and NativeAOT publish

```sh
dotnet build CMakeWorkflow.slnx -c Release
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 -o out/native
```

Choose a runtime identifier appropriate to the host; a native Windows executable has the `.exe` suffix. Building from
source requires the SDK; a framework-dependent DLL requires a matching runtime. NativeAOT removes the .NET runtime
deployment requirement but does not bundle CMake, Ninja, a C++ compiler or profiling tools.

## Persistent Host service

```text
CMakeWorkflow host serve --endpoint PATH [--cpu-budget N --build-parallelism N --queue-permits N]
CMakeWorkflow host service plan --executable PATH [--cpu-budget N --build-parallelism N --queue-permits N]
CMakeWorkflow host service install --executable PATH [--account USER] [--cpu-budget N --build-parallelism N --queue-permits N] --yes
CMakeWorkflow host service <start|stop|restart|uninstall> --yes
CMakeWorkflow host service status
CMakeWorkflow host service upgrade --executable NEW_PATH [--cpu-budget N --build-parallelism N --queue-permits N] --yes
CMakeWorkflow host status --endpoint PATH [--workspace DIR] [--json]
```

The `service` commands manage the local systemd user unit, launchd LaunchAgent or Windows SCM registration.
`plan` is read-only. Windows install requires a dedicated build account and interactive credential prompt.
The executable is an already installed, versioned published bundle. Uninstall does not delete workspaces or toolchain
state. Service manager status is not RPC readiness. See [daemon management](../host/daemon-management.md#managed-service-deployment-p10g).

## Inspect and execute native targets

```sh
CMakeWorkflow context inspect BUILD_DIR --json
CMakeWorkflow target resolve --build-dir BUILD_DIR --target TARGET --config Release --json
CMakeWorkflow target build --build-dir BUILD_DIR --target TARGET --config Release
CMakeWorkflow target invoke --build-dir BUILD_DIR --target CUSTOM_TARGET --config Release
CMakeWorkflow target run --build-dir BUILD_DIR --target EXECUTABLE --config Release -- ARG1 "argument with spaces"
```

`inspect` and `resolve` read metadata. `build` is for native executable/library targets; `invoke` explicitly permits
custom/utility targets. `run` requests a native build before executing an executable. Arguments after `--` belong to the
child executable, not CMakeWorkflow. The special `--prepared` path is for the CMake target bridge with declared native
prerequisites, not a blanket “skip builds” switch.

## Workflow

```sh
CMakeWorkflow workflow generate benchmark --build-dir BUILD_DIR --target EXECUTABLE --config Release --repeats 10 --timeout-seconds 300 --output workflows/bench.json -- PROGRAM_ARG
CMakeWorkflow workflow plan FILE --only NODE_A --only NODE_B --json
CMakeWorkflow workflow run FILE --only NODE_A --jobs 2 --results-dir DIR --history-db CATALOG --json
CMakeWorkflow workflow run FILE --no-history --json
CMakeWorkflow workflow report RUN_DIRECTORY --json
CMakeWorkflow workflow report RUN_DIRECTORY --html
CMakeWorkflow workflow sequence --build-dir BUILD_DIR --first FIRST --second SECOND --config Release --first-arg ARG --second-arg ARG
```

`workflow generate benchmark` only writes a normal v2 manifest and rejects an existing output. Relative `--build-dir`
and `--output` resolve from CLI cwd; see the complete [recipe example](../workflows/recipes.md).

`workflow generate profile`, `test-matrix`, `build-matrix`, and
`benchmark-matrix` use separate typed versioned inputs. Complex matrices use
`--recipe FILE --output MANIFEST`; see [all recipe contracts](../workflows/recipes.md).

The default `--jobs` is 1. `--only` is repeatable and includes prerequisites. Without `--results-dir`, the runner
creates a unique directory below `out/workflow-runs` beside the manifest; an explicitly relative results directory
resolves from CLI cwd. Read the **actual** `runDirectory` from the event stream. `sequence` builds and executes the
first target, then builds and executes the second; it is distinct from the journaled general workflow.
`--controller-build-dir` is an internal safety constraint against recursive builds and should not be fabricated by an
IDE.

### Offline HTML report

`workflow report RUN_DIRECTORY --html` writes `RUN_DIRECTORY/report.html` from saved workflow and profile
data. A saved profile replay only needs `analysis.json`. Use `profile replay … --html` to export a new replay
as it finishes. The HTML opens offline. Keep the original directory structure for links to raw artifacts.
If a capture fails, `profile replay … --html` exports the evidence still available and preserves the replay error.

The summary shows status, total and decoded samples, missing stacks, major warnings, and the ten highest
self-sample counts per capture. Paired profiles show deltas for wall time, comparable counters, and hot
frame shares, with links to both flamegraphs when available.

The report selects charts from recorded data. Variants with matching workload parameters can be compared
at the median and by matching trial indices. Strip plots and boxplots show observations and quartiles.
Varying `workers` and `shards` produce a heatmap, `arrival_rate` and latency produce a saturation curve,
and throughput across `workers` produces a scalability curve. Efficiency uses the one-worker point
from the same series. Other workload parameters are held fixed within each curve.

The relative heatmap shows `100 × (candidate median − baseline median) / |baseline median|` for each
comparable cell. Its colors use the metric's declared direction. A missing side or a zero baseline leaves
the percentage blank. Absolute heatmaps remain available.

A benchmark matrix recipe axis can declare a `role` of `workers`, `shards`, `arrival-rate`, `matrix-x`,
`matrix-y`, `sweep`, or `facet`. Workflow results and History carry the resolved coordinates, first
variant as baseline, and execution order as `benchmarkTrial`. Older results derive axes from arguments.
Facet axes are held fixed within each chart.

## Clang tools

Use `format --check` or `format --apply` for batched formatting, `lint` for clang-tidy and `analyze` for
the Clang Static Analyzer. Use `--target` to scope the action and `--jobs` to limit concurrency.
[Clang tools reference](../toolchains/clang-tools.md)

## C# workflow scripts

Use `script compose FILE.cs` to write a manifest, `script plan FILE.cs` to review Host preflight, and
`script run FILE.cs --approve` to authorize durable execution. Add `--` before arguments for the C# file.
Every mode runs trusted controller-side C# through .NET SDK 10 or later. The
[script reference](../workflows/scripting.md#script-cli) describes local and SSH options and lost-response recovery.

## Remote Git experiments

Use `experiment plan`, `experiment run --plan ID --approve` and
`experiment report ID` to run configure, build, CTest and optional benchmark
trials for a pinned Git commit on a persistent Linux Host. See the
[runnable example and recovery instructions](../workflows/experiments.md).

## History

```sh
CMakeWorkflow history import RESULTS_ROOT --recursive --db CATALOG --json
CMakeWorkflow history runs --limit 50 --status failed --db CATALOG --json
CMakeWorkflow history show RUN_ID --db CATALOG --json
CMakeWorkflow history metrics --run RUN_ID --metric METRIC --variant VARIANT --scenario CASE --db CATALOG --json
CMakeWorkflow history query --metric METRIC --run RUN_ID --db CATALOG --json
CMakeWorkflow history compare BASELINE_ID CANDIDATE_ID --db CATALOG --json
CMakeWorkflow history detect BASELINE_ID CANDIDATE_ID --metric process_wall_time --direction higher-worse --min-percent 5 --alpha 0.05 --db CATALOG --json
```

Append `--html OUTPUT.html` to `compare`, `detect`, `runs`, `metrics`, `query`, `matrix`, or `sweep`.
HTML for `runs`, `matrix`, and `sweep` requires `--metric NAME`. The latter two accept the query filters.

```sh
CMakeWorkflow history compare BASELINE_ID CANDIDATE_ID --db CATALOG --html compare.html
CMakeWorkflow history detect BASELINE_ID CANDIDATE_ID --metric METRIC --direction higher-worse --min-percent 5 --db CATALOG --html detect.html
CMakeWorkflow history detect RUN_ID RUN_ID --paired --baseline-variant baseline --candidate-variant candidate --metric METRIC --direction higher-worse --min-percent 5 --db CATALOG --html paired.html
CMakeWorkflow history matrix --metric METRIC --run RUN_ID --db CATALOG --html matrix.html
CMakeWorkflow history sweep --metric METRIC --run RUN_ID --db CATALOG --html sweep.html
CMakeWorkflow history runs --metric METRIC --limit 50 --db CATALOG --html runs.html
```

Compare uses a dumbbell plot with individual measurements. Detect shows the effect and a descriptive
bootstrap interval when eligible, with verdicts from the History permutation test and Holm correction.
Matrix shows a heatmap across workers and shards or another varying numeric pair. Sweep shows numeric XY
curves. Runs shows per-run medians by date or run index
with recorded commit, compiler, generator, and host. A comparable series with nine or more points
can show control limits estimated from its first eight run medians.

`history detect --paired` opts into a one-sided sign-flip test with Holm correction. Use it when matching
`sampleIndex` values reflect experimental pairs. It requires at least 10 pairs, unique indices, and identical
index sets. To pair two variants from one run, pass both variant selectors. A recorded sequential matrix is
ineligible for within-run paired detection. The effect is the median paired difference divided by the
absolute baseline median. The HTML bootstrap resamples complete pairs. The default detector uses
independent-group permutations.

`runs` also supports `--since`, `--until` (ISO timestamps), `--workflow` and `--variant`. `metrics` requires `--run`,
while `query` requires `--metric`; both support filtering. `detect` can narrow the family via `--variant` and
`--scenario`. Use `--db` for query commands, `--history-db` or `--no-history` for workflow/profile execution (not both).
`CMAKEWORKFLOW_HISTORY_DB` selects a shared default.

For a Host-backed CLI submission, use `remote start` with
`--transport local --endpoint SOCKET --workspace DIR` on the same machine, or
the existing SSH transport options. Pass `--history-default`, an absolute
Host `--history-db PATH`, or `--no-history`. An omitted policy retains the
historical behavior of Host-backed start (no automatic index). Use
`remote history-status --operation ID` or `remote history-retry --operation ID`
with the same connection options. These commands report History state without
changing the workflow outcome. The standalone `workflow run`, `profile run`
and `profile replay` commands retain their existing History defaults.

## Profiling and DagFlow campaigns

```sh
CMakeWorkflow profile run --build-dir BUILD_DIR --target EXECUTABLE --backend auto --mode cpu --repeats 3 --config Release --results-dir out/profiles -- PROGRAM_ARG
CMakeWorkflow profile run --variant before=BUILD_A --variant after=BUILD_B --target EXECUTABLE --mode counters --repeats 3
CMakeWorkflow profile analyze RUN_DIRECTORY
CMakeWorkflow profile replay BASELINE_DIRECTORY CANDIDATE_DIRECTORY --node NODE --backend auto --results-dir out/profiles
CMakeWorkflow dagflow mutation run --source-dir SOURCE_DIR --suite all
CMakeWorkflow dagflow weak-memory run --source-dir SOURCE_DIR --protocol all --relacy RELACY_ROOT
CMakeWorkflow dagflow weak-memory run --source-dir SOURCE_DIR --protocol deque --mutant deque-relax-publication --relacy RELACY_ROOT
CMakeWorkflow dagflow fuzz seed --layer wake_protocol --output CORPUS_ROOT
CMakeWorkflow dagflow fuzz run --build-dir BUILD_DIR --layer wake_protocol --duration 60 --results-dir out/fuzz-runs
CMakeWorkflow dagflow fuzz triage --run-dir RUN_DIRECTORY
CMakeWorkflow dagflow fuzz merge --run-dir RUN_DIRECTORY --output CORPUS_DIR
```

`profile replay` operates on **saved directories**, unlike History compare/detect, which take run IDs. Direct executable
replay does not take `--case`; an invoke/harness replay may. See [profiling and campaigns](../history/profiling-and-campaigns.md).

## Tooling

```sh
CMakeWorkflow tooling list --json
CMakeWorkflow tooling doctor --profile native --json
CMakeWorkflow tooling plan --profile native --profile profiling --pm auto --json
CMakeWorkflow tooling setup --profile native --dry-run --json
CMakeWorkflow tooling setup --profile native --yes
```

On Linux x86-64, `--tool-policy ManagedOnly` and `--tool-policy AllowSystem` select pinned tooling
provisioning. See store settings, plan approval and workflow activation in
[Host preparation](../../host/HOST_PREPARATION.md#pinned-linux-tooling).


Package managers: `auto`, `none`, `apt`, `pacman`, `dnf`, `brew`, `winget`. Options include `--no-fallback`,
`--install-dir`. Install actions are explicit, never implicit within workflow execution.
See [integrations](integrations.md#tool-provisioning).

Managed build tools are also available on Windows x64, macOS ARM64 and macOS x64.
Use `tooling provision native plan` to review a native SDK selection, `tooling provision native verify`
to run compiler and linker probes, and `tooling provision native lock` to publish a verified execution
binding. See [native provisioning](../toolchains/native-toolchain-provisioning.md).

Use `workspace projects ID ROOT` to discover CMake, Node.js and .NET projects in a Workspace. The Node.js toolchain
uses `tooling node plan`, `setup` with an approved selection, and `verify --offline`. See the
[Node.js CLI reference](../toolchains/nodejs.md).

## Exit status and machine-readable output

A `workflow run` returns **0** for success, **1** for failure and **130** for user cancellation. Some command-dispatch
and tooling cases use **2**; it is not a universal meaning across commands. Recovery has an additional **4** for an
interrupted outcome-unknown checkpoint. `workflow report` exit code 0 only says the report could be read.
`history detect` can exit successfully with a **regression** verdict; inspect its JSON.

Expected input, filesystem, tool, database and transport failures produce a concise diagnostic and exit status 1.
Exceptions outside the explicit [CLI failure classification](../../../src/CMakeWorkflow/Commands/CliErrors.cs) propagate with runtime
diagnostics. Automatic History indexing reports expected import failures without replacing the workflow result.

Keep stdout, stderr, spawn errors, exit status and termination signals separate. `--json` is supported by the relevant
handlers, not every command. Workflow execution emits JSONL; profile run/analyze/replay and DagFlow campaign commands
**do not share one universal JSON completion protocol**. For editor integrations, consume the command-specific result
and saved artifacts instead of guessing names.

### Standalone workflow evidence

Ordinary `workflow run` creates native evidence in its results directory.
Use `workflow report RUN_DIRECTORY` to obtain the checkpoint SHA-256
required by `workflow reconcile`. `workflow report RUN_DIRECTORY --json`
exports a report even when the physical projection is absent. Keep the
`run.native` directory with the results when retaining execution evidence.
Historical run directories continue to use their original checkpoint format.

## Node.js and VS Code execution

Use `workflow node` to inspect, plan, run and cancel durable Node.js workflows,
retrieve reports and artifacts, and compare normalized test evidence.
Use `tooling vscode` to plan, install and verify pinned VS Code distributions.
See the [Node.js workflow reference](../toolchains/node-workflows.md).

## .NET and MSBuild execution

| Command | Purpose |
| --- | --- |
| `workspace projects ID ROOT dotnet [PROJECT]` | Discover .NET projects and project metadata in the selected Workspace. |
| `tooling dotnet plan ID ROOT PROJECT [--sdk-version VERSION]` | Plan an admitted SDK selection for the project directory. Add `--runtime` with `microsoft-net`, `aspnetcore` or `windows-desktop` to select an additional admitted runtime. |
| `tooling dotnet setup ID ROOT PROJECT --yes --selection-sha SHA256` | Install the reviewed selection and return a toolchain lock. Include the same SDK selection options used for planning. |
| `tooling dotnet verify ID --lock SHA256 --offline [--inventory]` | Verify a managed lock and the local installation. The optional inventory reports workload markers, manifest and set files, and installed SDK packs. |
| `workflow dotnet inspect ROOT [PROJECT] [--lock SHA256 --evaluate]` | Inspect project metadata after `workflow init ROOT` has initialized the Host ledger. The evaluation flags authorize SDK-bound MSBuild project evaluation. |
| `workflow dotnet plan ROOT MANIFEST` | Validate a typed manifest and declared input fingerprints. |
| `workflow dotnet run ROOT MANIFEST RESULTS REQUEST [--jobs N]` | Admit and supervise a durable .NET workflow. |
| `workflow dotnet <report\|cancel\|artifacts> ROOT OPERATION` | Use the shared operation reporting, cancellation and artifact services. |
| `workflow dotnet binlog ROOT BINLOG --lock SHA256` | Replay a Workspace binlog in the SDK-bound worker and emit structured MSBuild events. Its output may contain sensitive build data. |
| `workflow dotnet dependencies ROOT ASSETS [--lockfile LOCKFILE]` | Read resolved NuGet package identities, target membership and available integrity metadata from Workspace restore outputs. |

See the [.NET workflow guide](../toolchains/dotnet-workflows.md).
