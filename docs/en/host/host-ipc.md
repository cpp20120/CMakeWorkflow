# Local Host IPC

> **Language / Язык:** [English](host-ipc.md) · [Русский](../../ru/host/host-ipc.md) · [Index](../README.md)

The Doctor/Fix contract below was introduced on 2026-10-30. The current Host also exposes workflow operations and
history capabilities; negotiate `initialize.capabilities`
and see the [Host operations](#additional-workflow-and-history-capabilities). Installed older binaries may differ.

`CMakeWorkflow host serve` hosts the existing `ToolingService` over local JSON-RPC. Both the CLI client and the VS Code
client can connect to the same process. Fix delegates installation to the existing ToolingService. Workflow execution,
profiling and campaigns also expose typed Host entry points. There is no second scheduler, HTTP listener or new history
store.

## P10.A — persistent daemon lifetime

The endpoint-based CLI `host serve` runs the existing RPC server inside the .NET
Generic Host. The process owns the hosted service and its cancellation/drain
lifetime; the existing HostServer still owns clients, the durable coordinator
and endpoint cleanup. The `Listening` diagnostic (or a successful RPC
handshake), not Generic Host startup, establishes listener readiness.

- Ctrl+C, Generic Host shutdown signals and the CLI cancellation token initiate
  the existing shutdown/drain path. The Generic Host shutdown timeout is disabled
  to retain the existing cleanup contract; an external service manager may still
  impose a hard deadline.
- Startup/listener failures propagate to the CLI. All added logging goes to
  stderr; `CMAKEWORKFLOW_HOST_LOG_LEVEL` accepts a .NET LogLevel name (default
  `Information`). This controls Generic Host logging, not legacy HostServer
  diagnostics. No workspace appsettings or user secrets are loaded.
- `host serve --stdio`, `host bridge`, and embedded `HostServer.RunAsync`
  retain their previous lifetime contracts. There are no wire, ledger, or
  scheduler changes. Resource governance and service installation are separate
  follow-up phases.

Run `dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release -- --host-lifecycle-tests`
for the managed endpoint lifecycle/collision check.

## P10.B: optional Host resource governance

Set `CMAKEWORKFLOW_HOST_CPU_BUDGET` (positive integer) before starting a persistent `host serve --endpoint`.
Without it, the existing scheduling behavior is unchanged. `CMAKEWORKFLOW_HOST_BUILD_PARALLELISM` defaults to 1;
`CMAKEWORKFLOW_HOST_QUEUE_PERMITS` defaults to 256 (0 disables waiting). These values are read once at startup.
For example, with budget 12 and build parallelism 4, a workflow requesting `jobs=2` reserves 8 permits;
a workflow requesting `jobs=1` reserves 4. A process-domain workflow reserves the entire budget. Both resume paths
use their existing serial node scheduler. The CMake build/invoke and CTest command arguments carry an explicit
`--parallel` limit before execution and action-cache key creation. This is a cooperative policy, not CPU/RAM isolation;
custom targets, arbitrary executables, configure-time tools, profiler extensions, other Hosts and standalone CLI
processes can exceed it. Do not use it as a sandbox or assume it preserves benchmark conditions.

The FIFO queue is in memory and bounded by pending permits, not request count. `accepted_not_dispatched` plus
`IsScheduledOnHost` covers waiting operations; disconnect does not cancel them. Oversized new demands are refused
before durable admission. Queue overflow can occur after admission and returns `host_resource_queue_full`; inspect
by the original request ID and repeat that exact request when capacity is available. A concurrent duplicate may
already have observed acceptance. Cancellation of a queued operation persists `cancel_requested` and releases
its waiter without authorizing dispatch; no synthetic terminal report is manufactured. A Host restart loses queue
order, not acceptance. Re-submit the exact accepted request to schedule it again; never retry uncertain dispatches.
The lease spans the executor, including cleanup. Private stdio and embedded Hosts retain their original behavior.

See [Daemon management (P10.C)](daemon-management.md) for read-only status, metrics and service-manager examples.

## Durable profiling replay (opt-in)

`profileReplay/prepare` validates the saved baseline/candidate evidence and writes a commit-once
schema-v2 manifest containing serial `profile_snapshot` nodes (no CMake rebuild). Each
node pins the original absolute executable, argv, working directory and SHA-256,
which are rechecked before and after capture. The Host does not profile at prepare time.

Use the returned `manifest` and `manifestSha256` with `workflow/start`, a fresh
`resultsDirectory` and a stable `clientRequestId`. Inspect/reconnect through
`operations/find/get/events`; use `workflow/recoveryInspect` and explicit reconciliation
for interrupted passes. **A running/uncertain capture must never be auto-retried.**
After the capture workflow succeeds, invoke `profile/analyze` on its run directory
(the analysis step is separately repeatable, not part of the durable DAG).
The older `profile/replay` method is still connection-scoped and should not be
confused with the durable preparation/start path.

## Additional workflow and history capabilities

Besides Doctor and explicit Fix, newer Host builds negotiate a wider method set in
`initialize.capabilities`. Methods include `context/inspect`, `target/resolve`,
`workflow/plan`, `workflow/start`, `workflow/recoveryInspect`, `workflow/reconcile`,
`workflow/resume`, `workflow/resumeExecute`, `runs/get`, `operations/find`,
`operations/get`, `operations/cancel` and `operations/events`. The
[Host read API](host-read-api.md) lists operation pages, verified reports, artifacts
and History endpoints, including `history/runsPage`. For workspace History policy,
indexing status and retry, see [durable History indexing](../sdk/workflow-authoring-api.md#durable-history-indexing).

### Benchmark recipes through the durable workflow API

`benchmark/prepare` is a separate typed, versioned Benchmark recipe endpoint. It accepts `requestId`, `outputPath` and
`recipe`, returns the committed
`manifest` and `manifestSha256`, and never starts execution. See the exact
[Benchmark contract](../workflows/recipes.md#host-and-editor-contract). Its output can be planned and then explicitly submitted to
the existing `workflow/start`.

New typed recipes use `profileRecipe/prepare`, `testMatrix/prepare`,
`buildMatrix/prepare`, and `benchmarkMatrix/prepare`. Their independent DTOs, path rules and graph semantics are
in [the recipe guide](../workflows/recipes.md#host-preparation-for-new-recipes).

### Profiling through the durable workflow API

`profile/prepare` accepts a **typed profile configuration**, returns a generated
`manifest` path and its `manifestSha256`, and does not execute processes. Its
`requestId` is 32 hexadecimal characters; repeating the same request with the same contents returns the same file, while
changed contents are rejected. All paths must be absolute and within the workspace negotiated at `initialize`.

Pass the returned manifest and hash to the existing `workflow/start` with a **stable** `clientRequestId`, a positive
`jobs` count, and a unique, workspace- owned run directory. Then use `operations/find/get/events/cancel` as for any
other durable workflow. The Host supplies `ProfileWorkflowExecutor` for both initial execution and explicit
recovery/resume. After a successful capture,
`profile/analyze` processes its saved run directory and returns the path to
`analysis.json`. Analysis is re-runnable but **not** a durable operation: if its RPC request is interrupted, inspect the
artifacts before invoking it again.

This is an explicit prepare → start → observe → analyze pipeline, not a second scheduler. `profile/replay` and
project-specific campaigns have separate connection-scoped Host methods; their CLI entry points remain available.

The application operation API uses durable operation identifiers and explicit cancellation/reconnection semantics. **Do
not** treat connection loss as implicit cancellation of a running workflow or infer completion from a dropped
notification. Inspect operation state or persisted reports after reconnecting. The older Doctor/Fix service described
below has a different, connection-scoped lifecycle. For exact DTOs and request contracts, use the
current [Host sources](../../../src/CMakeWorkflow.Host//)
and [typed client](../../../src/CMakeWorkflow.Client//) rather than manufacturing JSON.

## Typed profiling, native targets and DagFlow campaigns

The local Host exposes the following typed endpoints (the request is one JSON object in the JSON-RPC positional
parameters array, as with existing methods):

| Area              | RPC methods                                                                          | Lifetime                                                                          |
|-------------------|--------------------------------------------------------------------------------------|-----------------------------------------------------------------------------------|
| Benchmark recipe  | `benchmark/prepare`                                                                  | Commit-once manifest preparation; execute through durable `workflow/start`        |
| Profiling         | `profile/prepare`, `profileReplay/prepare`, `profile/analyze`, `profile/renderHistorical`, `profile/replay` | Both prepare methods commit immutable manifests; analysis, rendering and immediate replay are connection-scoped |
| Native targets    | `target/prepare` (`build`, `invoke`, `run`, `sequence`)                              | Metadata-only; execute through durable `workflow/start`                           |
| DagFlow campaigns | `dagflow/mutation/run`, `dagflow/weakMemory/run`                                     | Connection-scoped                                                                 |
| Fuzz              | `dagflow/fuzz/seed`, `dagflow/fuzz/run`, `dagflow/fuzz/triage`, `dagflow/fuzz/merge` | Connection-scoped                                                                 |
| History mutation  | `history/import`                                                                     | Connection-scoped; mutates the selected workspace-local SQLite catalog            |

For profiling or targets, request `profile/prepare` or `target/prepare`, check
`workflow/plan`, then send its **exact** `manifest` and `manifestSha256` to
`workflow/start` with a distinct `clientRequestId`, `jobs` and execution
`resultsDirectory`. The resulting `operationId` is durable, including across client disconnects. Use
`operations/find/get/events/cancel` and explicit reconciliation/resume. A prepared definition is not an accepted
execution.

`target/prepare` does not support the legacy `--prepared` CLI shortcut; it constructs build/run or interleaved build/run
DAG nodes with their normal build-verification rules. `invoke` remains explicit, including CMake utility and campaign
targets. Target arguments are arrays, never shell strings.

`profile/renderHistorical` takes `{ "runDirectory": "ABSOLUTE_HOST_PATH" }` for an existing DagFlow historical
campaign and publishes derived HTML, SVG and sampling summaries. The versioned response contains
`runDirectory`, `indexFile`, `samplingSummaryFile`, `framePointerSummaryFile` and `flamegraphCount`.
Cancellation may leave some derived files published. The typed entry is `Profiles.RenderHistoricalAsync`.

`profile/replay` is *not* yet a durable workflow operation: cancellation or connection loss can leave a partial replay
directory. Fuzz, mutation and weak-memory campaigns also use request-scoped cancellation and return typed status, exit
code and the available artifact directory; they are not resumed or retried automatically. Converting them into
host-owned durable operations requires a separate admission/checkpoint design; do not claim exactly-once execution or
treat a lost response as a successful run.

All Host input/output paths use the initialized workspace filesystem, including Remote SSH/WSL/container workspaces.
Absolute paths outside that workspace are refused. `initialize.capabilities` is authoritative; older binaries can lack
any individual endpoint.

## Build and use

From this repository:

```sh
dotnet build CMakeWorkflow.slnx -c Release
```

Linux/macOS, first terminal (keep it running):

```sh
host_dir=$(mktemp -d /tmp/cmwf.XXXXXX)
printf 'Host endpoint: %s/rpc.sock\n' "$host_dir"
dotnet src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll host serve --endpoint "$host_dir/rpc.sock"
```

Second terminal, substitute the endpoint printed above:

```sh
dotnet src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll host doctor \
  --endpoint /tmp/cmwf.XXXXXX/rpc.sock \
  --workspace "$PWD" --profile cmake --json
```

The directory must exist, be private (0700), and not itself be a symlink. Keep the socket path within 100 UTF-8 bytes.
The server refuses an occupied/stale endpoint; it never unlinks an existing socket to take ownership. Ctrl+C stops the
Host and removes its socket. After an ungraceful crash, remove the stale socket only after verifying no Host owns it, or
choose a new private directory.

Windows PowerShell, first terminal:

```powershell
dotnet src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll host serve --endpoint '\\.\pipe\cmakeworkflow-demo'
```

Second terminal:

```powershell
dotnet src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll host doctor `
  --endpoint '\\.\pipe\cmakeworkflow-demo' `
  --workspace "$PWD" --profile cmake --json
```

Named pipes use `PipeOptions.CurrentUserOnly`. An exclusive lock prevents another Host from joining the same pipe name.
No TCP transport is exposed.

Doctor supports repeatable `--profile`, optional absolute or CLI-resolved
`--install-dir`, and `--json`. Exit codes are 0 for all requested tools found, 2 for missing tools, 1 for errors and 130
for cancellation. JSON output is the existing `ToolingPlan` schema v1; progress and diagnostics go to stderr.

## VS Code

Build/install this checkout of the extension, then configure its CLI executable or `dotnet` plus DLL prefix arguments to
a build containing `host serve`. Use **CMakeWorkflow → Workflow → … → Tools & Environment → Host Doctor (IPC Preview)**,
or the command palette command **CMakeWorkflow: Host Doctor (IPC Preview)**.

With `cmakeWorkflow.hostEndpoint` empty, the extension lazily launches a private Host for the selected workspace folder.
Repeated checks reuse that process and open fresh RPC connections. Its endpoint appears in the CMakeWorkflow output; CLI
clients can connect to that endpoint while the Host is running.

Set the resource-scoped `cmakeWorkflow.hostEndpoint` to connect to a manually started Host instead. The extension never
stops an external Host. **Stop Local Host**, folder removal, configuration changes and extension disposal clean up
extension-owned processes/connections. The Host runs where the workspace Extension Host runs (SSH, WSL or container).
Untrusted workspaces cannot start Doctor or connect to a Host through this command.

The existing Doctor and Install Tools commands remain available. There is no automatic probe on extension activation or
automatic installation. Probe readiness means presence and version, not compiler feature support or profiling
permissions. Host Doctor offers **Fix Missing Tools** when tools are missing. You can also use **CMakeWorkflow: Fix
Tools (Host)** in the same menu. Both paths show a fresh plan and require **Fix Tools** confirmation before applying it.

After successful installation and verification, the extension saves
`cmakeWorkflow.toolingInstallDirectory` for that workspace folder and prepends it to PATH for subsequent CLI/owned-Host
child processes. Global PATH and shell files are untouched. Existing CMake trees retain their recorded CMake/compiler
identity; Fix does not silently migrate their toolchains. An external Host retains its own startup environment;
Doctor/Fix receive the selected install directory explicitly.

## Protocol v1

Transport: StreamJsonRpc 2.26.150 with `HeaderDelimitedMessageHandler` and
`SystemTextJsonFormatter`; TypeScript uses vscode-jsonrpc 10.0.0. UTF-8 JSON-RPC 2.0 frames have `Content-Length`
headers. Arguments are positional, e.g.:

```json
{"jsonrpc":"2.0","id":1,"method":"initialize","params":[{"protocolVersion":1,"workspaceDirectory":"/absolute/workspace"}]}
```

| Method                          | Request                                                                       | Response                                                                          |
|---------------------------------|-------------------------------------------------------------------------------|-----------------------------------------------------------------------------------|
| `initialize`                    | `protocolVersion`, existing absolute `workspaceDirectory`                     | protocol version, process ID, workspace, capabilities, supported tooling profiles |
| `tooling/doctor`                | `operationId`, `profiles` array, nullable absolute `installDirectory`         | existing `ToolingPlan` v1                                                         |
| `tooling/progress` notification | `operationId`, consecutive `sequence` starting at 1, `stage`, nullable `tool` | none                                                                              |

Progress stages are `started`, `tool_checked`, `finished`. A `tool_checked` event contains the existing `ToolStatus`
DTO. No successful result is accepted by the TypeScript client without final progress. `$/cancelRequest` is supported by
the RPC libraries. The TypeScript client additionally closes its connection on cancellation/timeout; disconnect cancels
active probes. The Host drains probe cleanup before disposing its session. Doctor operations are not durable:
reconnect starts a new explicit Doctor check; no operation is automatically resumed or retried.

The handshake must precede tooling requests. A connection cannot change its workspace. The Host never mutates
process-wide current directory or environment. At most 16 clients are active, with one probe at a time per connection.
Progress is scoped to the requesting connection and operation ID. This is local same-user IPC, not a sandbox for hostile
clients or repository-controlled executables.

## NativeAOT and tests

The public RPC interface uses source-generated PolyType target metadata and StreamJsonRpc proxies. JSON DTOs and RPC
error data have `JsonSerializerContext`
metadata. Formatter options explicitly match that context. The protocol avoids RPC marshalable objects and generic RPC
streams/progress objects.

```sh
dotnet run --project tests/CMakeWorkflow.Host.Tests
dotnet run --project tests/CMakeWorkflow.Tooling.Tests
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 \
  -o out/host-native -p:TreatWarningsAsErrors=true
```

From the extension repository, set the path to that actual native executable:

```sh
CMAKEWORKFLOW_HOST_TEST_BINARY=/absolute/path/to/CMakeWorkflow npm test
npm run package
```

Without that variable the real CLI/Host integration test is explicitly skipped; mock IPC, protocol and UI lifecycle
tests still run. The integration test covers C# and TypeScript clients, multiple workspaces, incompatible handshake,
unknown profile, reconnect, endpoint collision and cleanup. On Unix it also cancels an actual slow probe and checks that
its PID exits. It never installs packages. Fix unit tests use fake installers/runtimes for success, failure,
stale/expired/foreign plans, repeated application, concurrency, cancellation and disconnect. Native IPC Fix tests use
`--pm none --no-fallback`, so they cannot install packages or download releases. The runner CI includes Host session/IPC
checks on its existing OS matrix. Windows/macOS runtime and packaging must be verified on those platforms; Linux results
do not establish that they pass.

## Explicit Fix contract

Read-only preview (no installation):

```sh
CMakeWorkflow host fix --endpoint ENDPOINT --workspace "$PWD" --profile native --dry-run --json
```

Explicitly authorize the current plan:

```sh
CMakeWorkflow host fix --endpoint ENDPOINT --workspace "$PWD" --profile native --yes --json
```

Without `--yes`, Fix prints a plan only (exit 2 when tools are missing; dry-run exits 0). Optional
`--pm auto|none|apt|pacman|dnf|brew|winget`, `--no-fallback`
and `--install-dir DIR` use existing provisioning policies. `--pm none --no-fallback`
permits verification/manual diagnostics only. With `--yes`, the plan is also printed to stderr; stdout with `--json`
contains only the final FixResult. The CLI prints environment guidance but does not modify your parent shell's PATH.

Additional negotiated capabilities (protocol remains v1):

| Method                             | Request                                                                                                 | Response                                                                                     |
|------------------------------------|---------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------|
| `tooling/planFix`                  | `profiles`, nullable absolute `installDirectory`, `packageManager` enum string, `allowFallback` boolean | `schemaVersion:1`, `planId`, `expiresAt`, `plan`                                             |
| `tooling/applyFix`                 | `operationId`, `planId`                                                                                 | `schemaVersion:1`, `status`, nullable `installation`, nullable `verification`, `diagnostics` |
| `tooling/fixProgress` notification | `operationId`, ordered `sequence`, `stage`, nullable `tool`, nullable `message`                         | none                                                                                         |

Progress stages: started, package_index, package_install, verified_release, tool_ready, tool_failed, verifying,
finished. ToolingResult and ToolingPlan are reused for installation and verification. Result status is succeeded,
failed, canceled, plan_changed or busy. Success requires both successful installation and a ready post-install plan.
Expired, foreign and consumed IDs are RPC errors.

Plans are connection-bound, single-use, expire after ten minutes, and each new plan replaces the previous one on that
connection. Host retains the plan; clients cannot supply installation commands. Immediately before execution Host
re-probes and compares the complete logical plan under the installation lock. A changed plan is rejected before any
installation. A CLI preview followed by a separate CLI
`--yes` invocation creates a new plan: `--yes` authorizes that current plan, not a saved preview token. Package versions
and release artifacts are not pinned by this logical-plan mechanism; the package manager/release source still selects
them.

A per-user file lock serializes Fix across Host processes, plus an in-process gate. Native package-manager locks remain
authoritative. Older direct `tooling setup`
commands do not participate in the Host lock. Busy attempts do not queue or retry; review a new plan later.

Hosts that advertise `tooling/linuxManaged` accept an optional `resolutionPolicy` on `tooling/doctor` and
`tooling/planFix`. The values are `AllowSystem` and `ManagedOnly`. The managed plan includes pinned release
identities and uses the existing connection-bound approval. See
[Host preparation](../../host/HOST_PREPARATION.md#pinned-linux-tooling).


Linux package installation uses `sudo -n`; Host does not collect passwords or run permanently as root. If authorization
is unavailable, diagnostics tell you to install the reviewed packages in a terminal and check again. Manual-only tools
remain explicit failures. Automatic elevation/UAC prompting is not added here.

**Cancellation/disconnect is interruption, not rollback.** Active installer processes use the existing runtime's
cancellation behavior. Host attempts a bounded post-check even after a failure or cancellation, but a disconnected
client or a forcibly stopped Host may not receive/save a result. Closing VS Code, removing a folder or changing Host
configuration can interrupt its owned Host. Keep it open during Fix. If the result is lost, run Doctor before attempting
another Fix; never infer that installation succeeded or automatically retry it. This slice does not provide durable
installation operations, recovery journals or resume-after-crash.

## Experiment staging on Linux

A Linux Host advertises `experiment/stage`. The request contains
`experimentId`, `sourceSnapshotId`, `manifestSha256`, the UTF-8 `manifest`
as a JSON string, and `files` containing `path` and `base64` fields. IDs and
hashes use uppercase SHA-256 hexadecimal. The Host validates paths and
contents, then publishes the exact manifest in the initialized workspace
alongside the materialized source. An identical request can be repeated
after an interrupted response. The receipt returns the absolute Host
manifest path and both verified digests. The SDK exposes this as
`client.Workflows.StageExperimentAsync`. Workflow preflight and admission
remain separate calls. See [Git experiments](../workflows/experiments.md).
