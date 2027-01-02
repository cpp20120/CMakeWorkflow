# P18 actual-source capability inventory

The frozen baseline is main `6f48ce5a06ddab4355d1ff1bdae1c26b8c3bf28b` (same tree as qualified P17 PR head `99f2101`).
`registered-routes.tsv` enumerates **49** actual static registration prefixes, including the three literal foreach arrays expanded by the Roslyn extractor. It also checks the root composition's special serving entrypoint in the separate Host rows. A prefix is not a leaf command.

`route-coverage.tsv` records source provenance for all registered routes. `audited` means the actual handler grammar and distinct semantic variants have been reviewed in the matrix; it does **not** mean parity is qualified. `pending` can include partially reviewed rows but is never considered a complete audit. `capabilities.tsv` records leaf or behavior variants; the shared grammar table supplies common flags and defaults without duplicates. Paths beginning with `Commands/` are relative to `src/CMakeWorkflow/`; other short implementation names refer to the exact source candidates recorded in the source-manifest TSV. The `baseline_tests` column identifies existing tests or acceptance coverage, not new SDK-only qualification evidence. The `parity_required` column must add exact verified tests and evidence at the end of the relevant vertical slice before a row is marked `QUALIFIED`. Pure parser/help/rendering behavior is not a distinct app capability; the semantics/data/errors that it exposes are. Essential transport entrypoints are explicitly recorded, not silently deleted.

The first reviewed cuts cover Host lifecycle/provisioning/status, context inspection, trusted plugin operations, ServiceHub component inventory and essential serving transports, C# scripting/controller orchestration, Remote API/SSH provisioning, controller-local artifact CAS, developer lifecycle, Clang formatting/analysis, target ownership, project SDK/configuration authoring, Kit management, environment probes, ordinary and native provisioning including managed toolchain, vcpkg and Visual Studio. Current integrity result: 49 registered prefixes, 32 fully reviewed, profile fallback partially reviewed, 154 semantic capability rows all pending SDK parity. The remaining route prefixes are blocked from retirement until actual handler review, independently packaged SDK parity and final qualification.

Run (from repository root):

```sh
dotnet run --file tools/scripts/p18-verify-parity-inventory.cs -c Release -p:TreatWarningsAsErrors=true -- docs/adr/p18-inventory
dotnet run --file tools/scripts/p18-verify-parity-inventory.cs -c Release -p:TreatWarningsAsErrors=true -- docs/adr/p18-inventory --require-parity
```

The first checks stable route coverage, unique leaf IDs, source provenance and required fields. The second additionally refuses P19 retirement while any route is pending or any capability lacks qualified parity; it must currently fail. This source/matrix gate is necessary but not sufficient: actual SDK integration and compatibility tests are mandatory. Never mark a row qualified merely to unblock this gate.
