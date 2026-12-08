# P9.D Workspace retention policies verification

[Authority, migration, mutation and lease design](../adr/0024-workspace-retention-authority.md) · [P9.C graph contract](../adr/0023-reference-completeness-and-retention-roots.md) · [CLI reference](../ru/reference/cli.md#workspace-retention-authority)

## Native enforcement coverage

| Family and authority | Declaration and effective protection | Verification, reconciliation and open scope |
| --- | --- | --- |
| Document Store document, schema 2–5. Campaign document, schema 6–9. | Exact pin and lease declarations install a separate native role-2 pin. Document-aware indexed CAS collection also reads these pins. | Verify descriptor, blob SHA-256 and exact pin edge. Resume or release only the qualified native name. The owning Document Store can continue using its independent references. |
| Document Store historical measurement schemas 10–12 and Workspace evidence schema 13. | Supported as observations and policy families. An explicit hold has unresolved enforcement. | Use existing immutable publications and domain roots. The P9.D adapter leaves those stores' specialized writers and collectors outside its mutation scope. |
| Direct blobs, Action Cache keys and indexed artifact manifests/payloads. | Policy and unresolved exact declarations. Native action, artifact receipt and corpus roots continue through their existing indexes. | Legacy or indexed collection can only honor native meanings in its own schema. A document hold protects the document's own blob, including in a combined indexed Document Store. It supplies no additional artifact or action guarantee. |
| Host admission, execution and terminal results, History imports and acknowledgements. | Typed policy rules. Native roots, checkpoint and receipt protection keep their P9.C semantics. An exact native report *document* may use the supported Document Store adapter. | A verified terminal report with matching ledger binding supplies its completion timestamp. Active or uncertain operations and historical imports with missing lifecycle data remain open. No execution lease or acknowledgement is changed. |
| Pipeline and experiment outcomes and external child authorities. | Typed policies plus existing manifest/document holds where the Document Store supports them. | The graph preserves opaque and remote gaps. The Pipeline or controller ledger retains operation identity. Workspace reconciliation does not change it. |
| Campaign journals, corpus and historical evidence. | Explicit P9.D holds protect supported individual documents. P8 owns admission, selected attempts, uncertain outcomes and terminal publication. | Journal and unsealed publication scope remain unresolved. Indexed corpus remains a separate native retention authority. |
| Lore snapshots and private objects. | Typed policy and unresolved exact declarations. Published snapshot bindings remain native roots. | P9.C verifies native object content by original uppercase snapshot ID. Private Lore object inventories and external consumers remain open. |
| Tooling packages, installations, environment locks and project receipts. | Typed policies and unresolved exact declarations. Published environment locks retain their existing evidence. | A package declaration provides provenance. Installation inventories, project provisioning receipt lifetimes and pending provider effects require their own authority. |
| Profiling captures. | Typed rules apply to observed native trace payloads. Scope outside registered artifacts or verified native publications remains unresolved. | Profiling roles are projected from the native artifact manifest. No new Tooling or profiler retention release is introduced. |

## Typed API

```csharp
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

// Use the authority's original resource and Workspace IDs and the current Workspace revision.
RetentionPinRequest request = new(
    new(workspace, workspaceRevision), new(mutationId), new(pinId),
    principal, new(new(domain, ResourceKind.Document, documentId)), "Keep approved input");
RetentionMutationReceipt receipt = await catalog.AddRetentionPinAsync(request, cancellationToken);
RetentionObligation current = catalog.InspectRetentionPin(workspace, new(pinId));

// Read observation and inventory under the same coordinated boundary.
RetentionEvaluation evaluation = RetentionPolicyEvaluator.Evaluate(
    observation, retainedInventory, evaluatedUtc, explain: request.Subject.Resource, ct: cancellationToken);
```

Use the mutation receipt to reconcile an interrupted result. A new renewal or release uses a new operation UUID and the latest hold revision. The original acquisition receipt stays available for inspection.

## Correctness fixtures

- The managed authority fixture drives policy replay and activation races, a shared Document Store with independent pin and lease holders, a native collector, clock rollback and forward jumps, a lost renewal response, stale holders and explicit release. Its seeded model independently tracks lease revision, expiry and release.
- The NativeAOT acceptance fixture interrupts catalog intent commit, native enforcement, receipt and finalization boundaries. Renewal and release are also interrupted and reconciled with isolated stores. A policy is exercised through the canonical CLI plan and explicit activation.
- The historical adoption harness upgrades only the Workspace catalog after adoption and then observes original Host evidence. Document Store and execution identities and bytes have independent compatibility checks.
- The previous pipeline, Host, History, Tooling, Lore, archived artifact and P8 recovery fixtures retain their own correctness assertions.

## Measurements

The typed graph harness adds policy and hold inventories to the P9.C topology and uses the same multi-source traversal. It varies shared placement, root proportions, rules and observed expiry. A separate native Document Store fixture measures publication throughput, inventory reads, renewal latency, transaction interval, reconciliation and process memory.

```text
dotnet run --project tests/CMakeWorkflow.Storage.Documents.Tests -c Release -p:TreatWarningsAsErrors=true -- --workspace-retention-policy-measure
dotnet run --project tests/CMakeWorkflow.Storage.Documents.Tests -c Release -p:TreatWarningsAsErrors=true -- --workspace-retention-mutation-measure
```

The Linux x64 synthetic matrix reports three passes after warmup. Root declaration time is included in provider time. Policy time includes inventory digest verification, policy matching across selected Workspaces and result construction. It excludes the separately measured traversal, explanation and graph digest validation. RSS is sampled at the end of each pass. Memory values use decimal MB.

| Resources / references | Workspaces | Policies / pins / leases | Roots | Total ms | Root declaration ms | Traversal ms | Policy ms | Managed MB | End-of-pass RSS / peak MB |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 / 2,000 | 1 | 1 / 8 / 20 | 32 | 34–49 | 0.115–0.139 | 2.8–3.3 | 2.1–8.1 | 6.32 | 77–84 / 84 |
| 10,000 / 20,000 | 2 | 2 / 32 / 80 | 128 | 160–345 | 0.164–0.780 | 17–22 | 18–23 | 65–67 | 113–126 / 130 |
| 40,000 / 160,000 | 3 | 6 / 64 / 160 | 256 | 2,579–3,349 | 0.213–0.247 | 512–702 | 380–758 | 411 | 334–412 / 430 |
| 100,000 / 400,000 | 4 | 12 / 96 / 240 | 384 | 3,506–4,941 | 0.183–0.331 | 369–1,284 | 526–1,516 | 1,108 | 731–1,013 / 1,085 |

At 100k resources, P9.C measured 1.94–2.14 s and 620 MB peak RSS through retention analysis. P9.D extends the workload with 12 independently applicable policies across shared placements and reports one million decisions at the output limit. The result marks truncation explicitly. Both harnesses isolate in-memory evaluation from native store I/O. Matching policies and the size of the explanation projection contribute to cost beyond the O(V + E + R) traversal. [P9.C baseline](p9-c-workspace-retention-roots-verification.md#linux-x64-measurements).

The disposable native fixture ran 64 pin publications in 277 ms, or about 231 publications/s. Pin and lease inventory reads took 32.5 and 17.6 ms for separate sets of 64. Renewal p50 was 3.72 ms and p95 was 4.69 ms. The two renewal SQLite transaction intervals averaged 0.61 ms combined, and one interrupted pin reconciled in 3.75 ms. The fixture allocated 50.7 MB in total and ended at 85.7 MB RSS, also its sampled peak. These are local baseline samples.

## P9.E prerequisites

Collection planning needs closed coverage, a coordinated observation and current authority revisions, an enforcement adapter for every applicable declaration, approved reviewed plans, and source-specific revalidation. Shared domains with unknown external consumers, pending Workspace effects, unresolved execution, and the P9.C provider gaps remain open. Expiry is an observed deadline and the native hold remains until explicit owner-fenced release. Scope-wide lease effects remain unsupported. The resource-specific API uses the original domain-qualified identity.
