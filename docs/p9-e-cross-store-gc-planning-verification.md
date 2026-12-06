# P9.E cross-store collection planning verification

## Native capability matrix

| Resource family and schema | Native unit and coverage | Planning disposition |
| --- | --- | --- |
| Standalone Document Store SQLite schema 2, CAS v2 | Each verified blob and every descriptor naming it. Provider inventories descriptors, typed references, named roots and pins. Workspace catalog supplies P9.D obligations and scope. | Coordinated offline planning and revalidation. Requires quiescent SQLite, empty action, operation and staging directories, no migration equivalence and no mapped reader on the blob. |
| Document Store execution/report schemas 3–5 | Execution evidence and descriptor/blob combinations can carry independent lifecycle obligations. Native pin coverage alone leaves those obligations open. | Observation only pending execution/recovery adapter proof. |
| Document-aware indexed CAS, direct indexed blobs, action cache, artifact manifests and payloads, corpus | Physical payloads can be shared across action, artifact, corpus and document indices. | Observation only pending one complete physical reference index and matching native effect contract. |
| Campaign document schemas 6–9, unsealed publication and corpus | Journals, admission, selected attempts and recovery may still need documents. | Observation only pending closed trial and publication authority. |
| Historical measurement schemas 10–12 and Workspace evidence schema 13 | Historical aliases, retention enforcement and intrinsic catalog authority. | Observation only. |
| Host ledger, Pipeline, History, Experiment Controller, Lore, Tooling and environment state | Active/recovery ledger, opaque pipeline evidence, history aliases, private Lore namespaces and provisioning receipts have their own authority. | Existing readers report references and gaps. Native effects require separate lifecycle contracts. |
| Independently shared stores and unresolved consumers | Registered peers alone cannot establish closure against independent writers. | Blocked by open authority. |

P9.E uses the full verified reference universe for selected Workspaces. A target domain filter restricts proposed effects and leaves cross-domain references in the proof. Any incomplete relevant graph, uncoordinated scan, unverified obligation or ambiguous clock blocks proof. The first adapter requires a dedicated placement. Writers outside the existing deployment lease protocol must be excluded operationally.

A retain edge participates in protection traversal. A required non-retaining edge participates in removal ordering. An optional non-retaining edge can outlive its target. A surviving required source blocks its target, and that block propagates. The model blocks cross-unit cycles and their dependents because the initial contract cannot apply an atomic multi-unit change.

An effect lists the descriptors and physical blob it covers. Reclaim estimates add each eligible blob file length once. Filesystem allocation, hard links and SQLite page reuse can change the actual space recovered. Candidate inspection reports shared-descriptor blob bytes, protected resources and unresolved references. Administrative evidence stays in the catalog's dedicated registry tables.

## SDK and review

```csharp
CollectionPlanningResult candidates = CollectionPlanner.Analyze(
    graph, retentionInventory, scope, observedNativeUnits, observedUtc, ct: default);
CollectionPlan plan = CollectionPlan.Decode(canonicalFrame);
CollectionReceipt receipt = await catalog.ApproveCollectionPlanAsync(
    canonicalFrame, exactSha256, reviewOperation, principal, cancellationToken);
```

Use the CLI for production coordinated capture and revalidation. A caller constructing its own graph and native observations must establish the same boundary. Approval writes a local review receipt and checks the plan against current Workspace revisions. Revalidation checks the exact approval, catalog and boundary, reobserves with the stored budgets, reevaluates time-dependent obligations once and compares the same candidate set and ordered effects. Elapsed TTL does not remove a native hold. A clock rollback, changed effect closure or unavailable offline lease prevents successful verification.

Registry migration requires Workspace Catalog schema 2, with one offline transaction adding the planning tables and schema identity. Existing retention and Workspace rows and operation records retain their identities. Earlier binaries reject the new schema. Restore a pre-upgrade backup if a downgrade is required, with the corresponding loss of newer planning metadata. Retry an interrupted export with the same operation UUID and options. The registry holds the immutable plan whether or not the export file exists.

