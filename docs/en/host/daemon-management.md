# P10.C: Daemon management

The existing persistent `host serve --endpoint` remains a foreground process supervised by Generic Host.
There is no second process, HTTP listener, discovery service or new durable storage format.

## Read-only observation

Use the existing same-user endpoint and initialize against an existing workspace:

```sh
CMakeWorkflow host status --endpoint "$XDG_RUNTIME_DIR/cmw/rpc.sock"
CMakeWorkflow host queue --endpoint "$XDG_RUNTIME_DIR/cmw/rpc.sock" --json
CMakeWorkflow host resources --endpoint "$XDG_RUNTIME_DIR/cmw/rpc.sock"
```

All three `--json` forms return the same schema-version-1 `HostDaemonStatus`. The negotiated capability is
`host/status`; request is `{ "schemaVersion": 1 }` as one positional argument. The .NET SDK exposes
`client.GetHostStatusAsync(ct)`. Older Hosts without the capability are refused without issuing the method.
A successful RPC is evidence that the endpoint currently serves requests, not a future readiness guarantee.

The snapshot is Host-wide and contains opaque workspace and operation IDs, domain, requested permits and
`waiting`/`executing` observations. It includes no manifest paths, environment or arguments. It uses the
existing same-user trust boundary; it is not an IAM API. Private and embedded Hosts with a coordinator also
advertise the method, with resource governance disabled unless configured. History recovery is not included.
`waiting` may include an already granted lease before the worker enters the executor; `executing` includes
validation and cleanup. Entries are sorted by identity, not FIFO position. Counts and entries are sampled
independently, and neither is durable recovery or quiescence evidence. Read `operations/get` and the existing
verified report APIs for durable state. An accepted but unscheduled operation is not in this snapshot.

With governance enabled, the `CMakeWorkflow.Host` Meter exposes observable instruments:

| Instrument | Meaning |
| --- | --- |
| `cmwf.host.cpu.capacity` | Configured cooperative permit budget |
| `cmwf.host.cpu.available` | Currently available permits |
| `cmwf.host.cpu.queued` | Queued permits (not operation count) |
| `cmwf.host.leases.acquired` | Successful limiter leases |
| `cmwf.host.leases.failed` | Failed limiter leases |

An in-process MeterListener or compatible metrics collector can observe these; no exporter or network port
is installed by this increment. NativeAOT diagnostics transport availability depends on publish configuration.

## Managed service deployment (P10.G)

The `host service` commands register the **already published executable** with the native service manager. They do
not create another RPC endpoint, change execution identity, install SDKs, copy a running binary, remove workspaces,
CAS or ledger data, or replay durable operations. Publish each NativeAOT (or framework-dependent apphost) bundle
into a stable versioned directory with its worker files before registering it. Run the operator CLI under the
appropriate deployment identity:

```text
CMakeWorkflow host service plan --executable ABSOLUTE_EXECUTABLE --cpu-budget 4 --build-parallelism 2 --queue-permits 8
CMakeWorkflow host service install --executable ABSOLUTE_EXECUTABLE --cpu-budget 4 --build-parallelism 2 --queue-permits 8 --yes
CMakeWorkflow host service status
CMakeWorkflow host service stop --yes
CMakeWorkflow host service start --yes
CMakeWorkflow host service restart --yes
CMakeWorkflow host service upgrade --executable NEW_ABSOLUTE_EXECUTABLE --cpu-budget 4 --build-parallelism 2 --queue-permits 8 --yes
CMakeWorkflow host service uninstall --yes
```

`plan` prints the definition and endpoint without touching the service, files or manager. Mutation explicitly
requires `--yes`. Install registers and starts the service, with startup at user login on Unix or automatic SCM
startup on Windows. The manager's status is **not** RPC readiness; use the printed endpoint with `host status`
from the same build identity. The optional typed resource flags are passed as literal `host serve` arguments and
override the environment resource budget as a unit (without them the environment configuration remains unchanged).
They are not accepted by private `--stdio` Hosts. Continue to configure compiler/toolchain environment and the
workspace catalog for the actual service identity, not for the admin who registers the service.

Linux uses a systemd user unit at `$XDG_CONFIG_HOME/systemd/user/cmakeworkflow.service` (default `~/.config`),
with the manager-owned `%t/cmw/rpc.sock`. Use a working user manager and its `XDG_RUNTIME_DIR`. macOS uses the
current GUI user's `~/Library/LaunchAgents/org.cmakeworkflow.host.plist` and private `~/.cmw/rpc.sock`.
Windows uses the `CMakeWorkflow` SCM name and `\\.\pipe\cmakeworkflow-daemon`. For Windows, run registration
from an authorized administrator console and add `--account DOMAIN\build-user` (or `.\build-user`) to install.
The dedicated non-elevated build account must already exist, have the appropriate **Log on as a service** rights,
read/execute the installed bundle and own its tools/workspaces. PowerShell's credential prompt supplies credentials
only to SCM; the password is not a CLI argument or environment value. Built-in SYSTEM/service identities are refused;
operators must ensure the chosen account is not an administrator. The same-user IPC boundary is unchanged.

