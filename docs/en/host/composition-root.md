# P10.F: Hosting composition boundary

`CMakeWorkflow.Hosting` owns the persistent Generic Host, Windows service integration, environment
configuration, console logging policy, stdio CLI composition and embedded `LocalDeveloperHost`.
The runtime assembly `CMakeWorkflow.Host` continues to own the RPC adapters, transport, resource
policy and coordinator. It does not reference Hosting or Generic Host implementation packages.
`HostClientCommand` retains the generated RPC call sites in the original runtime assembly.

The CLI invocation and wire/persistence contracts are unchanged. `CMakeWorkflow.Host.HostCommand`
retains its namespace and source signatures, but now resides in `CMakeWorkflow.Hosting.dll`.
Implementation consumers referencing this type must reference Hosting and rebuild; no binary type
forwarder is provided because it would reverse the dependency. The Client SDK remains independent.

All default application logging providers are created in Hosting. Raw HostServer APIs without a
factory use null logging; injected factories remain caller-owned. Default CLI and embedded logging
still uses the existing environment policy. Environment resource parsing is performed only in the
persistent composition root. The governor retains validation of typed limits.

Run `--host-lifecycle-tests` (includes a composition dependency check), `--host-resource-tests`,
`--host-status-tests` and the existing managed/native daemon acceptance suite. NativeAOT and
cross-platform behavior require the existing CI matrix; this change adds no wire or storage format.
