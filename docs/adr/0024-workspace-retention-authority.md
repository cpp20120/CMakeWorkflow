# ADR 0024 — Workspace retention authority

Workspace Retention Authority manages declarations for a registered local Workspace. The Workspace Catalog owns identity, placement and bindings. Domain stores own native resource identity, publication and native retention. Execution, Pipeline and Campaign authorities own admission, execution and recovery. The federated graph observes these authorities and their obligations. The authority provides inputs to a future collection planner. Every P9.D mutation operates on retention metadata or its own native hold.

## Persistence and migration

`workspace retention migrate --offline` upgrades a Workspace Catalog from SQLite schema 1 to 2 under the existing exclusive catalog lease. A single SQLite transaction creates the retention commands, policy revisions, activations and hold heads. Existing Workspace rows, revisions, binding IDs and immutable Document Store evidence stay intact. There are no changes to Host deployments, native store schema versions, execution epochs or the epoch promotion policy. Readers in this version accept both catalog versions. Writers from before the migration reject schema 2. Restore the entire compatible pre-migration catalog only as a reviewed recovery operation. Active native holds in independent stores require their own reconciliation.

The SQLite authority stores canonical bounded Cap’n Proto frames and each frame's SHA-256. A policy plan is a canonical intent bound to a catalog, Workspace revision, policy ID, expected policy revision and mutation UUID. A policy publication writes immutable evidence and a receipt in one transaction. Explicit activation compares the latest policy revision and the expected active pointer. Each policy has a separate active pointer and immutable revision history. Reapplying equivalent older rules uses a new revision. Using a different intent with a committed mutation UUID fails. A completed retry returns the original receipt even after later mutations.

Retention commands use their own UUID namespace within the catalog. A pin and a lease each keep their own stable identity, owner, acquisition receipt, revision and pending or final lifecycle state. A renewal or release requires the current revision and the original owner. Names and principals are local administrative identifiers.

## Native enforcement and recovery

For registered Document Store schemas 2–5 and Campaign Document Store schemas 6–9, a document target uses a native role-2 pin. The reserved name is qualified by catalog, Workspace, hold kind and hold ID. Creation verifies the existing document descriptor and exact stored blob before registering the pin. The matching pin must exist for an effective receipt. The collector already traces role-2 pins and uses the same native store lease. Public Document Store pin methods protect the reserved namespace. Each release verifies and removes only its own exact binding under that same lease. This also applies to a document-aware indexed CAS that uses one of those schemas.

Other native resource families can record unresolved obligations. A pending or unresolved declaration has no claim of effective native protection. Independent, already-published domain roots remain in the graph.

The first catalog transaction persists intent and a pending head. It releases the catalog lease before touching the domain. The effect phase takes the native store lease before the exclusive catalog lease, then rechecks the head, placement and known result. There is no open Workspace SQLite transaction during native reads or writes. Finalization switches the receipt and completion state in a new catalog transaction. A lost response can be replayed. An interrupted native result is first reconciled against the exact existing pin or its proved absence. Locks follow the domain–catalog order used by offline graph inspection.

```mermaid
stateDiagram-v2
    [*] --> EnforcementPending: Commit acquisition intent
    EnforcementPending --> Effective: Verify exact native pin and commit receipt
    EnforcementPending --> Unresolved: Adapter or target unavailable
    Unresolved --> EnforcementPending: Reconcile intent
    Effective --> EnforcementPending: Commit fenced renewal
    Effective --> ReleaseRequested: Commit fenced release
    Unresolved --> ReleaseRequested: Explicit close request
    ReleaseRequested --> Released: Verify own hold absent and commit receipt
```

```mermaid
sequenceDiagram
    participant Operator
    participant Catalog
    participant Store as Native Document Store
    Operator->>Catalog: Commit intent, expected revision and pending head
    Catalog-->>Operator: Durable mutation identity
    Operator->>Store: Take native lease
    Operator->>Catalog: Take catalog lease and recheck head
    Operator->>Store: Read exact pin, then apply owned effect if needed
    Operator->>Catalog: Commit canonical final receipt
    Catalog-->>Operator: Effective or released receipt
```

## Time and composition

Lease acquisition and renewal persist UTC ticks. One injected or system UTC reading is used for an observation. A time earlier than the last recorded lease event yields clock uncertainty and prevents renewal. The recorded deadline can be elapsed after a restart, suspend or forward clock step. Clock observations never trigger removal of the native hold. A fenced explicit release determines the end of the effective hold. Execution, dispatch, recovery, pending history acknowledgement and incomplete campaign obligations continue under their own domains.

Rules use a Workspace default, a resource family or an exact resource. Within one active policy the most specific applicable rule supplies the decision. Independent policies, explicit pins, leases and native reasons compose additively. For terminal workflow reports, duration starts at the terminal completion timestamp from the native report only when its typed origin matches the owning ledger's terminal binding. Other missing lifecycle timestamps remain indeterminate. An unmanaged or elapsed policy contributes no new obligation and cannot change independent protection.

The graph inventories declarations under its existing observation protocol. A Workspace pin or lease contributes a retaining root only if the matching native pin edge was observed. Active time, indefinite and active/recovery policy declarations are visible unresolved obligations in the reference graph until native enforcement is accounted for. The evaluator reports the applicable rule and observed protection, and reuses the P9.C reachability and explanation model. A policy decision alone supplies no native hold. Unknown or independent shared consumers keep negative classifications indeterminate.

Observation generation v2 binds the canonical retention inventory and verified lifecycle facts. The evaluation generation separately binds that observation, the evaluation timestamp and the local-clock contract. Evaluation and generation matching have read-only semantics. Policy and lease evaluation is local, with no cluster clock or distributed authority assumption.
