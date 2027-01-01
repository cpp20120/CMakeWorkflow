# Docker and Compose preview

Use a trusted Host with Docker CLI, Compose v2 and an accessible Engine. Keep credentials in the Host's Docker credential store. The provider never calls login, installs software or starts services. Select a Docker context with `context`, or a local Unix socket or named pipe with `endpoint`. Otherwise Docker uses the Host default. For remote workflows these settings refer to the remote Host. The Host needs the project files.

From the repository root, copy `examples/docker` to a disposable workspace. With the built CLI on PATH run these commands from that copy.

```console
CMakeWorkflow workflow docker plan . inspect.json
CMakeWorkflow workflow docker run . inspect.json results-inspect inspect-1
CMakeWorkflow workflow docker run . live.json results-live live-1
```

Planning checks graph structure and workspace paths offline. The inspection workflow probes the Engine and plugin and resolves a multi-file project with an environment file and profile. The live example pulls BusyBox if needed and starts a short-lived service, waits for health, executes a check and explicitly tears down. Use distinct results directories and request IDs for separate runs.

## Authoring

```csharp
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Scripting;

var snapshot = Workflow.Define("integration", ".").ComposeDocker([
    new("plugin") { Docker = new(DockerOperationKind.ComposeVersion) },
    new("resolve") {
        Dependencies = ["plugin"],
        Docker = new(DockerOperationKind.ComposeConfig) { Compose = new() }
    }
], "resolve");
```

Use `snapshot.PrepareAsync` or `WorkflowService.PrepareDockerAsync` with the connected Host. Typed Docker preparation uses `workflow/prepareDocker` and stages a canonical `.capnp` process source; use the returned manifest SHA-256 (the optional JSON export has a different digest). Start the resulting manifest with the process execution API. Inspect the returned operation ID and History as for Node.js. The explicit JSON-file authoring/import/export format remains supported; `script compose-binary` produces a binary Docker source accepted by `workflow docker plan/run`. See [the JSON schema](../../../schemas/docker-workflow-v1.schema.json) for operation names. The Host applies additional operation and dependency checks.

- Use `image` for pull, build, image inspection and container creation. Build uses the selected workspace directory as context. Use a unique tag. Do not include credentials in a reference or arguments.
- Engine names are generated. One run addresses one container, network and volume per endpoint. Use creation as a prerequisite. Removal requires an intervening inspection, a matching target and `authorizeRemoval: true`. Remove containers only after stopping them. Wait records a failing container status as a node failure.
- Compose operations take `compose` with ordered `files`, `profiles` and `environmentFiles`. Empty files use discovery in `directory`. Use the same selection throughout. ComposeReady runs up with wait and no recreation. ComposeJob selects a service with exit-code-from. ComposeExec takes a service and a separate argument array. Down requires a matching Up prerequisite and explicit removal authorization. Named volumes and images are retained.
- Configuration output is limited to 8 MiB and projected to service dependencies. Logs, exec output, build output and diagnostics can contain application secrets. Protect results and History accordingly. Do not print secrets. Avoid fixed container names, shared writable volumes and fixed host ports across runs.

## Interruption and recovery

A failed prerequisite blocks ordinary teardown. On cancellation, timeout, lost daemon connection or Host interruption, preserve the operation ID, logs and target context. For default CLI projects derive the namespace as `cmwf-` plus the first 32 lowercase hexadecimal characters of SHA-256 over the UTF-8 operation ID. Inspect with `docker ps -a --filter label=org.cmakeworkflow.run=NAME` and `docker compose -p NAME ps -a` with the original project files. Check networks and volumes separately. Verify ownership and daemon identity before manual cleanup. Do not replay an uncertain operation.

This preview has no daemon-wide resource locks or guarantee of immediate cleanup when a daemon or Host is offline. Automatic reconciliation is opt-in. See [ADR 0031](../../adr/0031-docker-process-provider.md).

## Local qualification

