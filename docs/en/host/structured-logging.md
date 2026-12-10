# P10.E: Host diagnostic logging

Persistent `host serve`, private stdio Host and the embedded local Host use `ILoggerFactory`.
The persistent CLI borrows its Generic Host factory. The stdio CLI and default `LocalDeveloperHost.OpenAsync`
own one factory per server lifetime, disposed after server drain. Raw `HostServer.RunAsync(endpoint, ct)`
and `HostServer.RunStdioAsync(input, output, ct)` do not configure providers and use null logging.
Callers can supply a factory to `HostServer.RunAsync(factory, endpoint, ct)`,
`HostServer.RunStdioAsync(factory, input, output, ct)` or
`LocalDeveloperHost.OpenAsync(factory, workspace, ct)`; they retain ownership until shutdown.
Use `NullLoggerFactory.Instance` to suppress diagnostics in an embedded consumer.
A directly constructed `DurableExecutionCoordinator` without a factory uses null logging.

## Console configuration

```sh
CMAKEWORKFLOW_HOST_LOG_LEVEL=Debug \
CMAKEWORKFLOW_HOST_LOG_FORMAT=json \
CMakeWorkflow host serve --endpoint "$XDG_RUNTIME_DIR/cmw/rpc.sock" 2>host.log
```

`LOG_LEVEL` is a `Microsoft.Extensions.Logging.LogLevel` (default Information).
`LOG_FORMAT` is `simple` (default) or `json`. Invalid values fail configuration before listening.
Both console formatters include UTC timestamps and scopes; all levels go to stderr.
Windows SCM may additionally register its Event Log provider. JSON applies to the console provider only.
Caller-supplied factories use the caller's own filters, providers and formatting; providers must not throw
from logging or scope callbacks and must not write text into a binary RPC output stream.

## Event IDs and semantics

| Range | Category | Evidence |
| --- | --- | --- |
| 1000–1001 | PersistentHostService | Generic Host service lifetime |
| 1010–1017 | HostServer / StdioHostServer | Transport listener, connection/session and drain observations |
| 1100–1107 | DurableExecutionCoordinator | Reservation, duplicate, queue refusal, executor entry/return, cancellation, failure, history recovery |
| 1200–1204 | WorkflowRunner | Recovery refusal, provenance unavailable, node start/result and infrastructure failure |

An operation scope carries `WorkspaceId`, `OperationId` and `Domain` across the coordinator and CMake runner;
node events additionally carry `NodeId`. The worker-return event does not imply a verified terminal result.
Windows listener-start logging does not establish that the pipe has accepted a connection; use RPC readiness.
History recovery intentionally logs only the exception type. Other diagnostic exceptions may contain paths or
user-controlled messages: protect diagnostic logs as workspace data. No manifest contents or child streams are
added as structured properties by this change.

## Boundary

This migration covers Host transport, coordinator and durable CMake runner diagnostic call sites.
The direct non-Host workflow CLI preserves its legacy progress text when no logger is supplied.
Other CLI commands, tooling/campaign diagnostics, process stdout/stderr, verified reports, durable event
journals, RPC notifications and metrics are not converted into application logs. In particular logs do not
become evidence for dispatch, cancellation, recovery or finalization. No RPC or storage schema changes.
P10.F places the Generic Host, environment binding, built-in console providers and CLI serving composition in `CMakeWorkflow.Hosting`. The Host runtime receives typed policy and logging abstractions.

`--host-status-tests` now also checks structured operation identity and log-level filtering using an injected
provider. Existing daemon acceptance and NativeAOT matrix remain required. A real external provider/exporter
and service-manager logging deployment still require integration validation.
