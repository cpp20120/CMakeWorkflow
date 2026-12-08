# ADR 0023 — Workspace reference completeness and retention roots

P9.C extends the federated reference graph with an inventory observation over an explicit authority scope. The native stores declare evidence through their existing readers and retention contracts. Each resource keeps its domain UUID, kind and native ID. The inventory, classifications and explanations are derived in memory. [ADR 0022](0022-federated-workspace-reference-graph.md).

## Coverage and scoped observation

A provider declares its schema and boundary. It reports enumerated resource kinds, supported and unavailable reference families, and separate completion of outgoing references and root declarations. Successful enumeration alone conveys no completeness. A target can be classified as missing only when its authority completed enumeration of that resource kind. Limits, failed reads, unsupported schemas, corrupt evidence, ambiguous placements, unknown retention semantics and external authorities stay visible. A failed provider may still contribute observed positives. Its incomplete enumeration cannot establish absence.

The authority scope includes a single catalog identity, an explicit Workspace revision vector, the selected Workspaces' deployment placements, every registered binding and the required intrinsic and registered domains. Shared domains are scanned once. All local bindings for a selected shared domain are checked against the selected Workspaces. Independent catalogs or unregistered consumers can use the same physical store, so any shared placement keeps negative reachability indeterminate. The authority boundary is the trusted local administrative namespace of ADR 0021.

Offline inspection acquires deployment and unique physical store leases in stable order, followed by catalog and evidence leases. It rechecks the selected revision vector and placements while fenced. Best-effort inspection remains available if a boundary is unavailable. Older or independent writers that bypass the same lease protocol must be stopped before inspection. The protocol is a local observation boundary across cooperative writers. [Deployment lease protocol](0018-offline-deployment-lifecycle.md).

The version 1 generation hashes a canonical Cap’n Proto envelope of individually framed SHA-256 sections for the selected scope, provider declarations, identities, resolved and unresolved references, declarations of roots, ownership and diagnostics. The envelope also binds consistency and completeness. Timings and timestamps are excluded. The digest can describe a partial coordinated inventory with explicit gaps. Corrupt or inconsistent observations and best-effort reads produce no digest. Verification recomputes the identity and checks the generation of each root. The generation identifies the observed projection and has no lease or authorization effect after inspection.

## Roots and explanations

Each declaration has a target, a provider-native evidence identity, an authority, a root kind, an optional Workspace context, a reason and lifecycle state. Its observed form adds resolution and the coordinated generation. A store-wide root such as a named document pin applies to the physical domain and may retain data for several Workspaces. Ownership claims and storage inventory convey placement or attribution. Only explicit retaining references carry retention.

The analyzer first traverses from authoritative roots and then from active and recovery roots. It follows resolved strong edges with declared retaining effect. A missing or ambiguous recovery binding is an unresolved obligation. A single forward witness per reached resource bounds the classification cost. A requested target can be traversed in reverse once to find multiple root witnesses. Witness count and total path length are capped. Deterministic output depends on the ordered observation. With sorting, provider I/O, digest calculation and explanation output measured separately, forward traversal is O(V + E + R), where R is the bounded root count.

A complete, coordinated, closed observation may establish `UnreachableInVerifiedScope`. Actual retaining paths remain reportable in partial observations. `ReferencedOnly` denotes a non-retaining reference under complete coverage. `Indeterminate` carries unresolved protection or authority, and `OutsideScope` marks a target outside the selected domains. [Native readers and open authority boundaries](../workspace/p9-c-workspace-retention-roots-verification.md).

## Deferred lifecycle work

P9.D needs explicit mutation authority, stable pin and lease identities, lifecycle and retry rules, expiry semantics, and treatment of shared placement and uncertain operations. P9.E/P9.F need revalidation of the live generation and root/reference changes under the relevant leases, plan/approval boundaries, and recoverable effects. P9.C introduces no retention mutations, policy, on-disk graph, epoch change or destructive effect.

P9.D extends the graph with verified Workspace holds, unresolved policy obligations, and a retention inventory digest bound to coordinated observation generation v2. [Workspace Retention Authority](0024-workspace-retention-authority.md).
