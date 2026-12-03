# P7 historical production cutover

## P7.1 work in progress

The `historicalSeal.capnp` v1 frame describes a proposed measurement-set seal:
its admitted schedule document and blob, measurement-set identity, journal
SHA-256, ordered immutable batch descriptors, and one batch index per global
ordinal. Batches are ordered by their first referenced ordinal. The codec
rejects duplicate or unreferenced batches, invalid indices, unsupported
versions, and noncanonical frames. It supports the existing 48,000-observation
schedule limit. This frame is a contract candidate; encoding it does not
verify journal evidence, establish completeness, retain documents, or seal a
measurement set.

**This is not yet a production authority.** The catalog has no seal codec or
retention root, and append does not consult a seal. A safe implementation must
verify each batch and ordinal reference, establish the journal evidence
identity, and compare the verified ordinal snapshot under the same store lease
and transaction that publishes the seal. Appends must check that seal in the
same serialized publication protocol; identical batch retries must remain
idempotent. Fault and concurrent-process tests are required before relying on
this contract. Native admission, result, and completion contracts are also
outstanding.

## Later integration

P7.2 must bind raw committed command evidence to numerical observations and
switch production capture, terminal completion, reports and History to
verified native authority. Offline migration, multi-seed integration and
acceptance remain later P7 work. P8 remains responsible for general incomplete
trial recovery.
