# Experimental incremental workflow dispatch (epoch 13)

Fresh binary ledgers may opt in with `CMAKEWORKFLOW_INCREMENTAL_DISPATCH=1`.
This implies incremental workflow checkpoint storage. Existing ledgers keep
their existing writer and reader semantics; there is no automatic migration.
Process-domain operations continue to use their existing checkpoint and launch
intent format. The default writer remains epoch 11.

The executor prepares ordered plan node IDs from the admitted execution plan
once per execution attempt. Following the durable checkpoint commit, the gate
checks that the authorized plan identity, admitted input, reservation, source
snapshot, event cursor and attempt are still valid. It captures only the
selected node frames and their Merkle paths. The immutable receipt and latest
receipt pointer commit in the same SQLite transaction, before external work.
Repeated authorization of a node within an attempt fails closed. Receipt
identity is not a launch capability and does not prove process start or exit.

`dispatch_checkpoints.checkpoint_sha256` retains its existing meaning. Epoch 13
workflow dispatch writes to `workflow_dispatch_bindings` instead. Recovery
inspection exposes `DispatchReceiptSha256` separately. The canonical checkpoint
SHA-256 is projected only if the current checkpoint exactly matches the receipt
revision, or if an immutable reconciliation source has already been retained.
It is otherwise absent, not a receipt hash. This intentionally preserves the
conservative explicit retry policy: a changed checkpoint cannot be implicitly
reconciled as if it were the original dispatch frame. A successful explicit
reconciliation binds the old receipt and canonical source atomically with the
existing full-frame CAS and one-shot resume policy. Resume advances the receipt
pointer without deleting previous evidence. Finalization verifies the retained
receipt rather than re-materializing the dispatch frame. Offline deployment
verification checks historical receipts; no epoch 12-to-13 upgrade is provided.

The opt-in is experimental. Run the existing binary workflow crash/reconcile/
resume fixture and native terminal report replay fixture with epoch 13 enabled,
then repeat with epoch 12 and default epoch 11. Measure real Host execution
before making the new writer the default. No power-loss, Windows, or macOS
acceptance is implied by the implementation.
