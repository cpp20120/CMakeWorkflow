# Provisioning verification

The implementation starts from main commit `de74341`. See the
[provider and plan architecture](provisioning.md) for registry composition,
approval, binding, compatibility and recovery guarantees.

## Managed test suites

The Release solution build with analyzers and warnings as errors succeeded with
zero warnings and errors. The test executables below completed successfully.

| Suite | Coverage exercised |
| --- | --- |
| `CMakeWorkflow.Tooling.Tests` | Provider fixtures, legacy plans and managed store verification. |
| `CMakeWorkflow.Host.Tests` | Doctor and Fix sessions, Host protocol and SDK compatibility, cancellation and transport. |
| `CMakeWorkflow.IntegrationTests` | Native CLI protocol and workflow handling, typed plan serialization and rejection before mutation. |

## Provider fixtures

The Tooling test executable exercises an external SDK catalog, dependency
ordering, alternate and explicit providers, host and target constraints,
conflicting requirements, unsupported capabilities, plan round trips, approval
drift, tampered actions, corrupt evidence, child environment contributions and
resource exclusion. The external installer fixture returns an unknown outcome
after interruption. Reopening the engine reconciles by inspection and blocks
replay of the claimed operation. An unpublished atomic action can be retried
with its unchanged approval.

The Visual Studio backend fixture covers modification, bootstrapper arguments,
stale approval, restart and inspection of the originally selected instance.
The fake APT runtime covers the approved index refresh and package invocation.
The existing Tooling fixtures cover managed corruption rejection, environment
lock identities and Windows developer environment behavior.

## Live Linux x64

The managed publication fault harness used pinned release downloads and an
isolated copy of a verified store. Killing the provisioner before managed
tool publication left the reviewed plan unchanged. Explicit retry published
verified tools. The same harness interrupted environment lock publication and
vcpkg dependency receipt publication, retried both and verified the results.

A previously published managed Linux lock was used to scaffold a Project SDK
library and run a workflow. Configure, build and CTest finished with exit
code 0. The persisted workflow result reported `succeeded`. The legacy
environment lock also verified under its original SHA-256
`b54bd747ee5ae8d6ac037f0e57c43024269bd284ac283af8184e3e0b400b57f5`.

NativeAOT Host IPC smoke passed with a separate NativeAOT Client consumer,
including managed `PlanFix` and the existing Host Doctor and Fix path.
The NativeAOT CLI planned, verified, reconciled and bound the installed pinned
Ninja instance. The integration executable passed, including typed plan JSON
round-trip and invalid approval rejection before any store mutation.

## Follow-up

Windows Visual Studio and package manager behavior was exercised with fixtures.
Live Windows installer, macOS bootstrap and live system package installs on
those platforms require their own acceptance hosts. Clean-machine Windows
bootstrap, macOS Xcode and LLVM provisioning, and controller-side Provisioning
Scripting SDK integration are future increments.
