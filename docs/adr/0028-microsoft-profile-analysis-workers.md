# Microsoft profiling analysis workers

## Decision

Use managed child processes for Microsoft trace analysis. The CLI and Host call
the installed helper through the existing profiling process runner, which supplies a
discovery deadline, a processing deadline, cancellation, and process-tree cleanup.
The helpers receive an absolute trace path and write versioned, bounded binary
results to private staging directories. The handoffs use fixed BCL binary codecs.
Existing JSON analysis projections and native History evidence retain their schemas.

Windows CPU analysis uses the opt-in TraceProcessing build of the existing
`EtwStackReader`. It selects the PID's unique lifetime overlapping the captured
UTC interval, and projects CPU samples with thread lifetime, relative nanoseconds,
UTC, and frame addresses and modules. It records trace loss, sampling gaps and
capture coverage. The exact observed sample count can exceed the projected rows.
Projection is limited to 50,000 rows, 96 frames per stack and a 32 MiB handoff.
It uses no PDB or symbol-server calls. The previous tracerpt/TraceEvent path
serves existing deployments, unsupported capture attribution, and scheduler
analysis. PMC keeps its own analyzer.

On Linux, the optional `PerfToolkitReader` adds whole-trace CPU sampling and
recorded scheduler evidence to saved `perf` analysis. It retains the upstream
Generic Events table row count. The worker loads one compile-time-pinned plugin
assembly from its own deployment. A trace cannot select a plugin or plugin
directory. CMakeWorkflow continues to run `perf report` and `perf script` for its
existing CPU, stack, scheduler and counter evidence.

## Compatibility matrix

