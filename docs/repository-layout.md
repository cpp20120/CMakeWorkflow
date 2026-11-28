# Repository layout migration

Baseline `533a35d`. The root solution contains the same 38 projects.
The tracked inventory includes 19 additional projects built through their
existing example, tool, benchmark or test entry points.

| Category | Projects |
| --- | ---: |
| production | 25 |
| test | 25 |
| benchmark | 4 |
| example | 2 |
| embedded SDK template | 1 |

```text
src/
  CMakeWorkflow/                     CLI, resources and CMake target bridge
  CMakeWorkflow.*/                   Runtime libraries and SDKs
  Capnp.Managed*/                    Runtime, compiler, schema and MSBuild integration
tests/
  CMakeWorkflow.IntegrationTests/    Standalone CLI regression executable
  *.Tests/                           Component, Host and interoperability projects
  *.AotSmoke/                        Published executable and package acceptance
  fixtures/                          Shared CMake workloads
  infrastructure/                    Platform, SDK and SSH acceptance harnesses
benchmarks/                          Four projects and the startup measurement app
tools/scripts/                       Build, release and maintenance utilities
examples/                            Standalone examples and exported workflows
schemas/                             Public JSON schemas
docs/                                Architecture, ADRs and verification
.github/                             CI and release workflows
CMakeWorkflow.slnx
Directory.Build.props
README.md
LICENSE
```

CI uses paths relative to the checkout. Project references and linked inputs use
paths relative to the owning project. The build continues to discover the
existing root `Directory.Build.props` without a second root build configuration.
The SDK templates remain embedded with their existing resource names. The
Cap’n Proto schemas and generated production bindings remain together, while
the C++ interoperability oracle is owned by its test project.

Pre-migration project paths are listed on the left. Use the paths on the right
for current commands. Historical results and archived executable paths in
earlier verification reports retain their original provenance.