Run the following from the repository root with .NET 10. The first command requires no Docker installation. The second runs real workloads against the selected daemon and may pull BusyBox. It creates a labeled network and volume, checks their labels, removes them and tests both Compose and Engine containers. The fixtures are also usable individually through the CLI.

```console
dotnet run -c Release --project tests/CMakeWorkflow.Host.Tests -- --docker-tests
dotnet run -c Release --project tests/CMakeWorkflow.Host.Tests -- --docker-live
```

For completed runs use `workflow docker report ROOT OPERATION` and `workflow docker artifacts ROOT OPERATION`. Successful Docker nodes publish stdout as a hashed output. Use `workflow docker cancel ROOT OPERATION` to request cancellation.

## Inventory after a restart

Run the following command against the original workspace. Replace OPERATION with the original operation ID and choose a new results directory and request ID.

```console
CMakeWorkflow workflow docker inventory . OPERATION results-inventory inventory-1
```

This submits a separate read-only Docker workflow. The CLI derives context, endpoint and label selectors from the admitted graph. The Host checks the prior dispatch and selectors against its workspace ledger. Each selector produces three outputs listing containers (including stopped ones), networks and volumes. Each stdout artifact contains one JSON object per matching resource. An empty successful output means no matching labels were visible on that endpoint. A failed query leaves state unknown. Verify the daemon behind the context, especially if its configuration changed.

Inventory never repeats a prior command, changes its outcome or deletes resources. It cannot prove a build or exec stopped. It excludes unlabelled objects, external Compose resources and images. For SDK workflows use ListOwnedContainers, ListOwnedNetworks or ListOwnedVolumes with inspectOperationId and the original context or endpoint. Set composeLabels to true for Compose projects.

Engine container and network operations use the full ID from the prerequisite creation artifact. A missing, ambiguous or altered artifact prevents dispatch. Named volumes and Compose operations still rely on names and labels. Keep their daemon and configuration stable until teardown.

## Engine HTTP and managed cleanup

Run the Linux probe in a fresh copy of the examples directory.

```console
CMakeWorkflow workflow docker run . http.json probe-results probe-1
```

Read ID and ApiVersion from the probe stdout. Use the actual ID in each resource step. EngineHttp supports Version, image build/pull/inspect, container create/start/stop/inspect/wait/exec/logs/remove, and network and volume create/inspect/remove. Create needs a local image. Add a prerequisite pull or build if necessary. Use the CLI backend for pull, build, credential helper support and other commands. Context names are CLI-only.

```json
{
  "schemaVersion": 1,
  "domain": "process",
  "nodes": [{
    "id": "network",
    "docker": {
      "kind": "NetworkCreate",
      "backend": "EngineHttp",
      "endpoint": "unix:///var/run/docker.sock",
      "daemonId": "REPLACE_WITH_PROBE_ID",
      "cleanupOnExit": true
    }
  }]
}
```

CleanupOnExit is explicit permission to remove this run's managed containers, including running containers, and its networks after success, failure, cancellation or interruption. For managed Compose use backend Cli with a local endpoint, daemonId and cleanupOnExit on ComposeUp. Repeat the same endpoint and ID on each downstream Compose step, omit cleanupOnExit there and omit ComposeDown. Managed project names appear in cleanup-status. Do not mix managed and ordinary Compose projects on one endpoint. Pinned volumes require the same endpoint and daemonId on create, inspect and explicitly authorized remove. No automatic volume removal occurs.

```console
CMakeWorkflow workflow docker cleanup-status . OPERATION
```

An empty array means no recorded intent. Exit 4 indicates a pending observation. The states are interrupted (creation uncertain), running (active ownership), orphaned (remaining resource or mismatch), unknown (observation unavailable) and completed (verified cleanup). Each new Host workspace session schedules a sweep. A running Host checks workspaces with pending cleanup every 30 seconds, including after the submitting client disconnects. No new session is required for reconnect. A stopped Host resumes checks when the workspace is initialized again. Status can race a sweep. After connectivity returns, recheck the status before assuming removal. The command does not retry the original workload.

