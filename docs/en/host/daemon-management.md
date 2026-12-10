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

## Validation

`dotnet run --project tests/CMakeWorkflow.Host.Tests -c Release -- --host-resource-tests` checks observations
around weighted admission, cancellation and release. `--host-status-tests` exercises the negotiated SDK
and CLI path. NativeAOT, real service-manager lifecycle and cross-platform fault acceptance belong to P10.D.