| Before | After |
| --- | --- |
| `CMakeWorkflow.Binary.Capnp.AotSmoke/CMakeWorkflow.Binary.Capnp.AotSmoke.csproj` | `tests/CMakeWorkflow.Binary.Capnp.AotSmoke/CMakeWorkflow.Binary.Capnp.AotSmoke.csproj` |
| `CMakeWorkflow.Binary.Capnp.Benchmarks/CMakeWorkflow.Binary.Capnp.Benchmarks.csproj` | `benchmarks/CMakeWorkflow.Binary.Capnp.Benchmarks/CMakeWorkflow.Binary.Capnp.Benchmarks.csproj` |
| `CMakeWorkflow.Binary.Capnp.Tests/CMakeWorkflow.Binary.Capnp.Tests.csproj` | `tests/CMakeWorkflow.Binary.Capnp.Tests/CMakeWorkflow.Binary.Capnp.Tests.csproj` |
| `CMakeWorkflow.Binary.Capnp/CMakeWorkflow.Binary.Capnp.csproj` | `src/CMakeWorkflow.Binary.Capnp/CMakeWorkflow.Binary.Capnp.csproj` |
| `CMakeWorkflow.CMake/CMakeWorkflow.CMake.csproj` | `src/CMakeWorkflow.CMake/CMakeWorkflow.CMake.csproj` |
| `CMakeWorkflow.Campaigns.Tests/CMakeWorkflow.Campaigns.Tests.csproj` | `tests/CMakeWorkflow.Campaigns.Tests/CMakeWorkflow.Campaigns.Tests.csproj` |
| `CMakeWorkflow.Campaigns/CMakeWorkflow.Campaigns.csproj` | `src/CMakeWorkflow.Campaigns/CMakeWorkflow.Campaigns.csproj` |
| `CMakeWorkflow.Client.AotSmoke/CMakeWorkflow.Client.AotSmoke.csproj` | `tests/CMakeWorkflow.Client.AotSmoke/CMakeWorkflow.Client.AotSmoke.csproj` |
| `CMakeWorkflow.Client/CMakeWorkflow.Client.csproj` | `src/CMakeWorkflow.Client/CMakeWorkflow.Client.csproj` |
| `CMakeWorkflow.Contracts.Tests/CMakeWorkflow.Contracts.Tests.csproj` | `tests/CMakeWorkflow.Contracts.Tests/CMakeWorkflow.Contracts.Tests.csproj` |
| `CMakeWorkflow.Contracts/CMakeWorkflow.Contracts.csproj` | `src/CMakeWorkflow.Contracts/CMakeWorkflow.Contracts.csproj` |
| `CMakeWorkflow.Core/CMakeWorkflow.Core.csproj` | `src/CMakeWorkflow.Core/CMakeWorkflow.Core.csproj` |
| `CMakeWorkflow.Developer.AotSmoke/CMakeWorkflow.Developer.AotSmoke.csproj` | `tests/CMakeWorkflow.Developer.AotSmoke/CMakeWorkflow.Developer.AotSmoke.csproj` |
| `CMakeWorkflow.Developer/CMakeWorkflow.Developer.csproj` | `src/CMakeWorkflow.Developer/CMakeWorkflow.Developer.csproj` |
| `CMakeWorkflow.EtwStackReader/CMakeWorkflow.EtwStackReader.csproj` | `src/CMakeWorkflow.EtwStackReader/CMakeWorkflow.EtwStackReader.csproj` |
| `CMakeWorkflow.History.Tests/CMakeWorkflow.History.Tests.csproj` | `tests/CMakeWorkflow.History.Tests/CMakeWorkflow.History.Tests.csproj` |
| `CMakeWorkflow.History/CMakeWorkflow.History.csproj` | `src/CMakeWorkflow.History/CMakeWorkflow.History.csproj` |
| `CMakeWorkflow.Host.Tests/CMakeWorkflow.Host.Tests.csproj` | `tests/CMakeWorkflow.Host.Tests/CMakeWorkflow.Host.Tests.csproj` |
| `CMakeWorkflow.Host/CMakeWorkflow.Host.csproj` | `src/CMakeWorkflow.Host/CMakeWorkflow.Host.csproj` |
| `CMakeWorkflow.Pipelines.Coordinator.Tests/CMakeWorkflow.Pipelines.Coordinator.Tests.csproj` | `tests/CMakeWorkflow.Pipelines.Coordinator.Tests/CMakeWorkflow.Pipelines.Coordinator.Tests.csproj` |
| `CMakeWorkflow.Pipelines.Coordinator/CMakeWorkflow.Pipelines.Coordinator.csproj` | `src/CMakeWorkflow.Pipelines.Coordinator/CMakeWorkflow.Pipelines.Coordinator.csproj` |
| `CMakeWorkflow.Pipelines.Federation.Tests/CMakeWorkflow.Pipelines.Federation.Tests.csproj` | `tests/CMakeWorkflow.Pipelines.Federation.Tests/CMakeWorkflow.Pipelines.Federation.Tests.csproj` |
| `CMakeWorkflow.Pipelines.Federation/CMakeWorkflow.Pipelines.Federation.csproj` | `src/CMakeWorkflow.Pipelines.Federation/CMakeWorkflow.Pipelines.Federation.csproj` |
| `CMakeWorkflow.Pipelines.GitHub.Tests/CMakeWorkflow.Pipelines.GitHub.Tests.csproj` | `tests/CMakeWorkflow.Pipelines.GitHub.Tests/CMakeWorkflow.Pipelines.GitHub.Tests.csproj` |
| `CMakeWorkflow.Pipelines.GitHub/CMakeWorkflow.Pipelines.GitHub.csproj` | `src/CMakeWorkflow.Pipelines.GitHub/CMakeWorkflow.Pipelines.GitHub.csproj` |
| `CMakeWorkflow.Pipelines.Persistence.Tests/CMakeWorkflow.Pipelines.Persistence.Tests.csproj` | `tests/CMakeWorkflow.Pipelines.Persistence.Tests/CMakeWorkflow.Pipelines.Persistence.Tests.csproj` |
| `CMakeWorkflow.Pipelines.Persistence/CMakeWorkflow.Pipelines.Persistence.csproj` | `src/CMakeWorkflow.Pipelines.Persistence/CMakeWorkflow.Pipelines.Persistence.csproj` |
| `CMakeWorkflow.Pipelines.Tests/CMakeWorkflow.Pipelines.Tests.csproj` | `tests/CMakeWorkflow.Pipelines.Tests/CMakeWorkflow.Pipelines.Tests.csproj` |
| `CMakeWorkflow.Pipelines/CMakeWorkflow.Pipelines.csproj` | `src/CMakeWorkflow.Pipelines/CMakeWorkflow.Pipelines.csproj` |
| `CMakeWorkflow.Profiling.AotSmoke/CMakeWorkflow.Profiling.AotSmoke.csproj` | `tests/CMakeWorkflow.Profiling.AotSmoke/CMakeWorkflow.Profiling.AotSmoke.csproj` |
| `CMakeWorkflow.Profiling.Tests/CMakeWorkflow.Profiling.Tests.csproj` | `tests/CMakeWorkflow.Profiling.Tests/CMakeWorkflow.Profiling.Tests.csproj` |
| `CMakeWorkflow.Profiling/CMakeWorkflow.Profiling.csproj` | `src/CMakeWorkflow.Profiling/CMakeWorkflow.Profiling.csproj` |
| `CMakeWorkflow.Scripting.AotSmoke/CMakeWorkflow.Scripting.AotSmoke.csproj` | `tests/CMakeWorkflow.Scripting.AotSmoke/CMakeWorkflow.Scripting.AotSmoke.csproj` |
| `CMakeWorkflow.Scripting/CMakeWorkflow.Scripting.csproj` | `src/CMakeWorkflow.Scripting/CMakeWorkflow.Scripting.csproj` |
| `CMakeWorkflow.Sources.Tests/CMakeWorkflow.Sources.Tests.csproj` | `tests/CMakeWorkflow.Sources.Tests/CMakeWorkflow.Sources.Tests.csproj` |
| `CMakeWorkflow.Sources/CMakeWorkflow.Sources.csproj` | `src/CMakeWorkflow.Sources/CMakeWorkflow.Sources.csproj` |
| `CMakeWorkflow.Storage.Documents.AotSmoke/CMakeWorkflow.Storage.Documents.AotSmoke.csproj` | `tests/CMakeWorkflow.Storage.Documents.AotSmoke/CMakeWorkflow.Storage.Documents.AotSmoke.csproj` |
| `CMakeWorkflow.Storage.Documents.Benchmarks/CMakeWorkflow.Storage.Documents.Benchmarks.csproj` | `benchmarks/CMakeWorkflow.Storage.Documents.Benchmarks/CMakeWorkflow.Storage.Documents.Benchmarks.csproj` |
| `CMakeWorkflow.Storage.Documents.Tests/CMakeWorkflow.Storage.Documents.Tests.csproj` | `tests/CMakeWorkflow.Storage.Documents.Tests/CMakeWorkflow.Storage.Documents.Tests.csproj` |
| `CMakeWorkflow.Storage.Documents/CMakeWorkflow.Storage.Documents.csproj` | `src/CMakeWorkflow.Storage.Documents/CMakeWorkflow.Storage.Documents.csproj` |
| `CMakeWorkflow.Tooling.Tests/CMakeWorkflow.Tooling.Tests.csproj` | `tests/CMakeWorkflow.Tooling.Tests/CMakeWorkflow.Tooling.Tests.csproj` |
| `CMakeWorkflow.Tooling/CMakeWorkflow.Tooling.csproj` | `src/CMakeWorkflow.Tooling/CMakeWorkflow.Tooling.csproj` |
| `CMakeWorkflow.csproj` | `src/CMakeWorkflow/CMakeWorkflow.csproj` |
| `Capnp.Managed.AotSmoke/Capnp.Managed.AotSmoke.csproj` | `tests/Capnp.Managed.AotSmoke/Capnp.Managed.AotSmoke.csproj` |
| `Capnp.Managed.Benchmarks/Capnp.Managed.Benchmarks.csproj` | `benchmarks/Capnp.Managed.Benchmarks/Capnp.Managed.Benchmarks.csproj` |
| `Capnp.Managed.CodeGen.AotSmoke/Capnp.Managed.CodeGen.AotSmoke.csproj` | `tests/Capnp.Managed.CodeGen.AotSmoke/Capnp.Managed.CodeGen.AotSmoke.csproj` |
| `Capnp.Managed.CodeGen.Benchmarks/Capnp.Managed.CodeGen.Benchmarks.csproj` | `benchmarks/Capnp.Managed.CodeGen.Benchmarks/Capnp.Managed.CodeGen.Benchmarks.csproj` |
| `Capnp.Managed.CodeGen.Tests/Capnp.Managed.CodeGen.Tests.csproj` | `tests/Capnp.Managed.CodeGen.Tests/Capnp.Managed.CodeGen.Tests.csproj` |
| `Capnp.Managed.CodeGen/Capnp.Managed.CodeGen.csproj` | `src/Capnp.Managed.CodeGen/Capnp.Managed.CodeGen.csproj` |
| `Capnp.Managed.Compiler/Capnp.Managed.Compiler.csproj` | `src/Capnp.Managed.Compiler/Capnp.Managed.Compiler.csproj` |
| `Capnp.Managed.Schema/Capnp.Managed.Schema.csproj` | `src/Capnp.Managed.Schema/Capnp.Managed.Schema.csproj` |
| `Capnp.Managed.Tests/Capnp.Managed.Tests.csproj` | `tests/Capnp.Managed.Tests/Capnp.Managed.Tests.csproj` |
| `Capnp.Managed/Capnp.Managed.csproj` | `src/Capnp.Managed/Capnp.Managed.csproj` |
| `ProjectSdk/ecosystem-v1/Consumer.csproj` | `src/CMakeWorkflow.CMake/ProjectSdk/ecosystem-v1/Consumer.csproj` |
| `examples/scripting/Matrix/Matrix.csproj` | `examples/scripting/Matrix/Matrix.csproj` |
| `examples/scripting/NativeFragments/NativeFragments.csproj` | `examples/scripting/NativeFragments/NativeFragments.csproj` |
| `tests/CMakeWorkflow.IntegrationTests.csproj` | `tests/CMakeWorkflow.IntegrationTests/CMakeWorkflow.IntegrationTests.csproj` |

The move inventory also includes the CLI's former root `Commands/` and entry
point, SDK template resources, the CMake bridge, shared test fixtures, the
interop oracle, the engineering scripts and the recorded example manifests.
Git shows exact and edited renames with the following commands.

```bash
git diff --cached --summary -M30
git diff --cached --stat -M30
git diff --check HEAD
```
