# P9.C Workspace retention roots verification

[Completeness and retention contract](../adr/0023-reference-completeness-and-retention-roots.md) · [Persistence inventory](../persistence/persistence-inventory.md) · [CLI reference](../ru/reference/cli.md#workspace-reference-coverage-и-retention)

## Native authority and coverage

“Enumerated” refers to the stated authority and schema under the coordinated boundary. For registered stores, the domain ID is the registered UUID. For the Workspace catalog and its evidence store, domain IDs are derived from the catalog UUID. Cross-store provenance uses native IDs and requires an explicit route. Placement, Workspace usage, ownership, retention and recovery obligations are separate observations.

| Authority and native identity | Publication, mutation and observation boundary | Enumerated evidence, retention and remaining coverage |
| --- | --- | --- |
| Workspace Catalog SQLite v1 and evidence Document Store v13. Workspace UUID, revision, mutation UUID, codec 25 document IDs. | Immutable evidence is published first, then the catalog transaction commits bindings, revision and receipt. Catalog and evidence leases cover the committed rows and documents. | Committed mutations root descriptors, receipts and adoption plans. Binding inventory records usage. Only explicit catalog claims establish Workspace ownership. |
| Document Store registered schemas v2–v13. Document IDs, framed blob SHA-256, native reference and pin roles and names. | Native CAS payload publication precedes SQLite publication. Named references, pins and migration equivalence have separate catalog records. The Document Store lease fences enumeration. | Named references and pins are independent authoritative roots. Documents require retained stored bytes. Migration equivalence has no retaining effect. Inventory hashes payloads within budget. Legacy workflow context bindings can leave partial coverage. |
| Indexed Action Cache v3 with reference index v1. Action key and output digest. | The CAS writer publishes bytes then commits the reference index under the store lease. | Live action keys retain required output bytes. Expired or absent index bindings do not synthesize roots. |
| Indexed artifacts v3, reference index v1, native manifest frames v1/v2. Operation receipt digest and artifact digests. | The indexed operation transaction publishes the manifest binding and current pin state after payload publication. Inspection uses the native manifest decoder under the CAS lease. | An indexed manifest keeps its own bytes. Pin state determines whether artifact payloads are required and retained or optional and unretained. Origin provenance does not pin the originating operation. Older JSON stashes can leave coverage unsupported. |
| Indexed corpus v3, corpus index v2. Inventory and payload hashes. | Committed corpus index records the immutable inventory and sorted payload set under the CAS lease. | The committed corpus inventory retains its required payloads. A campaign reference to an unregistered inventory cannot certify retention by itself. |
| Host ledger epochs 9–13. Operation ID, admission identity, authorized plan and terminal report IDs, dispatch and checkpoint digests, receipt digest and History origin. | Admission, dispatch and finalization use existing ledger transactions, immutable document publication and native checkpoint/receipt readers. Inspection uses the deployment lease and routes registered companion domains. | Admission roots attach to exact evidence. Active operations and durable recovery receipts protect current or recoverable execution evidence. Missing required recovery binding is an explicit obligation. Native process terminal evidence is retained. Historical inline bindings and complete process-attempt inventories can remain partial. Run-directory files outside registered authorities require their owning contract. |
| Lore snapshot manifests and supported historical manifest/pointer pairs. Original uppercase snapshot ID and context-qualified Lore object hash. | Native manifest publication follows file content publication. The registered Lore lease and native object reader fence and validate manifest-bound objects. | Published snapshots root their verified manifest-bound objects. Execution references supply provenance. Private and unregistered object namespaces have no complete orphan enumeration. |
| History SQLite v7/v8. Stable run identities, typed v8 origin operation and report, Host acknowledgement and pending imports. | The History import commits rows under its database lease. The Host separately records acknowledgement. | Typed origins and indexed run bindings are projected. History measurements and legacy imports remain derived observations. Legacy origin layouts and unregistered remote routes leave explicit gaps. |
| Pipeline SQLite v5 and manifests in Document Store v5. Operation IDs, stage IDs qualified by operation, attempt IDs and child launch identities. | Pipeline commits stage/child evidence after manifest publication, under the ledger lease. | The committed pipeline roots its manifest. Recoverable stages and recorded child launches stay visible. A known child operation binding is provenance. Opaque stage state and external provider attempts preclude complete authority. |
| Native Experiment controller v4. Plan approval, retained workflow identity, pipeline/report and source bundle IDs. | The controller publishes approved plans and workflow evidence using native reader contracts and its deployment lease. | Approved controller evidence is rooted. Nested reports and remote execution/source authorities can remain open. |
| Campaign Document Stores v6–v9 and historical Document Stores v10–v12. Definition, trial and result IDs, historical schedule/series/batch/completion/seal document IDs, corpus digests. | Immutable documents and pins publish independently of trial intent/outcome journals and terminal publication. The Document Store and indexed CAS leases fence their individual observations. | Native published documents, historical bindings, named retention and corpus indexes are covered. An incomplete or uncertain trial, selected attempt journal, or unsealed publication prefix is an unresolved protection obligation until its separate P8 authority is represented. Off-store logs and recovery bundles remain scoped to their original readers. |
| Managed Tooling store and host identity. Environment lock v1/v2, package archive and installation tree digests, host UUID. | Native lock publication and managed store tree verification use the existing Tooling store lease. Project provisioning publishes receipts through its own journal and effect boundaries. | Published locks declare roots. Package/archive and installation provenance have no automatic retaining effect. Historical lock aliases, unreferenced installs, project receipt inventory and pending effects can leave coverage partial. |

## Typed API

Use the existing Document Store graph namespace. The coordinator that supplies `scope` and `providers` owns the offline lease protocol and must verify the placements and revision vector under those leases. Without that boundary use `GraphConsistency.BestEffort`.

```csharp
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

// scope, providers and cancellationToken come from the offline coordinator.
ResourceGraphResult graph = await ResourceGraphResolver.ObserveAsync(
    scope, providers, GraphConsistency.Offline, ct: cancellationToken);

RetentionAnalysisResult retention = RetentionReachability.Analyze(
    graph, explain: requestedResource, ct: cancellationToken);
bool generationMatches = ReferenceObservationIdentity.Verify(graph, cancellationToken);

if (generationMatches && retention.Complete)
{
    foreach (ResourceRetention row in retention.Resources)
    {
        Console.WriteLine($"{row.Resource.Kind} {row.Resource.NativeId} {row.Classification}");
    }
}
```

A witness references an index in `graph.Roots` and records the resource identities and family along each step. For a partially observed graph the available witnesses still explain positive observations. Negative reachability requires generation integrity, a complete inventory and a closed authority boundary.

## Verification fixtures

- The typed model compares the optimized traversal against an independent seeded fixed-point implementation over root changes, DAGs, cycles, mixed edges, repeated native IDs, and cross-domain targets. It exercises missing targets, absence of certification, interrupted provider enumeration, stale or edited generations, budget exhaustion and cancellation.
- The production CLI fixture covers Document Store references and pins, a shared resource with independent witnesses, native pipeline and History, indexed action and corpus roots, Lore snapshots, published environment locks, writer lease refusal, unchanged evidence bytes, a corrupt payload, a missing payload and generation changes after a catalog revision.
- The historical adoption fixture checks the original operation replay and unchanged native evidence for epochs 9–13. The retention checks use exact admitted identities and epoch 13 dispatch receipt protection. The archived epoch 9 writer and its explicit epoch 10 fixture upgrade exercise old reader contracts.
- The binary workflow fixture inspects the native indexed artifact manifest on both sides of the existing unpin operation. The P8 fault fixture inspects a real interrupted campaign trial and checks that its uncertain outcome prevents a negative classification without changing Document Store bytes.
- Existing domain regression suites cover independent lifecycle behavior for archived workflows and indexed CAS, source-bound execution, Tooling, History, Pipeline and Campaign recovery.

## Linux x64 measurements

The typed .NET harness measures independently from the production fixtures. Each size runs one warm-up and three measured repetitions. It separates provider enumeration, root declaration, graph construction, digest creation and verification, traversal and a bounded explanation query. Root declaration is included in provider time. Process peak working set is cumulative across cases. Managed allocation includes the whole measured call and is distinct from live heap size.

```text
dotnet run --project tests/CMakeWorkflow.Storage.Documents.Tests -c Release -p:TreatWarningsAsErrors=true -- --workspace-retention-measure
```

The cases vary Workspace count (1–4), concentration of targets in a second domain, roots, retaining-edge fraction, and backward edges in the retaining graph. The 1k retaining graph is acyclic. Timing ranges are milliseconds. Memory is decimal MB and peak reports the highest process reading for the case.

| Resources / edges | Roots | Total | Provider | Graph | Root declaration | Traversal | Explanation | Seal / verify | Managed allocation | Peak working set |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 / 2,000 | 4 | 25–42 | 4.5–15.1 | 5.1–24.4 | 0.010–0.016 | 3.6–8.0 | 0.031–0.042 | 2.9–5.7 / 3.0–4.1 | 4.85 | 82 |
| 10,000 / 20,000 | 16 | 230–253 | 42–60 | 84–123 | 0.066–0.095 | 17–24 | 0.059–0.097 | 26–33 / 25–31 | 51.08–51.10 | 121 |
| 10,000 / 80,000 | 24 | 295–311 | 26–50 | 116–121 | 0.035–0.110 | 26–41 | 0.036–0.054 | 54–57 / 54–59 | 123.42–123.43 | 184 |
| 40,000 / 160,000 | 32 | 799–875 | 75–112 | 297–407 | 0.028–0.033 | 161–197 | 3.8–5.2 | 104–111 / 110–135 | 317.22 | 339 |
| 100,000 / 400,000 | 48 | 1,944–2,144 | 187–260 | 670–814 | 0.052–0.063 | 447–526 | 7.3–10.2 | 276–379 / 279–327 | 789.43 | 620 |

For 40k resources and 160k edges, P9.B measured 255–303 ms and 269 MB allocated through graph construction. P9.C spent 393–486 ms in provider enumeration and graph construction using different synthetic data, followed by separate generation, traversal and explanation work. The P9.C harness has no SQLite, filesystem I/O or JSON serialization, so these results describe the in-memory implementation. [P9.B baseline measurements](p9-b-workspace-reference-graph-verification.md#linux-x64-measurements).

## Local Linux x64 acceptance

| Gate | Result |
| --- | --- |
| Strict Release solution build | Zero warnings and errors. |
| Linux x64 NativeAOT | Strict publish and production CLI checks passed, including independent shared roots, Lore and Tooling evidence, offline contention, missing and corrupt evidence, and stale generations. |
| Managed .NET library tests | Workspace Catalog and graph regressions, seeded retention tests, Document Store, Pipeline persistence, History and Tooling passed. |
| Historical Workspace adoption | Native CLI preserved exact replay, input roots and original evidence for epochs 9–13. Epoch 13 also resolved native dispatch receipt recovery roots. |
| Recovery and native storage regressions | Host persistence with fault injection, checkpoint and cancellation recovery, source-bound execution, offline deployment lifecycle, native artifact pin state, archived workflows and indexed CAS passed. |
| Campaign recovery | Fault-injected graph mutation, queue mutation and weak-memory replay passed. Inspection preserved the interrupted trial's bytes and left uncertain retention indeterminate. |
| Official Cap’n Proto generator and repository graph | Generated observation bindings matched the compiler output. `graphify update .` passed. |

## Acceptance boundaries

Partial, unavailable, unsupported or corrupt authorities stay explicit in results. Current observations can report a retaining path in a shared domain, while negative classification stays indeterminate even when every known local binding was selected. Incomplete protection blocks a negative classification for the entire requested scope. The defaults are 10,000 resources, 40,000 references and 256 MiB of provider payload reads. Callers can request up to 250,000 resources, 1,000,000 references and 4 GiB. Separate root and ownership records are each capped by the reference limit. Some native readers have independent read limits for checkpoint reconstruction and receipt bindings. The graph holds visited resources, edges, roots and the result in memory.

The repository’s fast gate runs the managed model on Linux, Windows and macOS. The Linux native lane runs the production CLI fixtures. The existing historical workflow supplies archived producers. Local results apply to Linux x64. Windows and macOS compile, test and runtime results require their respective CI runners. [Prerequisites for P9.D, P9.E and P9.F](../adr/0023-reference-completeness-and-retention-roots.md#deferred-lifecycle-work).