The SDK and Linux plugin sources were inspected at
[`a89b2eb`](https://github.com/microsoft/microsoft-performance-toolkit-sdk/tree/a89b2eb146f9e4f0d80669b4b76d31c200f007c9)
and
[`ce6dda3`](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/tree/ce6dda3aa0c29293d5eba323e093848e02671453).

| Component | Qualification |
| --- | --- |
| TraceProcessing `Processing.All` 1.12.10 | Meta-package for .NET Standard 2.0 data providers at 1.12.10 and native `Processing.Toolkit` 1.11.0. Toolkit package includes x86, x64, Arm and Arm64 WPT binaries and a catalog. CMakeWorkflow cross-published the .NET 10 Windows x64 helper. Native Windows execution requires acceptance. `TraceProcessor.Create`, `UseProcesses`, `UseCpuSamplingData`, `UseMetadata`, and synchronous `Process` read ETL directly. The API also offers context switches, ready events and scheduling intervals. Symbol APIs load PDBs and SymCache separately. The managed data sources can retain trace-wide collections. Use the child-process deadline for cancellation. Windows NativeAOT and trimming are unqualified. [Package](https://www.nuget.org/packages/Microsoft.Windows.EventTracing.Processing.All/1.12.10) · [tutorial](https://learn.microsoft.com/en-us/windows/apps/trace-processing/tutorial) · [symbols](https://learn.microsoft.com/en-us/windows/apps/trace-processing/symbols) |
| Microsoft Performance Toolkit Engine 1.3.14 | .NET Standard 2.1, with SDK and SDK.Runtime 1.3.14 and Reflection.Emit. 1.4.7-preview2 was available, while 1.3.14 was the latest stable version inspected. Headless flow uses `PluginSet`, `DataSourceSet`, `EnableCooker`, `EnableTable`, `Process` and `BuildTable`. This flow ran in .NET 10 on Linux x64. A NativeAOT probe reached the table build and failed in SDK dynamic code generation. Trimming has no qualification because discovery and table binding use reflection. [Package](https://www.nuget.org/packages/Microsoft.Performance.Toolkit.Engine/1.3.14) · [engine documentation](https://github.com/microsoft/microsoft-performance-toolkit-sdk/blob/a89b2eb146f9e4f0d80669b4b76d31c200f007c9/documentation/Using-the-SDK/Using-the-engine.md) |
| SDK and SDK.Runtime 1.3.14 | .NET Standard 2.0. SDK depends on `NuGet.Versioning` 5.11.5 and Reflection.Emit. The Linux probe exercised the managed runtime and plugin discovery. SDK supports cooperative cancellation, but upstream cookers and parsers own their memory and polling. The worker boundary bounds elapsed time and projected output. Peak memory depends on the trace. [SDK](https://www.nuget.org/packages/Microsoft.Performance.SDK/1.3.14) · [Runtime](https://www.nuget.org/packages/Microsoft.Performance.SDK.Runtime/1.3.14) |
| Binary perf 0.2.0 | .NET Standard 2.1. Checks the file's perf magic and uses `PerfDataSourceParser` and `PerfDataGenericSourceCooker`. It accepts supported binary `perf.data` directly. The release package requires separate `Microsoft.LinuxTracepoints.Decode` and `Types` references, pinned to 0.2.0.24. Those dependencies are managed. One Linux x64 fixture exercises user tracepoints. General PMU samples, stack unwinding, symbolization and scheduler equivalence remain unqualified. [Package](https://www.nuget.org/packages/Microsoft.Performance.Toolkit.Plugins.PerfDataExtension/0.2.0) · [processing source](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/PerfDataExtension/PerfDataProcessingSource.cs) |
| Perf text 1.2.6 | Separate .NET Standard 2.1 plugin that expects a filename ending in `perf.data.txt` and compatible text produced by `perf script`. It depends on SDK 1.0.27 and references TraceEvent 3.1.13. Existing CMakeWorkflow binary captures would need explicit conversion for this plugin. [Package](https://www.nuget.org/packages/Microsoft.Performance.Toolkit.Plugins.PerfDataTxtExtension/1.2.6) · [processing source](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/PerfDataTxtExtension/SourceDataCookers/PerfDataProcessingSource.cs) |
| Perfetto 1.6.2 | .NET Standard 2.1 plugin and processor 1.6.2, SDK 1.0.27, Google.Protobuf 3.27.1. Supports `.perfetto-trace`, `.pftrace`, and specific Chromium JSON exports. The package ships Windows amd64 `trace_processor_shell.exe` v45.0 and uses a local HTTP/RPC bridge. Linux deployment needs a separately qualified shell and lifecycle/port handling. [Package](https://www.nuget.org/packages/Microsoft.Performance.Toolkit.Plugins.PerfettoPlugin/1.6.2) · [plugin documentation](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/PerfettoCds/ReadMe.md) |
| LTTng 1.3.1 | .NET Standard 2.1, SDK 1.0.27 and CTF playback 1.2.3. Accepts a CTF directory containing metadata or a zipped trace. The upstream zipped kernel fixture produced 227 Trace Stats rows on Linux x64 under .NET 10 with Engine 1.3.14. CMakeWorkflow does not capture LTTng or ship this plugin in the first increment. [Package](https://www.nuget.org/packages/Microsoft.Performance.Toolkit.Plugins.LTTngPlugin/1.3.1) · [processing source](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/LTTngCds/LTTngDataSource.cs) |

TraceProcessing requires license acceptance. Its Microsoft terms permit object-code
distribution with an application that adds significant primary functionality.
Distribution also requires copyright notices and protective downstream terms.
The license identifies separately licensed Windows SDK components. The default CLI distribution
build keeps the previous helper. Use the opt-in build for local qualification and
review the applicable terms for redistribution. [TraceProcessing license](https://aka.ms/TraceProcessingLicense)

The Toolkit SDK, Linux plugin source and LinuxTracepoints packages use MIT.
Retain the applicable notices when distributing those packages. The Toolkit
worker's resolved `NuGet.Versioning` dependency uses Apache-2.0. Perfetto's
packaged shell and Protobuf have separate notices to review before adding that
plugin. [SDK license](https://github.com/microsoft/microsoft-performance-toolkit-sdk/blob/a89b2eb146f9e4f0d80669b4b76d31c200f007c9/LICENSE.txt) · [Linux plugin license](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/LICENSE.txt) · [NuGet.Versioning](https://www.nuget.org/packages/NuGet.Versioning/5.11.5)

## Reproduction

From the repository root, build and run the actual binary perf fixture on Linux.

```sh
dotnet build src/CMakeWorkflow.PerfToolkitReader -c Release -warnaserror
src/CMakeWorkflow.PerfToolkitReader/bin/Release/net10.0/CMakeWorkflow.PerfToolkitReader \
  --perfdata-v1 tests/fixtures/profile-microsoft/upstream.perf.data /tmp/cmw-perf-result.bin
```

The 172,700-byte upstream fixture produced all 1,003 expected table rows. A
single same-input run using `/usr/bin/time` on Linux x64 and .NET 10.0.114
measured 0.39 s wall time and 56,236 KiB peak RSS for the worker. Its transient
binary response was 24 bytes. Existing `perf report -i <trace> --stdio
--no-children --sort symbol,dso` measured 0.01 s and 17,824 KiB and generated
3,649 bytes of text. These are different outputs with different semantics. The
comparison describes this fixture and does not establish a performance baseline
for hardware-counter sampling or Windows ETL.

Publish an optional helper into the adjacent directory of an existing
Windows x64 CLI or local Host deployment.

```powershell
dotnet publish src/CMakeWorkflow.EtwStackReader -c Release -r win-x64 --self-contained `
  -p:EnableMicrosoftTraceProcessing=true -warnaserror -o out/native/etw-stack-reader
```

For a Linux x64 deployment, use the corresponding directory beside the native
executable.

```sh
dotnet publish src/CMakeWorkflow.PerfToolkitReader -c Release -r linux-x64 --self-contained \
  -warnaserror -o out/native/perf-toolkit-reader
```

Run `profile analyze RUN_DIRECTORY` or the existing Host profile analysis API
against a saved capture. The dispatch-only live-profiler workflow exercises a
real WPR capture, checked CPU measurements in native History, and reanalysis by
the NativeAOT Host on the designated Windows runner. Native Windows acceptance,
ETL latency/RSS/output-size comparison and TraceProcessing scheduler parity
require results from that runner.
The Microsoft Perfetto plugin's Windows deployment remains open. See
the headless Trace Processor integration below for saved Perfetto inputs.

## ETW scheduler qualification

The Windows worker advertises `traceprocessing-scheduler-v1`. Set
`CMAKEWORKFLOW_ETW_SCHEDULER=traceprocessing` on the CLI or Host process to
select it for a saved or native workflow ETW scheduler capture. The default
scheduler continues through the legacy ETW analyzer pending qualification.
The existing CPU worker capability can still read its own versioned response.

The managed scheduler consumes TraceProcessing's correlated context switches,
ready events, CPU time slices, and thread activity. It selects a unique target
process lifetime that overlaps the saved capture window and requires a
correlated thread lifetime to attribute measurements. If an event has only a
TID that might belong to the target, it contributes to the unattributed count.
The interval endpoints must agree with the correlated switch events and fall
inside the capture and thread lifetime. Durations use differences in
trace-relative nanoseconds and are published in milliseconds. UTC timestamps
bind events to the saved capture window.
[TraceProcessing scheduling source](https://learn.microsoft.com/en-us/dotnet/api/microsoft.windows.eventtracing.cpu.icpuschedulingdatasource?view=trace-processor-dotnet-1.0)

Absent provider events or unresolved target threads yield unavailable
measurements. A present source with a fully observed capture window can yield
zero target events. A zero-length interval with both endpoints supplies a
zero-valued duration. Missing, unmatched, and window-crossing endpoints are
excluded. Known lost ETW events or buffers withhold interval aggregates and
leave positive observed event counts available as partial evidence. Unpaired
ready events and omitted running intervals are reported separately. The
summary keeps the existing ETW schema and records the managed measurement
method so History can distinguish the evidence sources. The timeline and
thread projections are bounded independently of the aggregate measurements.

The dispatch-only Windows live-profiler job captures a workload with timer
wakeups. It checks managed scheduling through the NativeAOT Host and native
History. Its paired benchmark analyzes byte-identical copies of that ETL with
the same native executable, target PID, capture window, and requested summary,
samples, stacks, and timeline. It runs both orders and records elapsed time,
the peak sampled working-set sum of the CLI and its descendants at 50 ms
intervals, the normalized artifact sizes, and the legacy intermediate XML
size. The report includes each common metric in its original unit, exact
equality and signed differences. The legacy XML path retains its 50 ms
timestamp tolerance. The candidate uses exact capture and lifetime boundaries.
Working-set sampling can miss brief peaks.
Qualification requires both analyzers to produce observable scheduling
evidence and the artifact set. The report does not apply a numerical
tolerance or change the default analyzer.

## Linux binary perf qualification

The worker negotiates `perfdata-v2` and keeps the existing `perfdata-v1`
command and binary response for older callers. On v2 it reads the upstream
Generic Events cooker and table. It projects cooked `sched_switch`,
`sched_wakeup` and `sched_wakeup_new` counts and tracepoint payloads. Switches
carry the previous and next TIDs. Wakeups can carry the woken TID and target
CPU. The sample header's emitter TID is recorded separately. Missing fields
remain null. The 285 cooked switches in the upstream fixture match
`perf script --ns` on CPU, recorded timestamp, previous TID and next TID.
[Generic cooker](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/PerfDataExtension/PerfDataGenericSourceCooker.cs) · [fixture provenance](../../tests/fixtures/profile-microsoft/README.md)

The binary plugin's parser skips samples without a tracefs format, which
includes ordinary CPU-clock and PMU samples. The worker also uses the pinned
Microsoft LinuxTracepoints binary decoder, identifies the event from its
descriptor and reads the recorded sample fields. That decoder requires a
sample ID. For regular single-event files without an ID, the worker decodes
the Linux ABI sample layout from the decoder's record bytes and a unique
descriptor. Unsupported layouts and ambiguous descriptors are left
undecoded. Supported CPU sampling events are standard hardware cycles and
reference cycles, plus software CPU-clock and task-clock. Counts are
unweighted and cover the entire trace, including recorded descendants.
Numeric PID and TID, CPU, sample period and timestamps preserve field
presence. Timestamps use the recorded perf clock in nanoseconds.
[Binary parser](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/PerfDataExtension/PerfDataSourceParser.cs) · [LinuxTracepoints.Decode package](https://www.nuget.org/packages/Microsoft.LinuxTracepoints.Decode/0.2.0.24) · [Linux perf sample ABI](https://man7.org/linux/man-pages/man2/perf_event_open.2.html)

The worker preserves the recorded leaf-first callchain and its context
markers. The StackEvidence sidecar aggregates address chains in root-to-leaf
order. Addresses remain unresolved. The binary upstream plugin supplies no
module or symbol resolver, DWARF unwinder, process/thread lifetime
correlation, or scheduler interval/ready-latency table. The separate text
plugin's CPU table depends on already-decoded `perf script` text. It cannot
establish independent binary parity. No inferred leaf or synthetic runtime
is produced when the input only carries a sample IP, a DWARF stack dump, or
uncorrelated scheduler events. Legacy analysis remains the source for resolved
modules and symbols, unwound call stacks and any scheduling quantities it
derives. The worker also leaves arbitrary PMU events, context switch sideband
correlation and target process attribution unavailable.

The worker bounds the wire result to 10 MiB, 10,000 rows per projection and
96 entries per recorded callchain. Per-domain counts remain independent of
these bounds. CPU sample rows retain the order in the binary file. Missing
providers yield null and a configured complete source
can yield zero. Observed loss records, rejected samples and a record
interrupted before the declared end qualify counts as partial. Monitoring
these records does not establish a total lost-sample count. The CLI
verifies SHA-256 before and after the worker. History verifies the raw bytes
again before associating the distinct worker artifacts and only imports
complete whole-trace CPU measurements under the `perfToolkitCpuSamples`
metric and Microsoft LinuxTracepoints method. A partial count remains in
`analysis.json`. Both slots can report different quality from the same
capture.

Real wakeup payloads and mixed CPU/scheduler captures still require parity
fixtures. The local Linux host denied a fresh sched tracepoint capture
because tracefs was inaccessible. Live elevated Windows qualification
remains a separate dispatch gate.

### Equivalent-output measurements

The profiling test runner compares both analyzers on the same binary file
and rechecks its SHA-256. It alternates order over four fresh child-process
runs. CPU comparison requires the exact unweighted sample count from
`perf report` to agree with `perf script`. The two sides then write the same
count and sorted PID, TID, timestamp and period rows. The scheduler
comparison writes sorted CPU, timestamp, previous TID and next TID rows.
The benchmark checks the two projections for byte equality. It reports wall
time through projection write, the highest child peak RSS from GNU
`time`, and the sizes of the shared projection and each analyzer's own
intermediate data. The measurement excludes CLI discovery and SHA-256.

```sh
dotnet tests/CMakeWorkflow.Profiling.Tests/bin/Release/net10.0/CMakeWorkflow.Profiling.Tests.dll \
  --perf-toolkit-compare out/native/perf-toolkit-reader/CMakeWorkflow.PerfToolkitReader \
  tests/fixtures/profile-microsoft/cpu-fp.perf.data
dotnet tests/CMakeWorkflow.Profiling.Tests/bin/Release/net10.0/CMakeWorkflow.Profiling.Tests.dll \
  --perf-toolkit-compare-scheduler out/native/perf-toolkit-reader/CMakeWorkflow.PerfToolkitReader \
  tests/fixtures/profile-microsoft/upstream.perf.data
```

Local results used Linux x64, perf 7.3.6 and a self-contained .NET 10 worker.
Wall time is the median of four rounds. Peak RSS is the maximum over those
rounds. Every pair had byte-identical shared output.

| Input and common evidence | Raw bytes | Worker / perf wall time (ms) | Worker / perf peak RSS (MiB) | Shared output bytes | Worker / perf intermediate bytes |
| --- | ---: | ---: | ---: | ---: | ---: |
| Frame-pointer CPU fixture, 52 samples with exact identity, time and period | 22,932 | 183.5 / 24.5 | 52.5 / 17.4 | 1,987 | 5,124 / 14,610–14,612 |
| Local `cycles:u` DWARF capture, 105 samples with exact identity, time and period | 1,765,404 | 195.5 / 42.5 | 54.5 / 33.2 | 3,156 | 6,012 / 32,997–33,009 |
| Upstream fixture, 285 switches with exact CPU, time and previous/next TIDs | 172,700 | 201.2 / 18.0 | 53.3 / 17.3 | 6,804 | 13,812 / 212,701 |

The local hardware capture used `perf record -e cycles:u --user-callchains
--call-graph dwarf,16384 --no-buildid-cache -F 19` on the repository profile
workload built with debug information. Its SHA-256 was
`41ea4a1d2682183f7cdabd692bbaf5d5b396df9d27fed230773538fc38b5caf6`.
`perf script` resolved the leaf in 101 of those 105 samples. The worker
reported zero recorded address chains and flagged offline unwind data in
the capture. These trials qualify the compared fields on these inputs.
They leave stack, module, symbol and scheduler interval parity open.

## Linux scheduler reconstruction and offline symbols

The saved Linux scheduler analyzer uses the native perf sideband and
tracepoint decoder. It consumes nanosecond timestamps, FORK and EXIT
records, exec boundaries, loss records and decoded switch-out states.
The existing perf timeline remains available. The normalized scheduler
artifact records the observed process and thread generations, closed
intervals and completeness counts. A zero-time synthetic FORK establishes
snapshot membership and leaves the birth time unknown. An observed
leader exit describes the leader and does not establish process-group
termination. Reuse creates a new generation and closes the earlier
generation's eligibility for pairing. Exec also breaks the executing
thread's pairing eligibility. The CPU sample projection in the Microsoft
worker continues to expose recorded numeric identities.

A running interval requires consecutive matching CPU transitions. An
observed `R` or `R+` switch-out starts a ready interval. An observed
`S` or `D` switch-out followed by a wakeup supplies a blocked interval.
A matched wakeup and switch-in supplies both a ready interval and
wakeup latency. Wakeup latency excludes preemption-originated waits.
The Linux and ETW analyzers share checked duration validation. The
Linux analyzer qualifies timestamps independently. Across CPUs it
requires an explicit common monotonic clock. Older default-clock traces
can supply same-CPU pairs. Trace loss, rejected scheduler records,
clock conflicts and out-of-order input withhold interval measurements.
Open or ambiguous pairs contribute to incompleteness. Per-task recordings
can omit externally generated wakeups and do not establish full system
coverage. History imports the artifact with its source SHA-256.

For CPU recordings, `perf script --show-mmap-events` supplies the module
range, file offset, PID/TID, recorded clock and captured path for MMAP and
MMAP2. Inline Build IDs take precedence over a unique path match in the
trace's build ID table. A missing or ambiguous ID remains null. These
rows describe mapping events. Time-aware address lookup and symbol
resolution stay inside perf. The existing StackEvidence fields continue
to report resolved and unresolved frames.

```sh
CMakeWorkflow profile analyze RUN_DIRECTORY --symfs SYMBOL_ROOT
```

Mirror the recorded absolute ELF paths inside `SYMBOL_ROOT`, including
the dependency images needed to unwind through them. Perf
handles ELF symbols, split debug data in its supported layouts and DWARF
unwinding using the replay host's native backend. Offline replay disables
debuginfod and uses an isolated build ID cache and perf configuration.
The workload and debug files must match the capture's Build IDs. The
binary Toolkit worker keeps its raw addresses and records unavailable
module or symbol resolution for its own projection.

The dispatch-only Linux workflow requires a runner with tracefs access
and permission to record CPU-wide perf events. It uses a real workload to
verify positive running, blocked, ready and wakeup-to-switch-in intervals
and a separate DWARF capture to check matching and mismatched ELF Build IDs.
[Linux live workflow](../../.github/workflows/p11-linux-live.yml) · [perf script options](https://github.com/torvalds/linux/blob/master/tools/perf/Documentation/perf-script.txt)

Local NativeAOT replay imported the legacy timeline and the new scheduler
artifact from the upstream 285-switch fixture. Two running intervals
closed against observed identities. The wakeup-dependent fields were
unavailable. On a fresh CPU-clock DWARF capture, NativeAOT replay through
perf resolved and unwound the workload after its original ELF was moved
into the symbol root. Replacing only the workload's Build ID removed its
resolved symbols and preserved the sample count and raw trace digest.
The host denied tracepoint capture at `tracefs` and could not elevate
under `no_new_privs`. Live scheduler qualification remains open.

## Saved LTTng and Perfetto inputs

```sh
CMakeWorkflow profile import lttng TRACE.ctf NEW_RUN_DIRECTORY
CMakeWorkflow profile import lttng CTF_DIRECTORY NEW_RUN_DIRECTORY
CMakeWorkflow profile import perfetto TRACE.pftrace NEW_RUN_DIRECTORY
CMakeWorkflow profile analyze RUN_DIRECTORY
```

Import copies the raw file or CTF tree into a new run directory, verifies its
SHA-256 and publishes a capture record before analysis. Failed or unavailable
decoders leave the imported capture available for a later replay. These
commands analyze saved recordings. Capture creation and elevated live
qualification use their own workflows.

LTTng uses Microsoft LTTngPlugin 1.3.1 and LTTngCtfPlayback 1.2.3 in the same
isolated managed deployment as the binary perf reader. It reads the upstream
Trace Stats table and checks the total against a streaming SDK source cooker.
The CTF event projection includes observed event counts, event types,
decoded payload sizes and clock bounds. A positive discarded-event counter
marks the evidence partial. These counters are cumulative and sampled at
observed events, so the lost-event total remains unavailable. The binary
response limits projected event types to 2,048 and preserves the full totals.
The first qualification covers CTF 1.x captures that the plugin can decode,
in its ZIP-as-CTF or directory forms. CPU samples, scheduler intervals, task
lifetimes and symbolization remain unavailable in the CTF projection.
[Microsoft LTTng source](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/LTTngCds/LTTngDataSource.cs)

For Perfetto, install the upstream v51.2 `trace_processor_shell` in
`perfetto/` beside the CLI or Host executable. The integration runs fixed
queries over the processor's tables in a fresh child process with a
deadline. It opens no listener and uses no trace-provided SQL. CI verifies
the Linux x64 binary's SHA-256 before exercising the real fixtures. The
Microsoft WPA plugin's Windows shell and HTTP pipeline have separate
deployment requirements.
[Perfetto Trace Processor](https://perfetto.dev/docs/analysis/trace-processor) · [Microsoft plugin architecture](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/PerfettoCds/Architecture.md)

Perfetto evidence includes observed process and thread identities as counts,
track slices, native perf samples, callsite coverage, stack-map Build ID
coverage and non-idle scheduler aggregates. Native running, ready and sleep
durations come from finite rows in the upstream `sched` and `thread_state`
tables. Slice counts and nanosecond sums have separate metric names. The
adapter leaves wakeup latency unavailable. Known trace loss withholds
duration sums. The processor's `perf_samples_skipped` counter qualifies CPU
samples separately from scheduling. This projection exposes counts of process
and thread identities and stack metadata coverage. Lifetime reconstruction,
target attribution and resolved frame evidence remain unqualified.
[Perfetto table definitions](https://perfetto.dev/docs/analysis/sql-tables) · [Perfetto health indicators](https://github.com/google/perfetto/blob/v51.2/src/trace_processor/storage/stats.h)

### Common analytical projection

`analysis.json` includes additive `traceEvidence` v1 for saved traces.
It binds raw path and digest to the capture ID and carries analysis domain,
method, scope, clock, per-measurement state, value, unit, and an optional
artifact link. Existing perf and ETW CPU and scheduler outputs project into
that schema alongside the new formats. The producer's method and measured
scope define which values can be compared. A valid observed zero is a JSON
number. An unavailable or failed value is null. Partial values remain in
analysis evidence. History verifies imported trace and sidecar provenance
before indexing observed LTTng and Perfetto values under separate backend
metric names. Existing History method identifiers and recovery artifacts
retain their contracts.

### LTTng / Perfetto qualification follow-up

The scheduler-capable CTF worker reuses the Linux scheduler reconstruction
for observed task generations, switches and wakeups. Missing exec identity is
rejected rather than silently bridging an unknown lifetime. Perfetto target
ready and sleep measurements use finite `thread_state` rows for the unique
recorded UPID; open intervals and unmatched wakeups mark scheduling partial.
Perfetto projects recorded symbol rows with their symbol-set identity,
function name and source location from the pinned processor. This evidence
is not proof of external ELF/DWARF symbol resolution. LTTng scheduler-only capture does not
provide CPU sampling or symbolization: those remain unsupported for that
capture mode, not observed zeros.

The `P11 Linux LTTng and Perfetto live acceptance` dispatch workflow requires
an administrator-provisioned `cmwf-tracefs` runner with an accessible LTTng
kernel session daemon, tracefs and pinned Perfetto binaries. It captures a
real target with timer wakeups, checks target attribution and positive
intervals, replays the saved trace and imports the normalized artifact into
History. It must pass before claiming live qualification. The existing
perf and ETW qualification requirements and legacy cutover are unchanged.
No live results are asserted by this change.
