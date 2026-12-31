# ADR 0031. Docker as a durable process provider

Status — proposed, pending qualification.

## Decision

P12 and P13 established process-domain admission and supervision. Docker adds a descriptor to this domain. A Docker graph can mix typed Node.js and .NET nodes. Every node has exactly one provider. Existing literal graphs and provider-only workflows retain their admission rules. Docker nodes request exclusive scheduling within their run. Cross-run daemon resources use an operation-derived namespace.

The Host Docker module materializes an argument vector only after dispatch authorization. Engine commands use the Docker CLI for context selection, credential helpers, build support and API negotiation. Compose v2 owns file merging, profiles, interpolation, dependency order and health checks. There is no YAML interpreter or daemon installer. Source-generated JSON is used at the API boundary and for the additive Docker descriptor in the canonical Cap'n Proto input. A native field-by-field encoding is deferred. This choice binds recovery to the descriptor's canonical JSON representation. Changes to defaults and ordering require compatibility tests.

## Consequences

The process ledger records intent before launch, resource observations, exit evidence and terminal status. The Docker daemon can outlive that process. An interrupted or disconnected client gives no guarantee that a build, exec or detached service stopped. Never resubmit a mutation to probe state. Preserve the run and review the target daemon using its run label and Compose project. Normal teardown requires an explicit dependent step. A blocked or canceled teardown leaves resources for operator review. No background collector runs.

This provider assumes a trusted workspace and Docker installation. Docker access can grant control over the machine. A workspace path check does not sandbox Dockerfiles, Compose includes, mounts or plugin execution. Do not enable this on a Host that accepts untrusted manifests. The run label is evidence for cooperative users, not a security boundary against a daemon administrator. Daemon identity pinning, automatic daemon reconciliation and compensation remain open requirements.

## Restart inspection and resource binding

A new process graph may request a label-filtered inventory of a previous dispatch in the same workspace. The Host resolves selectors against the stored plan. The query goes through the normal dispatch gate, timeout, log and History path. Its results describe current observations only. Automatic compensation remains deferred because an empty or stale observation cannot establish an unknown operation's outcome.

Container and network consumers resolve the matching creation ancestor and require a successful report with one digest-bound output. The Host opens that artifact relative to the workspace without following links and requires a complete lowercase Docker ID. This prevents a repeated lookup by the original reusable name. Docker volumes expose a name instead of an equivalent immutable ID. They retain the existing explicit authorization and inspection requirement.
