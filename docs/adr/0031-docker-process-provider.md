# ADR 0031. Docker as a durable process provider

Status — proposed, pending qualification.

## Decision

P12 and P13 established process-domain admission and supervision. Docker adds a descriptor to this domain. A Docker graph can mix configured CMake builds, typed Node.js and .NET nodes. Every node has exactly one provider. Existing literal graphs and provider-only workflows retain their admission rules. Docker nodes request exclusive scheduling within their run. Cross-run daemon resources use an operation-derived namespace.

The Host Docker module materializes an argument vector only after dispatch authorization. The compatibility backend uses the Docker CLI for context selection, credential helpers, build support and API negotiation. Compose v2 owns file merging, profiles, interpolation, dependency order and health checks. There is no YAML interpreter or daemon installer. Source-generated JSON is used at the API boundary and for the additive Docker descriptor in the canonical Cap'n Proto input. A native field-by-field encoding is deferred. This choice binds recovery to the descriptor's canonical JSON representation. Changes to defaults and ordering require compatibility tests.

## Consequences

The process ledger records intent before launch, resource observations, exit evidence and terminal status. The Docker daemon can outlive that process. An interrupted or disconnected client gives no guarantee that a build, exec or detached service stopped. Never resubmit a mutation to probe state. Preserve the run and review the target daemon using its run label and Compose project. Default teardown requires an explicit dependent step. A blocked or canceled teardown leaves resources for operator review unless the creator opted into managed cleanup.

This provider assumes a trusted workspace and Docker installation. Docker access can grant control over the machine. A workspace path check does not sandbox Dockerfiles, Compose includes, mounts or plugin execution. Do not enable this on a Host that accepts untrusted manifests. The run label is evidence for cooperative users, not a security boundary against a daemon administrator. Only the pinned subset described below supports automatic reconciliation.

## Restart inspection and resource binding

A new process graph may request a label-filtered inventory of a previous dispatch in the same workspace. The Host resolves selectors against the stored plan. The query goes through the normal dispatch gate, timeout, log and History path. Its results describe current observations only. Inventory alone never authorizes compensation.

Container and network consumers resolve the matching creation ancestor and require a successful report with one digest-bound output. The Host opens that artifact relative to the workspace without following links and requires a complete lowercase Docker ID. This prevents a repeated lookup by the original reusable name. Docker volumes expose a name instead of an equivalent immutable ID. They retain the existing explicit authorization and inspection requirement.

## Transports and admission

The default remains Cli. EngineHttp supports a deliberately bounded set of operations. The Host negotiates the intersection of Docker's advertised API range and 1.44 through 1.47, reads the daemon ID and refuses a pin mismatch. Connections use a local Unix socket, local Windows named pipe or an exact Host-configured HTTPS origin with platform certificate validation and no HTTP redirects or proxy. A request cannot provide trust roots, credentials or its own unapproved HTTPS origin. The operator must protect local socket paths. A Docker ID cannot authenticate a malicious endpoint.

HTTP nodes run inside the same process-domain worker reservation after the same persisted dispatch gate. They share timeout, cancellation, output hashing and History projection. No child PID or child resource usage is fabricated for an HTTP call. Source generation handles typed JSON requests. Responses are projected from bounded JSON documents. CLI and Compose launches still use the supervised process backend. A requested transport never silently falls back after failure.

The mixed graph adds a configured CMake build directory to ProcessInputNode. The Host invokes cmake --build from its PATH on the selected tree. CMake configuration, cross compilation setup and preset resolution remain separate. This bridge does not replace the CMake workflow domain or copy its plan into the process ledger.

## Cleanup authority and crash windows

The optional SQLite extension docker_cleanup_v1 is created only on first use. Arming a unique operation and node pair requires a recorded launch intent. The fresh token is committed before the remote create. Reconciliation checks the immutable plan, dispatch checkpoint, daemon ID, name and ownership labels. It targets complete Engine IDs. A create with no acknowledgement and no visible object stays interrupted. A transport or protocol failure leaves unknown evidence for the next sweep. A mismatched resource stays orphaned. Only verified absence after acknowledgement can complete cleanup. A cleanup result never changes an unknown execution to a successful execution.

