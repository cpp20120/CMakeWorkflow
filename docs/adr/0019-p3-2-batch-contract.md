# ADR 0019 implementation slice: exact scheduler batch and committed revision

P3.2 carries newly reserved node IDs in admission order after the persistence
callback. The scheduler has no dependency on SQLite, Merkle trees or report
positions. The CMake adapter maps IDs to original report positions (not scheduler
positions) and captures the revision returned by the actual checkpoint commit.
Empty batches never enter the gate. Persistence or gate failure prevents launch.
The legacy and batch-aware gates are mutually exclusive.

Fresh and resumed native CMake workflows using epoch 12 select the batch-aware
gate. It compares the committed revision against the head and validates each
selected position, ID and running intent within the existing dispatch transaction.
It still verifies/materializes the complete native checkpoint and binds the same
canonical frame SHA-256. Existing admission, plan, snapshot, reservation and
recovery checks remain in force. This slice is transport and compatibility
validation, not yet the optimized P3.3 gate or an immutable launch receipt.
The checkpoint event cursor describes the persisted head, not subsequent journal
publication. Journal publication must also succeed before the gate is called.

Standalone, older epochs and process-domain execution keep their existing gates.
No database schema or digest semantics change. The batch selection is not a
capability to relaunch a worker; no retry or recovery rules are relaxed.
P3.3 must retain immutable historical evidence before replacing full-frame dispatch
binding. Process-domain integration and incremental process checkpoints follow
in a later slice.
