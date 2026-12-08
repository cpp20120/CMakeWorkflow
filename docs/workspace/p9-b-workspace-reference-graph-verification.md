# P9.B Workspace reference graph verification

[ADR 0022](../adr/0022-federated-workspace-reference-graph.md) records the authority audit and coverage matrix. The [persistence inventory](../persistence/persistence-inventory.md) records the authority and projection boundary.

## CLI

```text
CMakeWorkflow workspace --catalog CATALOG ownership inspect WORKSPACE
CMakeWorkflow workspace --catalog CATALOG graph inspect WORKSPACE --offline
CMakeWorkflow workspace --catalog CATALOG graph verify WORKSPACE --offline
CMakeWorkflow workspace --catalog CATALOG graph references WORKSPACE DOMAIN_ID Document DOCUMENT_ID --offline
CMakeWorkflow workspace --catalog CATALOG graph inspect WORKSPACE --resource DOMAIN_ID Operation OPERATION_ID --offline
```

All graph output is schema-versioned JSON. `inspect` and `references` return observations, including an incomplete graph. `verify --offline` returns a failure exit code for incomplete or inconsistent results. Best-effort results distinguish an observed target from a verified coordinated snapshot. `--max-resources`, `--max-references` and `--max-read-bytes` tune the inspection budget.

## Test coverage

- Seeded stateful graphs are compared with an independent fixed-point model after additions and removals. Fixtures mix cyclic and acyclic scopes, shared targets, repeated IDs in different kinds and domains, unknown semantics, absent and unsupported providers, missing required and optional targets, ownership conflicts, cancellation and limit handling.
- The production CLI fixture inspects a shared Document Store, a native pipeline, History, an indexed action cache and an indexed corpus. It checks dependency resolution, absence of implicit ownership, unchanged evidence bytes, refusal while a writer holds its lease, and missing-blob diagnostics.
- The historical adoption harness inspects admitted operation lifecycles across epochs 9–13. Epochs 9 and 10 use an archived epoch-9 writer and a separate explicit fixture upgrade to epoch 10.
- The fast CI gate compiles on Linux, Windows and macOS with warnings as errors and runs the graph model. The Linux native lane runs the producer fixture through NativeAOT. The manual historical matrix supplies the archived writer.

## Linux x64 measurements

The typed .NET harness uses synthetic cyclic graphs with uniform outgoing degree. After one warm-up, each row reports the range of three runs of provider enumeration, graph indexing, traversal and deterministic projection construction. Memory reports total managed bytes allocated during the measured call. SQLite, filesystem I/O, JSON serialization and process RSS are outside these measurements.

| Resources | Edges | Elapsed range | Allocated range |
| ---: | ---: | ---: | ---: |
| 1,000 | 2,000 | 8.5–37.6 ms | 3.39–3.40 MB |
| 10,000 | 20,000 | 41.7–119.4 ms | 37.66–39.90 MB |
| 10,000 | 80,000 | 123.1–159.8 ms | 113.92 MB |
| 40,000 | 160,000 | 255.2–302.9 ms | 269.23 MB |

Run the harness with `dotnet run --project tests/CMakeWorkflow.Storage.Documents.Tests -c Release -- --workspace-graph-measure`. These local measurements characterize the current in-memory resolver and provide no production I/O scalability guarantee.

## Local verification results

| Check | Linux x64 result |
| --- | --- |
| Strict Release solution build | Passed with zero warnings and errors. |
| Graph model and P9.A catalog regression | Passed, including shared ownership, unknown semantics, missing required targets and exact Workspace mutation retry. |
| NativeAOT production graph | Passed native Document Store, pipeline, History, action index v1 and corpus index v2 fixtures. Verified shared usage, unchanged storage bytes, offline writer-lease refusal, and dangling-target diagnostics. |
| NativeAOT historical Host graph | Passed epochs 9–13. Each graph resolved the original execution ID and its admitted input. Ledger and Document Store bytes and exact replay were preserved. |
| Independent regressions | Host, source-bound execution, Pipeline persistence and migration, Tooling, History, indexed CAS archive and offline deployment lifecycle passed. |
| Repository graph | `graphify update .` passed. |

## Acceptance boundaries

Windows and macOS runtime results require their respective hosts. Source, controller, campaign and Tooling providers publish explicit gaps for contracts outside the current registered placements. The graph API has no path for authorizing deletion or updating ownership, pins or retention.
