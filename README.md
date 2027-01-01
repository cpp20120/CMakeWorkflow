# CMakeWorkflow

CMakeWorkflow is a cross-platform workflow orchestration engine for native development.

Built on .NET 10, it coordinates CMake builds, tests, benchmarks, profiling, remote execution, and external CI workflows through a unified execution model.

It provides explicit DAG planning, durable operation tracking, crash recovery, provenance-aware artifacts, and performance history. Execution is available through a CLI, a persistent Host, and a typed .NET Client SDK.

CMake and Ninja manage native builds. CMakeWorkflow coordinates the operations around them.

[Production publishing with CoreCLR and ReadyToRun](docs/adr/0032-coreclr-readytorun.md)

## Build from source

```sh
dotnet restore CMakeWorkflow.slnx
dotnet build CMakeWorkflow.slnx -c Release -warnaserror
dotnet run --project src/CMakeWorkflow -c Release -- workflow plan examples/hello/workflow.json
```

See the [repository layout and project inventory](docs/architecture/repository-layout.md)
for source ownership, test entry points and the migration record.

## Host persistence

Fresh Host workspaces use native persistence for workflow and process requests.
JSON remains supported by the CLI and SDK. An existing native deployment needs a
separate offline approval for each epoch transition. See the [recovery guide](docs/en/workflows/recovery.md) and
[cutover verification](docs/persistence/p4-g-native-cutover-verification.md) for the remaining standalone and compatibility work.

## Documentation

- [Documentation index](docs/README.md)
- [Getting started](docs/en/getting-started.md) and [CLI reference](docs/en/reference/cli.md)
- [Compare two C++ builds in History](docs/en/history/history-compare-example.md) · [Пример сравнения сборок](docs/ru/history/history-compare-example.md)
- [Ready-to-run JSON workflows](examples/README.md)
- [Author workflows in C#](docs/en/workflows/scripting.md) · [русская версия](docs/ru/workflows/scripting.md)
- [Developer Lifecycle API and CLI](docs/en/workflows/developer-lifecycle.md) · [русская версия](docs/ru/workflows/developer-lifecycle.md)
- [Programmable engineering and History](docs/en/history/programmable-engineering.md) · [русская версия](docs/ru/history/programmable-engineering.md)
- [CMake and C/C++ formatting](docs/en/toolchains/cmake-format.md) · [русская версия](docs/ru/toolchains/cmake-format.md)
- [Clang formatting and analysis](docs/en/toolchains/clang-tools.md) · [русская версия](docs/ru/toolchains/clang-tools.md)
- [Engineering Kits](docs/en/toolchains/engineering-kits.md) · [русская версия](docs/ru/toolchains/engineering-kits.md)
- [Project SDK and managed toolchain quickstart](docs/en/toolchains/project-sdk.md)
- [Native Runtime, Interop, Qt and Graphics SDKs](docs/en/toolchains/sdk-ecosystem.md)
- [Compiler cache profiles and build statistics](docs/en/toolchains/compiler-cache.md)
- [Artifact storage, action reuse and History summaries](docs/en/storage/artifact-cas.md)
- [Host RPC and .NET workflow API](docs/en/sdk/workflow-authoring-api.md), [operation and History read API](docs/en/host/host-read-api.md)
- [Run a pinned Git experiment over SSH with vcpkg dependencies](docs/en/workflows/experiments.md#run-an-experiment-with-pinned-vcpkg-dependencies)
- [Use the .NET SDK from a separate project](docs/en/sdk/sdk-quickstart.md)
- [VS Code integration](docs/en/reference/integrations.md#vs-code-extension)
- [Документация на русском](docs/ru/README.md)

## Docker preview

[Docker and Compose workflows](docs/en/workflows/docker.md) include runnable inspection and service fixtures. Qualification is pending.