## Verification and measurement

The seeded managed model varies required and optional edges, retention and recovery roots, cycles, physical groups, active readers, coverage and candidate budgets. It compares eligible units with an independent repeated-search model that only removes units whose required incoming sources have already gone.

The production CLI fixture provisions schema 2 storage, publishes and approves a nonempty plan, verifies replay and integrity, and repeats verification after adding a native hold. It compares the target database bytes before and after the read-only protocol. The isolated fault CLI exercises the evidence and transaction boundaries for both publication and approval.

Run the managed model and baseline with `--workspace-collection-tests` and `--workspace-collection-measure` on the Storage.Documents test project. The typed measurement fixture times graph observation, retention evaluation, closure and Cap’n Proto roundtrip separately for a dependency chain with deduplicated descriptor groups.

### Linux x64 synthetic baseline

One Release run with .NET SDK 10.0.114. Times are milliseconds. Wire covers encoding and strict decode with canonical roundtrip. Allocation is per row and peak RSS is cumulative across the four rows in one process. This fixture uses in-memory inventories and performs no native reads.

| Resources / references | Units | Unit creation | Observation | Retention | Closure | Candidate digest | Wire | Plan bytes | Allocated bytes | Peak RSS bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 / 2,000 | 333 | 15.03 | 164.27 | 13.14 | 27.79 | 2.26 | 43.86 | 122,040 | 9,082,544 | 71,139,328 |
| 10,000 / 20,000 | 3,333 | 9.60 | 354.53 | 91.18 | 85.63 | 6.33 | 215.33 | 1,214,040 | 96,294,104 | 111,173,632 |
| 40,000 / 160,000 | 10,000 | 20.40 | 814.87 | 191.49 | 200.28 | 25.05 | 161.11 | 3,640,768 | 441,907,416 | 204,804,096 |
| 100,000 / 400,000 | 10,000 | 50.67 | 1,480.24 | 461.73 | 346.33 | 5.47 | 104.80 | 3,640,768 | 965,147,928 | 410,005,504 |

The largest graph took about 2.45 seconds across the reported phases. The closure cost includes verifying the graph generation and deterministic ready-queue ordering. P9.C and P9.D published timings cover different workloads. Native store enumeration, registry transactions, live revalidation latency and varied policy and hold counts remain outside this performance baseline.

## Current limits

The effect count shares the candidate limit. Canonical frames use a fixed 16 MiB ceiling. Per-resource explanation selects its containing native unit. The live coordinator is exposed through the CLI. The .NET planning API consumes graph, retention and native observations supplied by its caller. Validation reports changed graph, retention or native preconditions as authority-level outcomes. Individual changed references and roots can be inspected through the existing graph and retention commands.

For P9.F, the straightforward first execution candidate is a standalone blob-and-descriptors unit. It requires the existing store fence to cover revalidation, descriptor pruning and recoverable reclamation. Cross-store cycles, artifact and corpus indices, campaign journals, execution ledgers and independent consumers require further native authority or effect contracts.

## Local acceptance

Linux x64 passed the strict Release solution build, the seeded collection model, the official Cap’n Proto regeneration comparison and the NativeAOT collection fixture. The fixture exercised the eight publication and approval fault boundaries, positive collection proof, exact replay, retained documents and leases, blocked revalidation during a writer lease or mapped read, and invalidation after a new hold. The measured CLI calls for that fixture were 34.56 ms for publication, 31.36 ms for approval and 25.51 ms for verification, including process startup. The plan frame was 1,112 bytes.

Local regressions passed for Workspace catalog, graph, retention reachability, NativeAOT graph inspection, historical Workspace adoption and exact replay across epochs 9–13, workflow artifacts, Pipeline, History, Tooling and Campaign recovery. Platform runs for Windows x64 and macOS ARM64 are configured in CI. The local acceptance used read-only collection checks.
