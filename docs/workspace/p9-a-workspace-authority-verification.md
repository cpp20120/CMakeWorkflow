# P9.A Workspace Authority verification

See [ADR 0021](../adr/0021-logical-workspace-authority.md) for the authority audit and [persistence inventory](../persistence/persistence-inventory.md#p9a-local-workspace-authority) for schema identities.

## Operator path

Keep one catalog for all placements administered together. The catalog defaults to `CMakeWorkflow.Workspaces` under the current account's local application data. Set `CMAKEWORKFLOW_WORKSPACE_CATALOG` or pass `--catalog DIR` to use an explicit location.

```text
CMakeWorkflow workspace --catalog CATALOG create NAME --tenant TENANT_UUID --owner OWNER_UUID --operation CREATE_UUID
CMakeWorkflow workspace --catalog CATALOG inspect WORKSPACE_UUID
CMakeWorkflow workspace --catalog CATALOG adopt plan WORKSPACE_UUID DEPLOYMENT PLAN.capnp --operation ADOPT_UUID --offline
CMakeWorkflow workspace --catalog CATALOG adopt apply PLAN.capnp --plan-sha APPROVED_SHA256 --offline
CMakeWorkflow workspace --catalog CATALOG storage list WORKSPACE_UUID
CMakeWorkflow workspace --catalog CATALOG verify WORKSPACE_UUID
```

Before plan or apply, stop the Host and other deployment and companion writers. Review the projected execution identity, epoch, dedicated placements, and external roots, then approve the printed exact plan SHA-256. Use the same frame and SHA-256 to reconcile a lost response. If the deployment inventory or Workspace revision changed before commit, make a new plan and approve its digest.

`storage probe KIND ROOT --offline` reports a recognized schema and capabilities. `storage register WORKSPACE REVISION BINDING DOMAIN KIND ROOT SCHEMA CAPABILITIES TENANT AUTHORITY MODE OPERATION [CONTRACT] --offline` requires an existing store and an expected revision. The same tenant may reuse a shareable domain only through the same domain UUID, authority, canonical placement and explicit shared contract. Tenant and authority values are UUIDs. Use the supplied capability names and preserve the original operation UUID when reconciling. External shared stores use this explicit registration path.

## Invariants and tests

| Invariant | Verification |
| --- | --- |
| Stable Workspace identity and durable mutation UUID | Concurrent creation with identical intent returns one Workspace and one receipt. Reusing the mutation UUID for a different intent is refused. |
| One binding per Workspace and domain, explicit sharing | A seeded transition model exercises valid registration, stale revisions, dedicated exclusion, one winning concurrent update, a shared fixture, and exact old-receipt replay. |
| Fail closed for conflicting placement or schema | Cases cover nested domains, redirected roots, foreign catalog approval, unknown schema and incompatible shared contracts. |
| Stale approval and original execution contracts | The Host acceptance harness changes a file after planning, advances the Workspace revision in a separate mutation, compares ledger and Document Store bytes, and replays the original request and operation ID with one recorded effect. |
| Commit recovery | The Host fault executable is stopped before document publication, after publication, before SQLite commit and after commit. Catalog reads see either the original or the committed revision. An exact approval retry reconciles after the physical inventory has evolved. |
| Existing readers and writers | Domain-specific readers, execution admission, deploy/restore and promotion keep their existing entry points. Native adoption uses the current deployment verifier and its root inventories. |

## Compilation and acceptance gates

The CI fast gate builds the solution with strict Release analyzers on Linux, Windows and macOS and runs the catalog tests. The Linux native lane tests adoption and process interruption for epochs 11–13. The manual incremental-dispatch acceptance adds an archived epoch-9 writer and an explicit fixture upgrade to produce epoch 10. The fixture upgrade is separate from adoption. The Cap’n Proto gate checks generated workspace bindings using the official compiler.

## Local Linux x64 results

| Check | Result |
| --- | --- |
| Strict Release solution build with warnings as errors | Passed with zero warnings and errors. |
| Workspace managed tests | Passed concurrent creation, revision checks, seeded registry transitions, verified receipts after catalog relocation, sharing, and publication fault tests. |
| Managed and NativeAOT adoption | Passed epochs 9–13 using an archived epoch-9 writer, an explicit epoch-10 fixture upgrade, the default epoch 11 and opt-in epochs 12 and 13. Ledger and Document Store bytes and replay identity were preserved. |
| Process interruption and reconciliation | Passed all four publication and commit boundaries. The fault CLI used the repository's isolated recovery build. |
| Regression suites | Host, history, tooling, source-bound execution, campaign Document Store, action cache, offline deployment backup/restore, and NativeAOT workflow archive and indexed CAS collection passed. The portable source test runner used the installed Linux Lore runtime. |
| Generated schema and graph | Official Cap’n Proto generator check and `graphify update .` passed. |

Windows and macOS compile and catalog gates are configured in CI. Runtime acceptance for those platforms remains pending. Domain registration assumes ordinary local paths and the quiescence contract in the ADR. Distinct catalogs or filesystem namespaces require separate administrative coordination.
