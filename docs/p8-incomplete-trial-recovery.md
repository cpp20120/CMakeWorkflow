# P8 incomplete trial recovery

```text
CMakeWorkflow dagflow recovery inspect RUN_DIRECTORY TRIAL_ID
CMakeWorkflow dagflow recovery resume RUN_DIRECTORY TRIAL_ID
CMakeWorkflow profile inspect-historical RUN_DIRECTORY
```

Mutation and weak-memory runs print the trial ID with the result directory.
Fuzz runs print the run directory and trial ID before the build. The Host and
SDK accept the same explicit selection through `CampaignService.InspectAsync`
and `CampaignService.ResumeAsync`. Historical capture and series continuation
use `profile run-historical --resume` with the admitted options.

| Retained state | Permitted action |
| --- | --- |
| Admission with no intent | Recheck the definition, execution inputs and writer ownership, then dispatch the first admitted command. |
| Intent with unknown external outcome | Preserve the selected attempt and identify the unresolved command. The run stays unresolved. |
| Committed outcome | Verify and replay the recorded observation. Dispatch later commands only once their dependencies are verified. Nonzero exits and completed timeouts remain outcomes. |
| Partial domain evidence | Check the published prefix or inventory against its producing outcome, then continue publication or the remaining admitted plan. |
| Published result | Validate the retained result and its bindings, then commit terminal evidence under the existing writer lease. |
| Terminal completion | Verify terminal identity and restore projections for the active attempt. |
| Missing or conflicting authority | Preserve the selected directory and report the evidence that needs repair. |

Protocol mutation, queue mutation and weak-memory share replay and publication
through `MutationNativeRun`. The admitted source identities and compiler
identity stay fixed. Generated inputs are checked against deterministic
reconstruction. The journal binds compiled objects and executables to
successful compiler outcomes. Protocol mutant elapsed values use the retained
command durations. A failed baseline compilation retains an ordered build
failure observation in mutation result format v2. Earlier result frames remain
readable. Queue compile failures retain the original exit and timeout semantics.
Weak-memory compares the regenerated variant and checker plan with admission
before resuming and rebuilds checker observations from committed output.

Fuzz recovery keeps initial seed payloads and an immutable typed inventory tied
to the successful build, including the executable digest. The inventory fixes
replay order. Each committed replay or campaign outcome binds the corpus and
crash inventory observed at that boundary. The final corpus and indexed CAS
reference can finish publication after an interruption. Active or unobserved
engine effects leave the working corpus and crash artifacts in the unresolved
attempt. A separate fresh invocation allocates a distinct run and trial ID.

Historical inspection reads the P7 native schedule and journal, prefix, seal and
result. P7 retains the existing admission, ordinal, migration and multi-seed
authority. The dispatcher reports observed command failures and unknown effects
through separate recovery dispositions.

The campaign journal and existing Document Store and indexed CAS remain the
authority. The campaign writer lease and active trial marker fence changes in a
shared output directory. Reports and inventory JSON are regenerated from
authoritative evidence. Older incomplete trials without the admitted input
identity can still be inspected when their evidence is available. Their
subprocesses require reconciliation before a fresh attempt.

## Verification

The Campaigns process harness interrupts a child CLI at admission, pre-intent,
unknown outcome, committed outcome, result and terminal boundaries. It checks
trial and command identities, one-writer behavior, input and executable
substitution, missing output and idempotent projection repair. The fuzz harness
also covers initialization, replay, campaign, final inventory and indexed CAS
publication. The P7 process fixtures cover the measurement prefix and seal.

| Check | Result |
| --- | --- |
| Strict Release solution build with analyzers | Passed with 0 warnings and 0 errors. |
| Campaigns managed regressions | Passed. |
| Storage.Documents and History managed regressions | Passed. |
| Profiling managed regressions | Passed, including historical capture, saved order, tamper rejection and cancellation. |
| Host and SDK | Passed the campaign RPC round trip and fault-enabled process recovery suite. |
| Integration recovery with the fault-enabled CLI | Passed all 11 reported scenarios. |
| Cap’n Proto official CLI and C++ oracle | Passed with Cap’n Proto 1.5.0. The official compiler also accepted the mutation schema. |
| Linux x64 NativeAOT fuzz recovery | Passed 13 libFuzzer interruption scenarios and four external adapter scenarios. Merge, failed-input triage, CAS collection and repeated History import passed without public projections. |
| Linux x64 NativeAOT historical recovery | Passed inspection of committed and unpublished measurements, the published prefix, the seal, terminal completion and uncertain intent. Resumed the sealed fixture through the native CLI. |
| Linux x64 NativeAOT mutation and weak-memory recovery | Passed 18 interruption cases across protocol mutation, queue mutation and weak-memory, plus recovery of an observed protocol baseline compilation failure. Concurrent resume, input and executable substitution, missing output and idempotent terminal restoration checks passed. |

The Linux verification environment ran real libFuzzer. AFL++ and honggfuzz
command fixtures exercised interruption and corpus mutation through their
adapters. The weak-memory fixture exercised checker result and failure
interpretation using executable test programs. Live AFL++, honggfuzz and Relacy
runs and Windows and macOS runtime acceptance remain unverified.

The managed test executables expose these acceptance paths:

```text
Campaigns.Tests --campaign-recovery-tests NATIVE_CLI FAULT_CLI
Campaigns.Tests --native-fuzz-tests NATIVE_CLI FAULT_CLI
Profiling.Tests --historical-p8-aot-tests NATIVE_CLI
Host.Tests --campaign-recovery-wire-tests
Host.Tests --process-recovery-tests
IntegrationTests FAULT_CLI --recovery
```

`NATIVE_CLI` is the Linux x64 NativeAOT publication. `FAULT_CLI` is a test
publication with `RecoveryFaultInjection=true`. Fault-enabled binaries expose
the barriers used to terminate the producer processes.

P8 changes the CMake ordered journal and campaign evidence reader, the Campaigns
runner and CLI, the Contracts and Client/Host RPC facade, the historical
inspection path, and the managed campaign, Host and process fixtures.
