# Incremental dispatch evidence

P3.1 introduced the authenticated partial-read primitive. The decisions below
describe that slice and its proposed follow-ups. For the implemented opt-in
Host workflow dispatch and remaining scope, see [ADR 0020](0020-incremental-dispatch-cutover.md).

## Context

Epoch 12 stores native workflow checkpoints as a header and ordered node frames in
SQLite. Dirty writes update only the affected frames and Merkle paths, but the
Host dispatch gate still reconstructs the complete checkpoint and computes its
canonical frame SHA-256. Process-domain checkpoints still use a single native
frame; their launch intents, lifecycle observations and process birth tokens are
already separately persisted (ADR 0015).

The optimization must not silently change the meaning of an existing checkpoint
hash or weaken the recovery rules governing external effects.

## Identity and trust boundary

Three identities have distinct semantics:

- Frame SHA-256: digest of the complete canonical checkpoint frame; remains the
  existing compatibility and exact-byte recovery identity.
- State root: Merkle root of the ordered checkpoint node frames. It does not
  identify the header or a particular generation.
- Row-store revision: generation, event cursor, state root and binding digest.
  The existing epoch 12 binding digest is SHA-256 of the domain byte `2`,
  SHA-256 of the exact stored header frame, the 32-byte root and little-endian
  Int32 node count. It therefore changes even for a metadata-only generation.
  It is not a canonical checkpoint frame digest.

The row-store revision uses lowercase hexadecimal digests. The caller must
obtain its expected revision from the committed checkpoint, under the existing
runner lease. A partial read reopens the head in the caller's SQLite transaction,
compares the complete revision, reads each selected position by primary key,
checks its frame digest against the stored leaf, and reconstructs its Merkle
path to the bound root before decoding and checking the node ID. Duplicate and
out-of-range positions fail closed. Results follow selection order; an empty
selection verifies only the head. No schema change is needed for this primitive.

Partial verification does not audit unselected frames or every cached Merkle
slot. A full read and recovery validation remain necessary at their existing
boundaries. Neither an unkeyed hash nor a Merkle tree authenticates an attacker
who can rewrite all ledger state and the expected identity. Admission, runner
leases, storage fencing and the authorized plan remain separate trust boundaries.
The returned node reports are detached read models, not dispatch capabilities.

For K selected nodes and N total nodes, the primitive reads K node frames and
at most K * (1 + ceil(log2(max(1, N)))) hash records, plus the header. Actual
cost also depends on frame/header size, SQLite index access and shared paths.
There is no full node enumeration, canonical full-frame encoding or write in
this path. P3.1 does not change the existing writer or enable a new dispatch path.

## Proposed later P3 slices

1. Carry the exact newly reserved scheduler batch and its committed revision to
   the Host gate. Do not infer the batch by scanning all running nodes. Capture
   the revision from persistence, not from an unverified caller-provided report.
2. In one transaction verify the current revision, admitted snapshot, plan
   authorization, reservation, operation state and selected nodes. Reject stale
   revisions, unknown nodes, mismatched positions, invalid attempts and
   unauthorized transitions. Keep the runner lease through the decision.
3. Persist immutable batch evidence and launch intents before external effects.
   Retain sufficient immutable header, node and authentication evidence to verify
   the authorization after later checkpoint updates. Select the receipt schema
   only after tracing every recovery/reconciliation consumer of frame SHA-256.
   Re-reading an existing receipt must not grant a second OS launch.
4. Extend authenticated row storage to the process domain with a separate codec
   and domain invariants. Preserve the existing append-only lifecycle tables,
   birth tokens, successful-exit requirements and terminal immutable frames.
   Audit cancellation, drain and finalization paths for complete dirty tracking.
5. Keep exact-frame materialization at compatibility, reconciliation, recovery
   and terminal boundaries. Do not reinterpret historical checkpoint_sha256,
   public report digests or resume-source evidence as row-store revision hashes.
6. Introduce a new opt-in ledger epoch only when the new dispatch protocol and
   all of its recovery consumers are implemented. Epoch 12 and earlier retain
   their existing formats and dispatch semantics. Existing workspaces are not
   upgraded implicitly; offline migration, backup/restore and deployment
   fencing require separate acceptance. The proposed next epoch is 13.

## External effects and acceptance

A SQLite commit cannot atomically create an OS process. An admitted launch
intent is therefore potential external effect evidence, even if a start
observation is missing. A stopped Host must not replay such an attempt or signal
an old PID based only on saved metadata. An exit observation alone does not
promote an uncommitted outcome to success. Preserve explicit reconciliation,
one-shot resume and terminal exact retry without re-execution (ADR 0015).

P3.1 tests cover selection order, revision changes including metadata-only
updates, empty/single/padded trees, invalid positions, duplicate positions,
corrupt selected frames, identities, leaves, siblings and head binding, missing
records, reopening, no writes and the distinction between selected proof and
full-store audit. Later acceptance must cover real dispatch, stale or substituted
plan evidence, replay prevention, crashes around every external-effect boundary,
old epoch compatibility, and latency/WAL scaling with N and K. The existing
16,384 workflow-node and 128 process-node bounds are not raised by this ADR.
