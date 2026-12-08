# Provisioning providers and plans

CMakeWorkflow.Tooling exposes a provider lifecycle for tools, runtimes and SDKs.
The engine resolves a typed request, builds a read-only plan, checks its approval,
applies trusted provider actions, verifies the resulting instances and composes
a child-process binding.

## Existing boundaries

| Area | Role |
| --- | --- |
| `IToolingRuntime`, `SystemToolingRuntime` | Executable discovery and bounded process execution. Providers own their commands, privilege requirements and evidence. |
| `ToolCatalog`, `ToolingService` | CLI profiles and compatibility projection for system tool probes, package mappings and the opt-in CMake release channel. |
| `ManagedComponentCatalog`, `ManagedReleases`, `ManagedToolStore` | Pinned metadata and SHA-256 verification, staging, content leases and atomic publication. Archive layout and executable validation are release-specific. |
| `ManagedLinuxSdk`, `ToolchainEnvironment`, `ManagedEnvironmentLocks` | GNU Linux x64 ABI and link probes, native CMake generator selection, and verified v1/v2 environment locks. The CMake integration consumes those locks. |
| `VisualStudioSetup`, `SystemVisualStudioSetupBackend` | Workload catalog, instance checks, installer invocation and restart evidence. Windows developer command capture and binding continue through the toolchain integration. |
| `HostSettingsProvisioner` | Host policy changes such as Linux perf settings and Windows power schemes, under their existing approvals. |
| Host `DoctorSession`, `FixCoordinator`, Client SDK | Session-bound, single-use Fix approval, suspended-run checks and Host progress. Existing RPCs and the Client SDK use their original DTOs. SSH Host deployment is a separate provisioning operation. |
| `CMakeWorkflow.Scripting` | Trusted controller-side C# authors workflow manifests. A provisioning recipe can author a separate `ProvisioningRequest` and inspect a `ProvisioningPlan`. |

Details of the existing integrations are in the [toolchain management guide](toolchain-management.md),
[Windows discovery](toolchain-discovery.md), [Windows execution binding](toolchain-execution.md),
[Visual Studio installer guide](windows-vs-provisioning.md), [SSH Host deployment guide](../host/f2-remote-provisioning.md),
and [Scripting guide](../workflows/scripting.md).

## Registration and resolution

Register an `IProvisioningProvider` instance and its `ProvisioningCandidate` records
explicitly at composition time. `ToolingService.CreateProvisioningEngine` includes
compatible built-in managed archives and the selected package manager. Pass a
provider and catalog to this factory to extend the built-ins, or construct a
`ProvisioningEngine` with a complete catalog. `VisualStudioSetupService.CreateProvisioningRegistration`
supplies a Visual Studio provider and a component scoped to a trusted instance or
bootstrapper request. Registration uses ordinary constructors and source-generated
JSON and is compatible with NativeAOT.

A candidate identifies the component, provider, candidate ID, version label,
host and target constraints, dependencies, inputs and required verification. A
request can pin an exact version label, provider, candidate or target ABI.
It can also require provider capabilities and named verification checks.
Providers may describe an unpinned channel such as an OS package repository. Its
installed instance carries the observed version separately.

Compatible candidates are ordered by descending priority, then ordinal provider
ID and candidate ID. Dependencies precede their consumers. Each selected component
has one candidate per plan. Cycles, incompatible pins and transitive constraints
that conflict with an earlier selection produce diagnostics. Use explicit pins
to choose among alternative dependency graphs.

Providers must implement read-only inspection. Capability flags negotiate
installation, reconciliation and binding. A missing component with no supported
action produces `Unsupported`. Inspection and verification return an observed
instance and evidence. Binding requires provider evidence after a successful
process exit.

The [synthetic SDK fixture](../../../tests/CMakeWorkflow.Tooling.Tests/ProvisioningTests.cs)
registers an external catalog with a runtime dependency, a target ABI and alternate
providers. It publishes and verifies SDK metadata and contributes an SDK root and a
child-process environment variable for a standalone runtime.

