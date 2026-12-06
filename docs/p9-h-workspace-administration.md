# P9.H Workspace administration SDK and Host integration

## Local library

The existing Developer assembly owns coordinated Workspace adoption, graph inspection,
collection planning/execution/recovery and archive/restore/retirement. CLI commands
retain parsing, JSON projection and exit codes. Neither Developer nor Host references
the CLI executable. Catalog schemas, canonical binary plans, exact review digests,
lease ordering, recovery checkpoints and native capability boundaries are unchanged.

`LocalWorkspaceAdministration` provides typed local entry points, plus its
`Catalog` property for catalog, retention and receipt APIs. Offline calls require
the caller to stop independent and historical writers. Cancellation is cooperative;
inspect the operation and reuse its exact UUID and reviewed plan rather than retrying
with a new identity. No execution epoch is automatically promoted.

## Host / Client

The normal Host does not advertise Workspace administration. Trusted operators
may configure a Host at launch with both absolute, existing directories:

* `CMAKEWORKFLOW_HOST_WORKSPACE_ADMIN_CATALOG`: one server-owned catalog.
* `CMAKEWORKFLOW_HOST_WORKSPACE_ADMIN_ARTIFACT_ROOT`: separate plan/archive directory,
  disjoint from the catalog and registered native storage.

All authenticated clients of that current-user endpoint are trusted catalog
administrators; this is not multi-tenant authorization. Do not configure this
authority on an endpoint shared with untrusted clients. Artifact arguments are
single filenames relative to the configured artifact root; the server does not
accept arbitrary catalog paths. The original authority validates native paths,
inventory, identity and approval. The Host does not migrate a catalog implicitly.

Use `client.Workspaces` for list, inspect, capabilities, archive planning and
verification, restore/retirement planning, apply, restore resume and receipts.
For example (existing initialized client, migrated catalog):

```csharp
var operation = Guid.NewGuid();
var plan = await client.Workspaces.PlanArchiveAsync(
    new(workspaceId, "snapshot", "snapshot.capnp", operation, true), ct);
// Review the plan before applying its exact digest.
var receipt = await client.Workspaces.ApplyAsync(
    new(WorkspaceLifecycleAction.Archive, plan.PlanName, plan.Sha256, operation, true), ct);
```

Mutating and planning lifecycle requests require explicit offline confirmation.
The confirmation is an operator assertion, not proof that external writers stopped.
RPC disconnect/cancellation can race with commitment; use the receipt API or the
same exact plan and operation identity. Restore resume uses the admitted native
plan. Collection, adoption, graph and retention administration are available
through the local typed SDK; no unrestricted remote native registration or
collection endpoint is exposed by this initial Host surface.

## Acceptance

The existing workspace lifecycle native fixture now includes an initialized SDK
connection, default-disabled capabilities, server-configured authority, explicit
offline confirmation and path refusals, incorrect approval refusal, archive
publication, exact replay, native receipt equality and archive verification.
Existing CLI, fault/recovery and historical compatibility fixtures remain in CI.
The change requires the strict Release/analyzer and NativeAOT platform matrix;
these tests are not claimed to have passed until CI reports their results.
