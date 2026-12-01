# ADR 0019 implementation slice: detached dispatch proofs and receipt writer

Status: P3.3a, staged. The receipt writer is not selected by any production
Host gate. No schema initialization, epoch number, environment flag, deployment
policy, RPC contract or recovery semantics change in this slice. Epoch 12
continues to bind the complete canonical checkpoint SHA-256. Do not install
these tables manually in a production epoch 12 ledger.

## Why split the gate cutover

The existing `dispatch_checkpoints.checkpoint_sha256` is also consumed by
`InspectRecovery`, `BinaryWorkflowRecovery.ReconcileRetryAsync`,
`ApplicationSession.WorkflowResumeAsync` and `ClaimResumeAttempt`. Substituting
an incremental binding digest changes that contract. A canonical hash of the
previous full checkpoint cannot be recovered from mutable rows once a later
revision is committed. A historical receipt is needed before changing the
writer, and all recovery consumers must distinguish its identity from a
full-frame digest. This slice implements the reusable hot-path primitive and
historical evidence without changing the existing dispatch path.

## Evidence representation

CaptureSelection reads the exact persisted header, selected node frames and
sibling digests in one SQLite transaction. It checks the expected row-store
revision, each leaf digest, each authentication path and each decoded node ID.
Siblings are concatenated 32-byte digests, leaf to root. Position and node count
fix the path orientation and length. The already verified selected nodes are
returned with the evidence; the receipt writer need not decode them twice.
Ordinary ReadNodes does not allocate sibling proof buffers.

VerifyEvidence verifies the detached bytes without reading the current
checkpoint. It validates the exact header binding and expected revision,
selection bounds, uniqueness, frame identity and each Merkle path. A proof
for one node does not audit unselected frames or every cached hash slot.

The staged receipt schema uses an immutable header row and ordered immutable
selected-node rows. The new receipt identity is lowercase SHA-256 of:

- UTF-8 bytes `cmwf-workflow-dispatch-receipt-v1\n` (actual newline);
- the 32-byte row-store binding digest;
- selected count as little-endian Int32;
- each selected position as little-endian Int32, in admission order.

The binding digest commits the exact header, root and node count. The header
contains the operation, admission, plan, generation, cursor and attempt
identities. The position sequence commits the selected subset and ordering;
the retained frames and paths prove the corresponding IDs and states. This
receipt digest is not the frame SHA-256 and must never be written to the old
checkpoint hash field as if it were one.

## Transaction and authority

WorkflowDispatchReceipts.Insert requires the runner lease, a caller-owned
transaction, a committed batch revision, and Authority built from the ledger
and the already verified immutable plan. It compares all checkpoint identity
fields, snapshot digest, source identity, event cursor, attempt, plan size,
selected positions/IDs and running status. It writes one receipt header and K
selected proofs. The caller must commit before any external dispatch and roll
back on any error. The writer does not acquire a lease or authorize OS launch.

Unique operation/generation and operation/attempt/node constraints reject
re-authorization of a node within an attempt, including at a later revision.
A conflicting insert is not an idempotent authorization and must not be used
to launch a worker. Explicit retry in a new attempt remains a Host recovery
policy, not an entitlement granted by this storage primitive. Read verifies a
receipt against the supplied digest, never confers new launch authority and does
not require the live checkpoint rows.

The receipt schema and proofs are protection against inconsistency and localized
corruption, not an authenticated external trust root against an attacker able
to rewrite all ledger state and the expected receipt identity.

## Complexity and next slice

For K selected nodes in N records, capture reads K node frames, at most
K*(1+ceil(log2(max(1,N)))) hash rows and a header. It writes one immutable
receipt header and K node/proof rows. No full-frame encoding or materialization
is required by this primitive. Historical verification is O(K log N) hashes
plus selected frame/header decoding. Header size and node frame sizes matter;
this is not an end-to-end benchmark or a measured speedup. Receipt retention
adds historical storage proportional to admitted node frames and proof paths.

Before enabling the new path, the Host must construct Authority from the actual
admission and plan authorization in the dispatch transaction (including
reserved results, finalization/cancellation and durable resume claim), maintain
a typed latest-receipt binding, and update reconciliation, resume, inspection,
finalization and deployment validation to distinguish receipt and frame identities.
Enable only in a new fenced epoch after those consumers and real Host crash
acceptance exist. Existing epochs continue unchanged. No process-domain writer
changes or node-limit increases are included.

The incremental-checkpoint test entry point exercises detached empty/single/
padded proofs, invalid paths, wrong authority, wrong attempt/cursor, stale
revision, exact batch selection, duplicate authorization, transactional rollback,
historical read after updates and reopen, immutable rows and localized corruption.