The managed definition/description identifies registrations created by this command. Existing manually installed
or unrelated registrations are refused rather than overwritten. Unix upgrades retain a `.previous-*` definition
and switch the executable only after manager stop; Windows changes the SCM binary path after stop while preserving
its configured account. Keep the prior bundle for an explicit rollback (`upgrade --executable OLD ...`). Do not
retry blindly after a failed or interrupted manager operation: inspect manager status, the RPC endpoint, and the
saved operation identities. A service-manager stop deadline or hard kill is not quiescence. Uninstall stops and
removes only the managed registration; bundles, backups, logs, workspace state and CAS are not deleted.

Automatic **startup** is separate from failure recovery. The generated definitions deliberately retain `Restart=no`
and `KeepAlive=false`; SCM recovery is not auto-configured. This is a conservative default because an interrupted
process may leave an occupied/stale endpoint and uncertain external effects. Recovery never unlinks arbitrary
sockets or automatically replays dispatched work. Explicit stop/start after inspection is supported. Administrator
service-account and manager policy changes remain explicit.

The platform-native manual equivalents below remain useful when deploying outside the managed registration CLI;
manual registrations are intentionally not adopted automatically.

## Linux: systemd user unit

Save as `~/.config/systemd/user/cmakeworkflow.service`, adjusting the executable path and budget.
Use a private endpoint directory. The systemd runtime directory is created with mode 0700. Type=simple
intentionally does not promise that Generic Host startup means the socket is bound.

```ini
[Unit]
Description=CMakeWorkflow persistent build Host

[Service]
Type=simple
RuntimeDirectory=cmw
RuntimeDirectoryMode=0700
Environment=CMAKEWORKFLOW_HOST_CPU_BUDGET=12
Environment=CMAKEWORKFLOW_HOST_BUILD_PARALLELISM=4
Environment=CMAKEWORKFLOW_HOST_QUEUE_PERMITS=256
ExecStart=%h/.local/bin/CMakeWorkflow host serve --endpoint %t/cmw/rpc.sock
KillMode=mixed
TimeoutStopSec=infinity
Restart=no

[Install]
WantedBy=default.target
```

```sh
systemctl --user daemon-reload
systemctl --user enable --now cmakeworkflow.service
systemctl --user stop cmakeworkflow.service
```

The normal stop signals the Host so it can cancel and drain its children. Manual hard kills or service-manager
termination can leave uncertain operations and stale endpoints. Inspect ownership before removing a stale
socket; never unlink an occupied endpoint automatically. This manual example does not install a managed registration; use `host service install` above for that lifecycle.

## macOS: launchd LaunchAgent

Create a persistent private short socket directory (for example `mkdir -m 700 "$HOME/.cmw"` only if absent;
verify owner and mode), and a per-user plist in `~/Library/LaunchAgents`. Replace the absolute executable
and socket paths. `RunAtLoad` starts it at login; `KeepAlive=false` avoids automatically restarting uncertain work.

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>org.cmakeworkflow.host</string>
  <key>ProgramArguments</key><array>
    <string>/ABSOLUTE/PATH/CMakeWorkflow</string>
    <string>host</string><string>serve</string><string>--endpoint</string>
    <string>/Users/YOUR-USER/.cmw/rpc.sock</string>
  </array>
  <key>EnvironmentVariables</key><dict>
    <key>CMAKEWORKFLOW_HOST_CPU_BUDGET</key><string>12</string>
    <key>CMAKEWORKFLOW_HOST_BUILD_PARALLELISM</key><string>4</string>
  </dict>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><false/>
</dict></plist>
```

Load with `launchctl bootstrap gui/$(id -u) ~/Library/LaunchAgents/org.cmakeworkflow.host.plist`.
Stop/unload with `launchctl bootout gui/$(id -u)/org.cmakeworkflow.host`. OS stop deadlines may interrupt drain;
use existing recovery inspection before retrying uncertain effects.

## Windows: SCM lifetime

The persistent CLI integrates `Microsoft.Extensions.Hosting.WindowsServices` when actually running as a
Windows service. Interactive invocations retain ConsoleLifetime. Configure the SCM service name `CMakeWorkflow`
and an absolute executable command line such as:

```text
"C:\Tools\CMakeWorkflow.exe" host serve --endpoint \\.\pipe\cmakeworkflow-daemon
```

Use a dedicated **non-elevated build user** with its own tools/workspaces. The pipe remains `CurrentUserOnly`;
clients must run as that same identity with compatible privilege. Do not register this arbitrary-code execution
Host as LocalSystem or expose it across users. SCM registration, account credentials and service environment
are administrator deployment tasks; the managed CLI above prompts for the dedicated account's credential. In an interactive developer environment the
foreground Host is simpler. Service stop deadlines, Event Log access, account/profile environment, named pipe
access and NativeAOT service behavior require live Windows acceptance; no parity is implied by managed build.

## P10.D: External daemon acceptance

The existing `--host-lifecycle-tests`, `--host-resource-tests` and `--host-status-tests` cover the in-process
lifetime, governor, cancellation, queue overflow, duplicate request identity and status RPC. The external suite
runs the same scenarios against an independently launched CLI executable, with real C++/Ninja builds and no
fault-injection-only server code. Use a shell with CMake >= 3.26, Ninja, a C++ compiler and the .NET 10 SDK;
Windows requires the configured compiler developer environment. On macOS use a physical, short TMPDIR.

```sh
dotnet build CMakeWorkflow.slnx -c Release -warnaserror
dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release --no-build -- \
  --host-daemon-acceptance src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow
dotnet publish src/CMakeWorkflow -c Release -r linux-x64 -o out/native -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release --no-build -- \
  --host-daemon-acceptance out/native/CMakeWorkflow
```

Adjust RID and executable suffix for the platform. CI runs both executable variants on each existing RID.
The external suite verifies two overlapping build invocations in independent workspaces, a third queued build,
its exact retry, a canceled process waiter, external status CLI output, recorded `--parallel 2` in verified
reports, permit release and once-only effects. This is not a measurement of compiler CPU usage.
It also tests a hard stop, fresh endpoint and explicit same-ID retry of a durably accepted queued operation;
interrupted dispatched work is not automatically replayed or declared quiescent. A clean Unix SIGTERM stop
must cancel and finalize the active process, retain the undispatched request, remove the owned socket and
allow restart at that endpoint. Windows SCM graceful stop is intentionally not simulated by Process.Kill.

### Live service-manager qualification (deployment-specific)

The ordinary hosted CI lifecycle gate checks rendering, argument preservation, ownership refusal and the registration
state machine with a controlled manager, and P10.D tests the actual managed/NativeAOT foreground daemon.
The separate [P10 native service deployment](../../../.github/workflows/p10-service-deployment-live.yml) workflow attempts
real user-manager install, drain/restart, upgrade to a distinct bundle, and uninstall on disposable Linux/macOS runners.
Check the exact run before treating either platform as qualified. It deliberately does not install a Windows service
as a hosted runner administrator; Windows requires the dedicated account acceptance below. The following acceptance is **opt-in** on an isolated test
account; never run it against an active shared development Host. Install with the test resource budget above,
ensure CMake is available to the service account, then run the native .NET acceptance harness from that same
identity (on Windows it also requires explicit service start/stop/query permission granted by the operator):

```text
dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release -- --host-service-manager-acceptance ABSOLUTE_CLI PRINTED_ENDPOINT
```

It submits an active process and a queued request, calls the real service stop/start commands, waits for the
old PID to exit, verifies socket cleanup on Unix and stable durable identities, and explicitly retries the queued
operation once. It fails on an ungraceful stop rather than treating a canceled manager operation as a passing drain.
The test prints a retained evidence directory and operation IDs. Exercise upgrade to a second published bundle,
repeat acceptance and uninstall using the managed commands; do not delete the previous bundle until validation
is complete. Actual SCM/launchd/systemd results depend on the target machine and account.

These are additional operator checks, not claims made by the hosted CI. Use an isolated test account and
workspace with no valuable workloads. Install the NativeAOT executable and the reviewed service configuration
above, set a dedicated endpoint, and submit a long-running process workflow plus a queued process workflow.
Use `host status --endpoint ... --workspace ... --json` from the same user context and retain the operation IDs.

- Linux: start the user unit with `systemctl --user start cmakeworkflow`, verify RPC status, then stop with
  `systemctl --user stop cmakeworkflow`. Check `journalctl --user -u cmakeworkflow`, the actual exit status,
  socket removal and durable states. Restart the unit and verify that queued work is not automatically replayed.
- macOS: bootstrap the reviewed LaunchAgent, check RPC status, then `launchctl bootout` the agent. Inspect its
  actual stop behavior and durable state before bootstrapping again. A manager-imposed hard stop is not a drain.
- Windows: register the reviewed `CMakeWorkflow` service under a dedicated non-elevated build identity,
  start it with SCM and verify the RPC from that same identity. Stop with SCM and verify service status,
  Event Log diagnostics, actual exit, child cleanup and durable states. Restart and check the same-user pipe.
  Do not weaken the pipe ACL or elevate the execution Host to make this test pass.

For all three: a normal graceful stop should cancel active work, preserve the unstarted acceptance and
not run its external effects; inspect the saved operation IDs after restart. Resubmit only the undispatched
request with its original request ID. For an interrupted dispatched request follow the existing recovery
protocol. An empty Host queue alone never proves child quiescence. Record platform, service configuration,
executable digest, exit status, ledger evidence and observed stop behavior before declaring service parity.