## Planning and approval

`ProvisioningRequest` carries a unique operation ID, recipe ID and revision, and
component requirements. `ProvisioningPlan` schema 1 carries the resolved host,
resource directory, candidates, observations and actions. The resource directory
ties approval to the same lease and recovery claim files during apply and
reconciliation. Each action identifies its mechanism,
operation, executable and arguments where applicable, inputs, intended effects,
privilege, exclusive resources, expected instance and recovery guarantee. An
APT action includes its approved index refresh. Typed Visual Studio plans
include the SHA-256 of the system installer or explicitly selected bootstrapper.
Package manager plans approve
the named packages and repository channel. The package manager controls the
versions and transitive packages in that channel.

Review the plan and pass its SHA-256 in a separate approval input. On apply the
engine recomputes the digest and rebuilds the plan from the trusted catalog and
current host evidence. Any change to the selected provider, recipe revision,
installation inputs, arguments or relevant inventory requires fresh review.
Providers receive only the actions from that validated plan. Plan authors may
declare requirements and select registered actions. The host can validate the
serialized result using its own catalog and providers.

The built-in CLI accepts JSON files and writes the reviewed plan to stdout, with
its digest on stderr. For example, save this request as `request.json` on a Linux
x64 host.

```json
{
  "operationId": "97aea8b6-7557-4050-bd82-bcb380ed09e7",
  "recipe": { "id": "pinned-ninja", "revision": "1" },
  "requirements": [
    {
      "component": { "value": "ninja" },
      "version": "1.13.1",
      "provider": { "value": "managed-release" }
    }
  ]
}
```

```sh
cmakeworkflow tooling provision discover
cmakeworkflow tooling provision plan request.json > plan.json
cmakeworkflow tooling provision apply plan.json --plan-sha REVIEWED_SHA256
cmakeworkflow tooling provision reconcile plan.json --plan-sha REVIEWED_SHA256
```

Use a new operation ID when authorizing additional external effects. For a
custom catalog or provider, a trusted embedding application registers the
extension and uses the same engine and plan schema. Controller recipe execution
and general-purpose remote transport for these plans are future work. Existing
`tooling plan/setup`, `tooling vs` and Host Fix continue accepting their legacy
approvals and serialization.

## Verification, binding and recovery

A binding contains verified instance evidence and named contributions. Providers
can describe executable search paths, variables, SDK roots, compiler and linker
paths, runtime paths, include and library locations, and platform metadata.
Different values for the same contribution are reported as conflicts. Windows
compares names case-insensitively. `ApplyTo(ProcessStartInfo)` adds paths and
variables to the child environment. Consumers translate SDK and ABI metadata
for their own execution model.

Managed archives reuse the existing digest locks and immutable atomic publication.
An interruption before publication leaves the component incomplete. Apply can
retry an unchanged atomic plan using the same approval when the verified
inventory still matches. Published content is checked by its existing identity.
Setup does not repair corrupt content in place.

External actions report outcomes such as elevation, restart, failure and unknown
effects. The engine claims an operation ID and approved digest before the first
effect when a plan includes an inspect-only action. That claim prevents a second
apply from repeating uncertain effects. Reconciliation checks the exact approved
candidate and expected instance without invoking the installer. Further external
effects require a new reviewed operation. External installers can leave partial
effects that require operator intervention.

Package manager and Visual Studio paths share stable, ordered resource leases
across CMakeWorkflow processes that use the same resource directory. The default
directory is under the current account's local application data. In a multi-account
installation configure the same administrator-managed directory for all trusted
participants through `CMAKEWORKFLOW_PROVISIONING_RESOURCES`. Platform installers
and package managers retain their native exclusion for other callers. The older
Host Fix session lease continues to protect workflow and session state.

See the [verification report](provisioning-verification.md) for the fixture
coverage and live Linux results.
