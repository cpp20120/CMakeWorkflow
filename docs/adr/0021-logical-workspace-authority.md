# ADR 0021 — Local Workspace identity and authority

Accepted for P9.A.

## Context

The Host ledger persists an execution identity in the deployment and uses it when admitting, finding, and replaying operations. The initialized Host session starts with an absolute deployment directory. Build tree ownership, the path-derived Lore namespace, execution result reservations, external companion roots, and Host environment provenance also depend on physical configuration. The [execution extraction audit](../architecture/execution-engine-extraction-audit.md) and [offline deployment ADR](0018-offline-deployment-lifecycle.md) document these contracts. The [P4.F report](../persistence/p4-f-storage-lifecycle-verification.md) and [P4.G report](../persistence/p4-g-native-cutover-verification.md) describe their historical verification.

Provisioning and execution have different authorities. The Host and standalone execution paths admit and replay requests, the Document Store retains immutable evidence, indexed CAS owns action and artifact references, Lore owns source payload placement, Tooling owns packages and environment locks, History owns indexing, Pipeline and Experiment own controller progress, and campaign adapters own their evidence. Sharing policy needs a local administrative authority that can refer to these stores while preserving their writer and reader contracts.

## Decision

A logical Workspace has a UUID, a local tenant UUID, a local owner UUID, a name, and a monotonic revision. The descriptor has no physical path, execution operation ID, machine ID, or session ID. Creating a Workspace uses an explicit mutation UUID. A domain-separated deterministic UUID allows replay across interrupted publication and preserves logical identity if the catalog is moved as a unit. The catalog has its own persisted UUID, which scopes an adoption approval.

The catalog runs under a local administrative account. Authority is bounded by the chosen catalog and its filesystem permissions. Tenants and principals describe ownership inside this boundary. Domain writers need their own operating-system access. Independent catalogs have separate authority and require operational coordination if administered against the same physical storage.

The public .NET API is `WorkspaceCatalog` and typed records in `CMakeWorkflow.Storage.Documents.Workspaces`. The offline adoption boundary is the CLI. All Workspace CLI responses are versioned JSON projections.

## Authority and placement

| Domain | Existing writer and reader | Placement recorded by P9.A |
| --- | --- | --- |
| Host ledger | Host admission, execution, event queries, exact replay, artifact and History coordination | Native ledger file, epoch and original workspace identity. Dedicated through offline adoption. |
| Document Store and indexed CAS | Document publication and archive, action cache, reference enumeration and collection | CAS directory. A document-aware indexed CAS has one domain with both capabilities. Explicit sharing is available where the existing store supports it. |
| Lore | Host and source-capture writers publish source evidence. Replay and export read retained snapshots. | Workspace-specific Lore namespace can be adopted as dedicated. Explicit shared bindings identify a single recognized store. |
| Managed tooling and environment | Provisioning and managed environment locks, Host identity, admission provenance | Managed lock namespace and the Host identity file have distinct kinds. Local placement can be bound during adoption. External user-wide placement requires an explicit registration. |
| History | Import, query, reports and workflow indexing | SQLite file at supported version 7 or 8. Explicit sharing can use the existing History provenance. |
| Pipeline and controller | Pipeline lifecycle and child launches, experiment review and replay | Native pipeline SQLite v5 or native experiment directory. Both use dedicated bindings. |
| Campaigns | Fuzz, mutation and weak-memory adapters, History and campaign verification | Campaign Document Store v6–v9. Dedicated or explicitly shared placement according to the operator's contract. |

Registration describes the recognized observed format and capabilities. Domain invariants such as payload verification and interpretation of historical records remain with their current authorities. The registry refuses unknown schemas, missing markers, redirects, stale revisions, duplicate binding UUIDs, conflicting domain IDs, and nested or equal placements for distinct domains. An explicit shared binding must agree on domain ID, kind, schema, location, capabilities, tenant, authority and contract. The same Workspace can bind a given domain once. A dedicated binding belongs to the Workspace owner. Case-equivalent roots are treated as the same placement on all supported platforms.

The local placement contract assumes a trusted local filesystem namespace with ordinary paths and applications following the existing leases. Administrative aliases such as bind mounts, hard-linked database files, and alternative mount namespaces are outside the contract. Renaming or upgrading a registered domain requires an explicit future placement transition. Verification reports a schema mismatch if an independent domain upgrade changes a bound contract.

## Persistence and transaction boundary

`workspace.sqlite` has SQLite application ID `0x434d5757` and schema version 1. Its STRICT tables store catalog identity, Workspace descriptors, deployments, domains, bindings, and mutation receipts. Unique and foreign-key constraints fence conflicting identities. The writer uses an immediate transaction, rollback journal, and FULL synchronization. It checks the mutation UUID and intent, then compares the expected revision and changes the registry. Read paths check the application ID and version before interpreting rows.

A separate evidence directory uses the existing CAS-backed Document Store, catalog schema 13 and codec 25. Workspace evidence v1 frames distinguish among descriptors, approved adoption plans, and durable receipts. Canonical encoding is required and evidence references are immutable and content-addressed. The catalog commits only after publishing its descriptor, optional plan and receipt. Evidence publication and the authority commit use separate transactions. A crash before commit can leave retained but unreferenced evidence. A crash after commit leaves a complete transactional receipt. Exact retry verifies and returns the original evidence and revision. Reusing the mutation UUID for a different intent is refused. No Workspace garbage collection is part of this phase.

## Offline adoption

1. Inspect finds the logical Workspace revision and uses the existing deployment verifier to inspect the stopped physical deployment.
2. Plan takes the exclusive workspace lease, verifies ledger quiescence and retained evidence, acquires the companion leases and rechecks the inventory. It writes a canonical immutable plan outside the deployment, its companions, and the catalog. The SHA-256 covers the catalog ID, current revision, operation UUID, native epoch, existing execution identity, complete inventory fingerprint and proposed bindings.
3. Approve supplies the exact plan SHA-256 to Apply. The operator stops other writers, including historical writers that predate the leases. Local tenant and owner values do not authenticate the approval.
4. Apply first checks a prior compatible receipt. For a new operation it repeats the offline inspection and inventory verification under the same leases, rejects a stale observed deployment or revision, and commits the bindings while the leases are held. A second adoption of the same ledger identity or physical deployment is refused.
5. Verify reconciles committed descriptors and receipts, adopted binding metadata, the recorded execution identity, and current storage format signatures. The original inventory fingerprint is evidence of adoption time. Active domain writers use their normal contracts afterward, so the inventory may evolve.

The adoption verifier uses the existing deployment inspection and eligibility rules for epochs 9–13. Registration does not rewrite, move or upgrade the ledger, approval evidence, results, replay state, or historical compatibility stores. User-wide companion roots that the deployment verifier inspects are covered by the inventory fingerprint. Only scoped roots are proposed as dedicated bindings. Unsupported or ambiguous historical layouts continue through their existing read, backup, or explicit upgrade paths when eligible. Fresh admission stays on the policy in [ADR 0020](0020-incremental-dispatch-cutover.md).

## Follow-on work

P9.B–P9.H can build on stable identities, transactional revision checks, and explicit local placement contracts. Cross-store reference and ownership tracking, deletion and retention, collection, and distributed deployment or control-plane protocols remain separate design work. The scheduler has no Workspace Catalog dependency.
