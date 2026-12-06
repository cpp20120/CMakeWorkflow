# P9.G Workspace lifecycle verification

## Capability and archive scope

| Placement | Archive capability | Restore and retirement |
| --- | --- | --- |
| Dedicated standalone Document Store schema 2 / CAS v2 | Coordinated inventory of the native catalog, verified descriptors, blob bytes and retained references. | Same-path restore and reviewed logical retirement. |
| Adopted Host deployment satisfying stopped graph and deployment manifest contracts | The existing deployment envelope and complete file inventory preserve native ledger schema and identity. | Same-path restore. Retirement keeps a persistent Host admission checkpoint. |
| Dedicated registered companion storage | Standalone document roots use their own verified contract. Existing deployment companions require a matching native deployment manifest and registered placement. | Restore companions before publishing a vacant adopted deployment. |
| Shared placement, uncovered external dependencies, unsupported format, incomplete graph or active recovery | The capability report exposes placement and the coordinated plan refuses an unresolved boundary. | Full archive and retirement require an independently restorable authority. |

An archive is a directory containing the canonical plan frame, numbered native payload roots and the selected Workspace's immutable mutation documents. Revalidation checks each file and its hash, the native standalone document identity or adopted ledger identity, and the complete payload layout. Archive integrity can be checked independently of the current target. Restore eligibility additionally requires the original Catalog, binding vector, retention inventory, history and runtime. The catalog database remains in place throughout.

## Authority and recovery

Lease order is adopted deployment, registered domains in canonical path order, Workspace Catalog and intrinsic evidence. An absent deployment is coordinated through its existing deployment-storage sidecar. Retired Host checkpoints and restore checkpoints contain distinct versioned ownership evidence. P9.F checkpoints and other restore manifests fail the exact ownership check.

| Evidence | Decision |
| --- | --- |
| Pending archive intent with the original inventory | Revalidate and stage a new copy. |
| Published archive with an interrupted receipt | Verify the exact canonical manifest and native payloads, then commit the receipt. |
| Pending restore with a vacant reviewed path | Stage and verify on the destination volume before publishing the root. |
| Pending restore with an exact previously published root | Require the matching restore checkpoint for a path reviewed as vacant. |
| Divergent or redirected root, changed authority, unknown checkpoint | Refuse continuation and retain the current native state. |
| Committed restore receipt with matching remaining checkpoints | Replay the saved receipt and clear its owned checkpoints under the original storage leases. |
| Committed retirement | Keep the tombstone, bindings and native data. Close supported adopted Host admission until a reviewed restore. |

Cancellation before publication affects staging or the pending catalog intent. After a restore starts publishing roots, its ordered checkpoints remain through verification and the terminal receipt. Explicit `restore resume` uses the stored exact plan. Inspection exposes the pending operation. An unpublished staging directory from a terminated process is disposable operation data. The implementation cleans its own in-process stage and leaves unrelated or unclaimed stages alone.

A retired Workspace preserves its identifiers and references. Independent Host instances outside an adopted placement remain outside catalog admission. Effective Workspace pins, leases and unresolved obligations block logical retirement. Native pins in the archived payload retain their effect. Physical reclamation uses reviewed P9.E/P9.F collection for eligible units on active Workspaces.

## Typed SDK

```csharp
var status = catalog.InspectLifecycle(workspaceId);
WorkspaceLifecycleReceipt receipt = catalog.InspectLifecycleReceipt(operationId);
```

The coordinated native boundary is reachable through the CLI. Keep the original Catalog and the matching archive when migrating schema 4 to 5. Earlier Catalog binaries refuse schema 5. A whole-Catalog restore is an independent administrative contract. Workspace restore preserves its monotonic revision and existing P9.D, P9.E and P9.F receipts. P9.H covers the wider SDK and RPC surface.
