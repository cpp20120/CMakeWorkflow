# P11 Windows ETW qualification gate

Companion to [ADR 0028](../adr/0028-microsoft-profile-analysis-workers.md).
The dispatch-only `p11-windows-etw-live.yml` job uses an elevated Windows x64
runner labelled `cmwf-etw`. It builds the existing native CLI, recovery Host,
managed worker and workload, then executes existing scheduler regression tests,
real WPR CPU acceptance, and the same-input scheduler comparison including
Host recovery and native History. Output is isolated per run and attempt.

The comparison currently reports numerical differences but does not reject
all unequal metrics. The additional gate checks both alternating-order pairs,
all eight common metrics and units, nonempty output evidence, deterministic
replay, and explicit zero lost events and buffers plus complete candidate
scheduling. Positive counts must be integral; decimal durations are compared
exactly as serialized. Missing, partial, or unequal evidence blocks the gate.
No inferred duration tolerance is used. A difference may be legitimate: the
legacy XML path has a 50 ms capture-boundary tolerance while the candidate uses
exact capture and lifetime boundaries. Investigate such differences against
trace evidence and document any revised comparison policy before cutover.

This deliberately conservative gate is not proof of general equivalence,
performance superiority, all ETW capabilities or packaging readiness. A green
result applies to the recorded ETL and common projections. The existing
comparison reports wall time, sampled process-tree RSS and artifact sizes;
no performance threshold is asserted. Preserve comparison and qualification
JSON as evidence. Run the workflow on the exact candidate revision. Do not
change default selection or remove legacy code on the basis of fixture tests
alone. No elevated run has been claimed by adding this workflow.

The gate and its regression cases run in `CMakeWorkflow.Profiling.Tests` via
`--p11-etw-parity-gate REPORT OUTPUT` and `--p11-qualification-tests`.
No Python runtime is required.