The Host attempts cleanup after the scheduler drains, including failed and canceled runs. Workspace initialization sweeps pending intents under the existing cross-process execution lease. An active execution excludes recovery. The durable coordinator checks its retry set every 30 seconds. Workspace initialization triggers a sweep and process execution queues a follow-up check even when History is disabled. Sweeps run as tracked Host tasks under shared deployment and exclusive operation leases. The timer only requests checks. It cannot dispatch a workflow. Duplicate workspace checks coalesce within one Host, and pending intents or temporary storage failures keep the workspace eligible for another pass. Shutdown stops new work. A subsequent Host rebuilds the retry set from the ledger on workspace initialization. Cleanup uses its own bounded deadline so cancellation cannot discard an authorized intent. The mutable observation is exposed through operations/overview separately from finalized reports and immutable History entries.

Managed Compose uses the committed random token as its project namespace. Recovery queries the official project label and checks each object ID, component label and generated name before removing containers and then networks. It never replays up, exec, a build or down from potentially changed files. Nonstandard names may require manual intervention. Volumes have no comparable immutable ID and remain outside automatic deletion. Pinned explicit volume removal rechecks the owner label, though a name replacement race remains possible.

## Compose SDK worker stage

The [official v5 module](https://github.com/docker/compose/blob/051fa5e1c71ba3e3e97d99b890c2620ef40b4f0c/go.mod) requires Go 1.26.11 at the inspected revision. Its [service constructor](https://github.com/docker/compose/blob/051fa5e1c71ba3e3e97d99b890c2620ef40b4f0c/pkg/compose/compose.go) accepts a Docker CLI client and returns api.Compose. Its [API](https://github.com/docker/compose/blob/051fa5e1c71ba3e3e97d99b890c2620ef40b4f0c/pkg/api/api.go) owns project semantics. The worker needs its own pinned module graph, platform artifacts, integrity checks and provisioning. The current build does not provide these. ComposeWorker is reserved and rejected at admission.

Proposed protocol v1 uses length-prefixed UTF-8 JSON over worker stdio. A hello exchange negotiates schema, SDK version and operation capabilities. Requests carry operation and node identity, target selection and ordered project inputs. Responses separate progress, diagnostic codes, projected evidence and terminal outcome. Cancellation targets an existing request. Disconnect after dispatch is indeterminate and must never trigger automatic CLI replay. This protocol is a design proposal only.

## Engine transfers and ownership

HTTP image operations require daemon pinning. Pull selects one tag or digest. Only an exact Host binding for endpoint, daemon ID and explicit registry authority can supply X-Registry-Auth. The binding is external to the manifest and ledger. Image progress is bounded and checked for embedded errors even on HTTP success. The Host records the inspected image ID. Lost responses do not authorize replay. HTTP build accepts staged files with a Dockerfile and no ignore rules. Full Docker CLI build-context semantics remain available via Cli.

Logs and attached exec use non-TTY multiplexed frames. The Host validates channel, padding and size, separates stdout and stderr, and verifies the exec ID, container ID and exit status after attach. A disconnect cannot prove that the process stopped. Explicit container removal never requests force. Recovery retains its separate cleanup authority.

New volume creation generates a random 256-bit name, stores it as a label and publishes the name through the normal hashed creation artifact. A consumer validates that artifact and its unique producer before dispatch. HTTP and pinned CLI deletion also check local scope, driver, owner and intent before removal. Unpinned CLI relies on inspection and the daemon remaining stable. Docker has no atomic compare-and-delete for volumes. No automatic volume cleanup is authorized. Older creation evidence that cannot establish this binding requires manual review.

Compose recovery requires an exact project and component name and Compose version label. For containers it also requires a numeric replica label and a full config hash. This filters lookalikes and custom names but cannot authenticate a malicious daemon or another administrator with Docker access. Unconfirmed partial startup remains interrupted even after verified members have been removed.
