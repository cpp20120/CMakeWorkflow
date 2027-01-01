# ADR 0031. Docker as a durable process provider

Status — proposed, pending qualification.

## Decision

P12 and P13 established process-domain admission and supervision. Docker adds a descriptor to this domain. A Docker graph can mix configured CMake builds, typed Node.js and .NET nodes. Every node has exactly one provider. Existing literal graphs and provider-only workflows retain their admission rules. Docker nodes request exclusive scheduling within their run. Cross-run daemon resources use an operation-derived namespace.

The Host Docker module materializes an argument vector only after dispatch authorization. The compatibility backend uses the Docker CLI for context selection, credential helpers, build support and API negotiation. Compose v2 owns file merging, profiles, interpolation, dependency order and health checks. There is no YAML interpreter or daemon installer. JSON is confined to the existing public JSON-RPC/API boundary, explicit authoring/import/export, Docker's REST and CLI formats, and verification of legacy draft v1 inputs. New process admissions containing Docker use typed `DockerOperation`/`ComposeProject` fields in canonical Cap'n Proto ProcessInput v2; source SHA-256, ordered lists, optional fields and the operation kind are preserved. Non-Docker v1 frames stay unchanged. Legacy JSON-in-Cap'n-Proto draft v1 frames are read and canonical-checked under their original contract; new writes never produce them. Typed SDK preparation stages a canonical source frame with an empty source-hash field, then admission binds the real source digest into a new authoritative frame. The existing public JSON-RPC transport is not a storage format.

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

The optional worker pins [Compose SDK v5.8.1](https://github.com/docker/compose/tree/v5.8.1/pkg/api) and its Go module checksums separately from .NET builds. Host deployment supplies an absolute trusted executable path and SHA-256 digest. The binary and parent directories must be protected against replacement. No download occurs on workflow execution.

Protocol v2 uses the shared `composeWorker.capnp` schema with generated managed and Go bindings. The bounded 24-KiB command-line argument carries base64 of the unpacked canonical binary request (the OS argv transport is textual, not a JSON protocol). Stdout carries a single raw Cap’n Proto frame containing explicit operation ordinal, SDK version, exit code and opaque output bytes. The existing supervisor closes stdin and owns the worker lifetime. A dedicated process isolates Go runtime state and makes correlation unambiguous. Both sides check protocol and SDK versions, frame boundaries and limits. The Host checks the reply operation and exit status before acknowledging startup. A missing or malformed response cannot authorize replay, and protocol v1 has no automatic fallback. SDK output is isolated from the reply stream; user-facing graph and ps projections may remain JSON and exclude resolved credentials.

Only config and version are offline. Managed operations require a pinned endpoint, the existing durable cleanup contract and a second daemon ID check inside the worker. Official SDK LoadProject and lifecycle APIs own Compose semantics. A service exit code is returned in the reply. Host cancellation terminates the supervised process and the existing lease-based sweep reconciles remaining resources. This first protocol has no persistent connection, multiplexing or streaming progress. The CLI remains independently selectable.

## Engine transfers and ownership

HTTP image operations require daemon pinning. Pull selects one tag or digest. Only an exact Host binding for endpoint, daemon ID and explicit registry authority can supply X-Registry-Auth. The binding is external to the manifest and ledger. Image progress is bounded and checked for embedded errors even on HTTP success. The Host records the inspected image ID. Lost responses do not authorize replay. HTTP build accepts staged files with a Dockerfile and no ignore rules. Full Docker CLI build-context semantics remain available via Cli.

Logs and attached exec use non-TTY multiplexed frames. The Host validates channel, padding and size, separates stdout and stderr, and verifies the exec ID, container ID and exit status after attach. A disconnect cannot prove that the process stopped. Explicit container removal never requests force. Recovery retains its separate cleanup authority.

New volume creation generates a random 256-bit name, stores it as a label and publishes the name through the normal hashed creation artifact. A consumer validates that artifact and its unique producer before dispatch. HTTP and pinned CLI deletion also check local scope, driver, owner and intent before removal. Unpinned CLI relies on inspection and the daemon remaining stable. Docker has no atomic compare-and-delete for volumes. No automatic volume cleanup is authorized. Older creation evidence that cannot establish this binding requires manual review.

Compose recovery requires an exact project and component name and Compose version label. For containers it also requires a numeric replica label and a full config hash. This filters lookalikes and custom names but cannot authenticate a malicious daemon or another administrator with Docker access. Unconfirmed partial startup remains interrupted even after verified members have been removed.

## Distribution and remote boundaries

Provisioning runs at release assembly time. An optional .NET installer builds for the selected OS and architecture and publishes a no-replacement binary and SHA-256 sidecar next to the Host. SSH.NET includes these assets in the existing approval-bound release plan. The Host validates the digest before admission to the process backend. The distribution directory is a trust boundary. No intent may select an arbitrary executable.

SSH carries the existing RPC protocol to a persistent Host. Remote Docker submission stages the typed graph with PrepareDockerAsync and starts the process domain with a stable request ID. Recovery queries Find and operation overview on new connections. The controller's paths never become daemon bind paths. For separate Linux daemons the worker maps project-relative bind sources into a pre-staged directory. The Host and worker independently check the daemon ID. HTTPS is restricted to the configured origin. A private CA and client key pair are Host inputs. Credentials never enter the manifest.

Managed jobs use the official attached Up operation with exit-code-from, the selected service and cascade stop. A verified nonzero service exit acknowledges the project while still failing its node. Explicit Down requires removal authorization and exact membership checks. Automatic reconciliation continues to remove only verified individual resources. Build and Pull do not arm cleanup for images.

## CoreCLR migration follow-up

The default C# adapter retains the official Compose CLI for project semantics. Local daemon-pinned build, pull, down and one-shot jobs reuse the Host ownership protocol. Down requires explicit removal authorization, a matching Up ancestor and verified members. Jobs arm a durable cleanup intent before process launch. A failed CLI process alone cannot establish whether the service ran. The Host can corroborate an exit code by inspecting a single exited service container with matching ownership. Uncorroborated results stay interrupted after an empty sweep. The separate SDK response can acknowledge creation independently of a nonzero service result.

Provisioning is now a .NET file-based tool. Building the optional Compose SDK worker from source still requires Go. The worker protocol and deployment name remain unchanged. See [ADR 0032](0032-coreclr-readytorun.md).


On Linux the C# adapter accepts an operator-pinned HTTPS origin and client certificates. The official Compose plugin resolves the model in a supervised read-only step. Rewriting project-local bind sources in that projection keeps daemon paths explicit. A second identity check precedes the requested operation. The neutral process backend pumps the model through stdin alongside stdout and stderr. No resolved config file enters the workspace, ledger or artifact store. A Host-protected Docker client configuration may be scoped to one endpoint and daemon ID.

The SDK worker remains an explicit compatibility provider. CLI process status, service output and SDK v2 replies are distinct contracts. Never switch providers during recovery or replay a failed CLI mutation through the worker.
