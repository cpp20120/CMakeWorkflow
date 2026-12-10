# P11 Linux live qualification

Run **P11 Linux profiling live qualification** (`p11-linux-trace-formats-live.yml`)
with `workflow_dispatch` on a dedicated, trusted Linux x64 runner labelled
`cmwf-tracefs`. Do not run privileged capture on untrusted PRs or shared
production hosts; the system-wide traces can contain unrelated process names
and paths. Restrict access to uploaded evidence accordingly.

Runner prerequisites:

- .NET 10 NativeAOT build prerequisites, CMake, C compiler and native `perf`;
- accessible tracefs, CPU-wide perf event permission and usable kernel LTTng
  modules with an already-running, accessible LTTng session daemon;
- Babeltrace 2 CLI (`babeltrace2` on Debian/Ubuntu), including the compact `sink.text.details` component;
- trusted administrator-provisioned tracebox v53.0 and Trace Processor v51.2
  in the locations specified by the workflow. The Trace Processor hash is
  checked before use. The recorder is trusted through runner provisioning;
  its version is also checked by the capture backend.

The job runs the existing perf live scheduler and offline ELF/DWARF tests,
then captures fresh LTTng and Perfetto recordings through the public CLI.
The latter checks compare CTF event counts to Babeltrace 2 and target-scoped
Perfetto aggregates to a separate SQL query against the pinned processor.
The CTF reference streams compact Babeltrace messages and rejects discarded
events/packets, diagnostics, and unrecognized records. No Python bindings are required.
This SQL comparison qualifies the projection, not the upstream decoder itself.
The job validates raw and sidecar hashes, target identity, replay stability,
and History's observed-only ingestion rule. Each format produces a
`qualification.json` with the measured reference values and trace digest.
Run directories include the workflow run ID and attempt to avoid stale results
from a persistent runner. A missing provider or failed comparison fails the job.

The .NET qualification helper tests can be run without privileges:

```sh
dotnet run --project tests/CMakeWorkflow.Profiling.Tests -c Release -p:TreatWarningsAsErrors=true -- --p11-qualification-tests
```

This change supplies acceptance checks, not a successful live run. Record
actual runner results and any failures in ADR 0028 before retiring legacy
analysis paths. CTF CPU sampling and external symbolization are not qualified
by a scheduler-only recording. Windows ETW qualification remains separate.
