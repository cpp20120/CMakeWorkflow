using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Persistence;
using System.Collections.Immutable;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Developer.Workspaces;

internal static partial class DeploymentMaintenance
{
    internal static async Task<T> InspectWorkspaceAdoptionAsync<T>(string deployment, string catalog, string planFile,
        Func<DeploymentManifest, ImmutableArray<AdoptionBinding>, Task<T>> action, CancellationToken ct)
    {
        string workspace = ExistingWorkspace(deployment);
        _ = ExternalDestination(workspace, catalog);
        _ = ExternalDestination(workspace, planFile);
        using FileStream lease = WorkspaceDeploymentLease.Open(workspace, exclusive: true);
        DeploymentManifest manifest = await CaptureAsync(workspace, upgradeTarget: 0, includeExternal: true, ct,
            adoptionSnapshot: true);
        string[] local =
        [
            .. ConfiguredRoots(manifest.Roots).Append(WorkflowLedgerPath.Documents(workspace))
                .Where(path => path.Length != 0 && Within(workspace, path) && HasStorageEntry(path))
                .Distinct(WorkflowPlanner.PathComparer)
        ];
        using ExternalLeases companionLeases = new(manifest, catalog, local: local);
        foreach (DeploymentStorageRoot root in manifest.ExternalRoots)
        {
            if (WorkspaceStorageProbe.Overlaps(root.Path, planFile))
            {
                throw new InvalidOperationException("Adoption plan overlaps a deployment storage root: " + root.Path);
            }
        }

        await RequireExternalInventoriesAsync(manifest, ct, adoptionSnapshot: true);
        await RequireInventoryAsync(workspace, manifest, ct);
        return await action(manifest, ObserveWorkspaceBindings(manifest));
    }

    private static ImmutableArray<AdoptionBinding> ObserveWorkspaceBindings(DeploymentManifest manifest)
    {
        string deployment = manifest.Workspace;
        string documents = WorkflowLedgerPath.Documents(deployment);
        DeploymentRoots roots = manifest.Roots;
        List<AdoptionBinding> result = [];
        Add(WorkspaceStorageKind.ExecutionLedger, WorkflowLedgerPath.Resolve(deployment), owned: true);
        Add(WorkspaceStorageKind.DocumentStore, documents, owned: true);
        Add(WorkspaceStorageKind.Lore, roots.Source, owned: true);
        if (!string.IsNullOrEmpty(roots.ActionCache) && !WorkspaceStorageProbe.Overlaps(documents, roots.ActionCache))
        {
            WorkspaceStorageKind kind = File.Exists(Path.Combine(roots.ActionCache, "documents.sqlite"))
                ? WorkspaceStorageKind.DocumentStore
                : WorkspaceStorageKind.IndexedCas;
            Add(kind, roots.ActionCache, WorkspaceStorageProbe.Contains(deployment, roots.ActionCache));
        }

        Add(WorkspaceStorageKind.ManagedTooling, roots.Tooling,
            WorkspaceStorageProbe.Contains(deployment, roots.Tooling));
        Add(WorkspaceStorageKind.History, roots.History, WorkspaceStorageProbe.Contains(deployment, roots.History));
        Add(WorkspaceStorageKind.Controller, roots.Experiment,
            WorkspaceStorageProbe.Contains(deployment, roots.Experiment));
        Add(WorkspaceStorageKind.EnvironmentState, roots.EnvironmentState,
            WorkspaceStorageProbe.Contains(deployment, roots.EnvironmentState));

        return [.. result.OrderBy(static binding => binding.Location, StringComparer.Ordinal)];

        void Add(WorkspaceStorageKind kind, string path, bool owned)
        {
            // External user-wide stores are covered by the deployment proof. Ownership needs its own explicit contract.
            if (owned && Path.Exists(path))
            {
                (string schema, WorkspaceStorageCapabilities capabilities) = WorkspaceStorageProbe.Observe(kind, path);
                result.Add(new(new(Guid.NewGuid()), new(Guid.NewGuid()), kind, path, schema, capabilities));
            }
        }
    }
}