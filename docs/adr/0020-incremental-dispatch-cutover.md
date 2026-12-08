# Experimental incremental workflow dispatch (epoch 13)

Fresh binary ledgers may opt in with `CMAKEWORKFLOW_INCREMENTAL_DISPATCH=1`.
This implies incremental workflow checkpoint storage. Existing ledgers keep
their existing writer and reader semantics; there is no automatic migration.
Process-domain operations continue to use their existing checkpoint and launch
intent format. The default writer remains epoch 11. Epoch 12 enables
incremental checkpoints while retaining canonical full-frame dispatch checks.
The dispatch flag applies to fresh Host ledgers. Standalone workflow
checkpoints use their own run-directory schema and flag.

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
SHA-256 comes from the current verified frame at the receipt revision, a
later frame whose sole running node matches its attempt-zero receipt, or an
immutable reconciliation source. Explicit reconciliation binds the authorizing
receipt and canonical source atomically with the full-frame CAS and one-shot
resume policy. Resume advances the receipt pointer and retains earlier
evidence. Finalization verifies the retained receipt. Offline upgrades from
epoch 11 and 12 preserve finalized workflows under their existing evidence
contracts and leave receipt tables for epoch-13 work.

The manual Linux acceptance workflow exercises the binary workflow
crash/reconcile/resume and native terminal report replay fixtures at the
unmodified default and with each opt-in separately. It also exercises offline
backup and same-path restore of a terminal epoch-13 workflow. The
[cutover backlog](../persistence/p4-g-native-cutover-verification.md#current-status-and-remaining-work)
tracks the remaining recovery, migration, platform and performance gates.
