# CMakeWorkflow documentation

**[English](README.md) · [Русский](../ru/README.md) · [Language index](../README.md)**

CMakeWorkflow is a standalone .NET 10 tool for **orchestrating work around CMake builds**. It models explicit dependency
graphs, runs CMake, Ninja/native executables and CTest, manages process cancellation and build-tree coordination, and
retains machine-readable evidence. CMake still owns native dependencies, compiler configuration, presets and incremental
compilation.

## Start here

**[Five-minute getting started](getting-started.md)** — build the CLI, plan and run `examples/hello`, inspect results,
then use an existing CMake build directory.

## User and integration guides

| Guide                                                 | What you will find                                                        |
|-------------------------------------------------------|---------------------------------------------------------------------------|
| [Architecture](reference/architecture.md)                       | Components, process boundaries, scheduler and provenance guarantees       |
| [C# workflow authoring](workflows/scripting.md)                | LINQ composition, manifests and durable dispatch from .NET                |
| [Workflow manifests](workflows/workflows.md)                    | Contexts, node types, dependencies, resources and examples                |
| [Pipelines v1 planning foundation](workflows/pipelines.md)      | Experimental cross-domain DAG contract and pure planner; no execution yet |
| [Typed recipes](workflows/recipes.md)                           | Benchmark generation, independent recipe versions and Host preparation    |
| [CLI reference](reference/cli.md)                               | Build/publish, commands and exit/JSON contracts                           |
| [External .NET API](../api/public-api.md)                 | SDK support boundary, exported types, signatures and source links         |
| [Results and History](history/results-and-history.md)         | JSONL, `run.json`, SQLite, comparisons and regression detection           |
| [Recovery](workflows/recovery.md)                               | Unknown effects, explicit reconciliation, audit and durability            |
| [Process execution](workflows/process-execution.md)             | Process DAGs, explicit resume, recovery evidence and one-shot claims      |
| [Profiling and campaigns](history/profiling-and-campaigns.md) | perf, ETW, Instruments, replay and DagFlow harness/fuzz                   |
| [Provisioning and IDE integration](reference/integrations.md)   | Doctor/Setup, CMake bridge, VS Code, limits of tests                      |
| [Local Host IPC](host/host-ipc.md)                         | Local JSON-RPC, NativeAOT, Doctor/Fix, operation lifecycle                |
| [Remote Host progress](host/remote-host.md)                | SSH SDK, durable execution, reconnect, cancellation and validation        |

## Design records

- [ADR-0001: Proposed MSBuild execution backend](adr/0001-msbuild-execution-backend.md) — **not implemented**.
- [ADR-0002: Local Host IPC](adr/0002-local-host-ipc.md) — transport and responsibility boundaries.

## Documentation contract

These pages describe the **current repository checkout**, not all previously distributed binaries. A successful build,
an available profiler tool or a present output file alone is not evidence of a valid workload or successful profiling
capture. Features with explicit caveats — especially recovery, historical measurements and native tracing — retain those
caveats in both languages.

Source files and schemas are authoritative when details change. Cross-repository compatibility (CLI, VS Code extension and SDK) should be
validated against the versions actually installed.