For SSH execution, stage the manifest through the connected Host. Workspace files and local socket names are resolved there. Bind mounts refer to paths on the Docker daemon machine. An HTTPS origin must match CMWF_DOCKER_HTTPS_ENDPOINT on the Host exactly. Use a protected gateway with a trusted certificate. This implementation supplies no client certificates. Never expose an unauthenticated daemon to the network. Windows pipe and remote TLS paths still require platform acceptance.

## Mixed DAG on Linux

Copy examples/docker/mixed to an empty workspace. From the repository root, replace WORKSPACE with that path. The explicit --provision option resolves and downloads managed Node.js and .NET toolchains. Alternatively pass their approved lock digests in that order. Use the same CMAKEWORKFLOW_TOOL_STORE for authoring and execution.

```console
cmake -S WORKSPACE/native -B WORKSPACE/build -G Ninja
dotnet run --file examples/scripting/docker/mixed.cs -c Release -- WORKSPACE --provision
CMakeWorkflow workflow docker run WORKSPACE WORKSPACE/mixed.json WORKSPACE/results mixed-1 --jobs 3
```

The example builds a native executable, writes a version marker from an MSBuild target and generates a JS bundle. Compose mounts the outputs read-only. A health check gates an exec that measures all three files. The graph collects logs and tears down the project. Use a fresh copy for each run because existing declared artifacts are rejected.

## HTTP image and container operations

Use the same explicit endpoint and daemonId on related steps. For ImageBuild, set directory to a dedicated workspace subdirectory with a Dockerfile and staged regular files. Every included file goes to the daemon. Exclude credentials before staging. The in-memory tar is limited to 4096 entries and approximately 32 MiB. Hidden files, links and ignore files are rejected. Use Cli for .dockerignore, file-mode preservation, private build bases or advanced BuildKit options.

