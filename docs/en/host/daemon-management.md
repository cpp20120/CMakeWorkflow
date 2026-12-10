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
socket; never unlink an occupied endpoint automatically. No service is installed by CMakeWorkflow itself.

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
are administrator deployment tasks, not automatic CLI actions. In an interactive developer environment the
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