For ImagePull, specify a tag or digest. An omitted tag selects latest. For private pulls the Host may set CMWF_DOCKER_PULL_BINDING to an absolute path outside the workspace with a protected JSON file of up to 16 KiB. Its fields are Endpoint, DaemonId, Registry (explicit hostname with optional port), and Auth (Docker's base64url-encoded registry auth JSON). Only exact target matches receive the header. Keep the file accessible only to the trusted Host account. Do not put credentials in the workflow, environment values, build context or logs. For credential helpers use Cli.

ContainerExec takes an argument array. ContainerLogs and ContainerExec capture non-TTY output up to 8 MiB per HTTP response. The stdout artifact preserves raw bytes. Stderr goes to the step error log. A nonzero exec status fails the step. Cancellation stops observation and does not guarantee that the daemon killed the command.

Volume names are random. Read the name from creation evidence. Never substitute a guessed name or a previous run's volume. Explicit deletion requires a successful inspection and authorizeRemoval. Prefer a pinned endpoint. The daemon must be trusted and stable during the check and removal. Automatic cleanup retains volumes.

For a Linux example, copy examples/docker/http-container.json to a workspace, replace REPLACE_WITH_DAEMON_ID in every step with the ID from the Version probe and run the following command from that workspace. This pulls BusyBox, runs echo, reads its logs and explicitly removes the stopped container. The image stays in the daemon cache.

```console
CMakeWorkflow workflow docker run . http-container.json results-http http-example --jobs 1
```

## Local Compose without the SDK worker

Use backend Cli (the default) with the official Docker Compose plugin. The C# adapter supports daemon-pinned ComposeBuild, ComposePull, ComposeUp, ComposeReady, ComposeStart, ComposeStop, ComposeRestart, ComposePs, ComposeLogs, ComposeExec, ComposeDown and ComposeJob on local sockets. Use the same endpoint, daemonId and project selection throughout. Set cleanupOnExit on Up or Job and authorizeRemoval on Down. For a nonzero CLI Job result the Host verifies a single exited container of the selected service, its project identity and its exit code before acknowledging creation. The workflow still fails. Missing, ambiguous or mismatched evidence can leave an interrupted intent even after an empty sweep. Inspect it before retrying.

## Optional official Compose SDK worker

The default provider remains Cli. On Linux, build the separate worker from the repository root with Go 1.26.12. The following example sets the environment for a newly started local Host. An existing daemon needs these settings in its own service environment. Store the executable outside any writable project directory.

```bash
worker_dir=$(mktemp -d)
(cd src/ComposeWorker && go mod download && go mod verify && go test -mod=readonly ./... && go build -mod=readonly -trimpath -o "$worker_dir/cmwf-compose-v2" .)
export CMWF_COMPOSE_WORKER="$worker_dir/cmwf-compose-v2"
export CMWF_COMPOSE_WORKER_SHA256=$(sha256sum "$CMWF_COMPOSE_WORKER" | cut -d' ' -f1)
cd examples/docker
CMakeWorkflow workflow docker run . worker.json results-worker worker-1 --jobs 1
```

The example probes the SDK and loads the dependency graph with profile test. It starts no services. Use backend ComposeWorker with ComposeVersion or ComposeConfig without a context, endpoint or daemonId. The worker projects only service names and dependency conditions. Use trusted local projects. The official SDK processes Compose includes and environment files.

For managed runs specify the same endpoint, daemonId and compose selection on every service operation. Set cleanupOnExit on ComposeUp. ComposeReady starts and waits for the existing project. ComposeStart, ComposeStop, ComposeRestart, ComposePs and ComposeExec require the managed ComposeUp ancestor. The Host reconciles standard container and network members on exit. ComposeLogs and ComposeDown also require that ancestor. Down requires authorizeRemoval and checks managed project members before calling the SDK. It preserves volumes. A standalone ComposeJob requires service and cleanupOnExit. It propagates the selected service exit code. Choose at most one managed Up or Job per graph. ComposeBuild and ComposePull are independent pinned image operations. Use explicit image tags for builds consumed by another project because managed project IDs are random. Choose the same backend throughout the lifecycle.

Worker v2 is one supervised process per node. Its shared Cap’n Proto request travels as base64 in a single argument with a 24 KiB encoded cap; stdout is a raw framed Cap’n Proto reply with bounded opaque output. Never include secrets in arguments. Captured exec, job and log output is limited to 5 MiB. SDK diagnostics and service stderr are discarded. Protocol rejection exits 64 or 65, SDK or target failure exits 70. There is no automatic switch to CLI or protocol v1 on failure. As with all managed Compose runs, cancellation can leave interrupted state requiring inspection.

### Provisioning a Host release

Build the worker once into a fresh publish directory that already contains CMakeWorkflow. From src/ComposeWorker run the following command using a trusted Go toolchain and a reviewed checkout.

```console
dotnet run --file ../../tools/scripts/provision-compose.cs -c Release -- --publish /absolute/release --goos linux --goarch amd64
```

To install a prebuilt worker without a Go toolchain, add `--binary /trusted/cmwf-compose-v2 --sha256 EXPECTED_HEX` to the same command. Obtain the digest independently and select the binary matching the target OS and architecture. The installer does not execute or inspect its architecture. Both paths require .NET SDK 10 on the packaging machine.

The installer builds from the pinned module graph, emits cmwf-compose-v2 and its SHA-256 sidecar and refuses to replace files. Use a fresh release for upgrades or after an interrupted install. Keep this directory and its parents protected from workspace writers. The digest checks integrity within a trusted distribution. It does not authenticate a replacement of both files. Existing environment overrides take precedence and must be set as a pair. With neither override, the Host discovers the adjacent worker automatically. SSH.NET provision plan/apply includes both files in the release digest and gives the worker owner execute permission. No remote Go installation is needed.

### Remote Docker

Choose a remote Host over SSH for workspaces already colocated with Docker. See [remote Docker submission](../host/remote-cli.md#docker-submission-and-reconnect). For a separate daemon configure the following on the trusted Host before starting it.

- CMWF_DOCKER_HTTPS_ENDPOINT is the exact allowed HTTPS origin with an explicit port, for example https://engine.example.org:2376.
- CMWF_DOCKER_TLS_DIRECTORY is an absolute protected directory containing ca.pem, cert.pem and key.pem. EngineHttp, Cli Compose and ComposeWorker use these for mutual TLS. Both Compose adapters require all three for HTTPS. With no TLS directory, EngineHttp uses platform server trust only. Keep keys outside build contexts, projects and History. The private root policy checks hostname and certificate validity without online revocation checks. Rotate certificates and trust roots through the Host operator.
- CMWF_DOCKER_REMOTE_ROOT is the absolute daemon-side copy of the selected Compose working directory. Stage it independently before using bind mounts. Both Compose adapters map each resolved project-local bind source by relative suffix. They refuse out-of-tree sources and remote Compose file secrets/configs. Protect both trees against symlink substitution. Mapping is lexical and does not synchronize files or authorize access outside the operator's trusted daemon. Use Linux paths on both sides.

For the C# adapter use [remote-cli.json](../../../examples/docker/remote-cli.json) with a Linux Host and Docker Compose v2 plugin. Replace the example origin and daemon ID on every node. The exact origin must have a canonical lowercase hostname and explicit port, with no trailing slash. The Host uses the official config JSON projection, verifies the generated project name, rewrites bind sources and disables automatic source creation. The resolved model is bounded to 8 MiB and supplied on stdin. The Host discards config stderr. The underlying CLI and project are trusted, including interpolation, build inputs, service output and credential helpers. Remote paths are not copied.

### Private Compose registry

A pinned Cli Compose operation normally uses Docker CLI login state. For a dedicated client configuration set these variables on the trusted Host before starting it.

```sh
export CMWF_COMPOSE_DOCKER_CONFIG=/protected/docker-client
export CMWF_COMPOSE_ENDPOINT=https://engine.example.org:2376
export CMWF_COMPOSE_DAEMON_ID=REPLACE_WITH_DAEMON_ID
```

Use a protected directory outside all workspaces with a config.json created by Docker login or a trusted credential helper. Use a separate Host for unrelated credential scopes. When this directory is configured, a different endpoint or daemon ID rejects pinned Cli Compose operations. Unpinned commands retain normal CLI behavior. The Engine HTTP pull binding is separate. Never place passwords in a workflow or service output.

Repeat the exact endpoint and daemonId on every related service node. Version probes establish identity. A failed operation is never retried automatically. Only authorized cleanup may be retried after reconnect. The supported SSH topology is SSH to the Host with an endpoint reachable there. A raw ssh:// daemon URI is unsupported.

### Binary qualification

New Docker process admissions use `ProcessInput` v2 with typed provider fields instead of embedded JSON.
The binary worker uses `composeWorker.capnp`; its Go binding is generated using the pinned `capnpc-go`
module and the same schema with Go package/import annotations added only for that generator. The
managed generator remains pinned to Cap’n Proto 1.2.0. Shared request/reply fixtures exercise the
managed and Go readers; normal live daemon tests exercise the real round trip.

The isolated hosted Linux qualification optionally stops and starts `docker.service` and
`docker.socket` to verify daemon restart and pinned-identity cleanup. It is not safe to enable
`CMWF_TEST_DOCKER_RESTART` on a shared or local Docker host. The loopback mTLS test additionally
creates, inspects and removes one owned network. The private-registry fixture uses an isolated
registry, ephemeral credential, wrong-daemon refusal and verifies successful authenticated
pull without credential bytes escaping into results. These are CI acceptance scenarios,
not evidence of a separate-machine deployment until the appropriate live run succeeds.
