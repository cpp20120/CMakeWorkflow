using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Developer.Workspaces;

internal static partial class DeploymentMaintenance
{
    internal static string LifecycleRuntime() => RuntimePlatform();

    internal static async Task<DeploymentManifest> CaptureLifecycleDeploymentAsync(WorkspaceGraphScope scope,
        CancellationToken ct)
    {
        string path = scope.Deployment ?? throw new InvalidOperationException("Workspace has no adopted deployment.");
        WorkflowStorageFormats formats = await WorkflowStorageFormats.InspectAsync(path, ct);
        DeploymentRoots roots = DiscoverRoots(formats.SourceStore, formats.ToolStore);
        foreach (string external in ExternalPaths(path, roots))
        {
            if (HasStorageEntry(external) && !scope.Bindings.Any(binding => binding.Domain.Location == external))
            {
                throw new InvalidOperationException(
                    "An external deployment dependency has no coordinated dedicated binding: " + external);
            }
        }

        if (Directory.Exists(roots.ActionCache) &&
            !WorkflowPlanner.PathComparer.Equals(roots.ActionCache, formats.DocumentStore))
        {
            throw new NotSupportedException(
                "An independent action-cache backup requires its deployment lifecycle boundary.");
        }

        DeploymentManifest manifest =
            await CaptureAsync(path, upgradeTarget: 0, includeExternal: true, ct, fencedInventory: true);
        return manifest.WorkspaceId == scope.LegacyId
            ? manifest
            : throw new InvalidDataException("Adopted native identity changed.");
    }

    internal static bool IsLifecycleDeploymentBinding(DeploymentManifest manifest, WorkspaceStorageDomain domain)
    {
        string? native = domain.Kind switch
        {
            WorkspaceStorageKind.ExecutionLedger => WorkflowLedgerPath.Resolve(manifest.Workspace),
            WorkspaceStorageKind.DocumentStore => WorkflowLedgerPath.Documents(manifest.Workspace),
            WorkspaceStorageKind.Lore => manifest.Roots.Source,
            WorkspaceStorageKind.History => manifest.Roots.History,
            WorkspaceStorageKind.ManagedTooling => manifest.Roots.Tooling,
            WorkspaceStorageKind.Controller => manifest.Roots.Experiment,
            WorkspaceStorageKind.EnvironmentState => manifest.Roots.EnvironmentState,
            WorkspaceStorageKind.None or WorkspaceStorageKind.IndexedCas or WorkspaceStorageKind.Pipeline
                or WorkspaceStorageKind.Campaign => null,
            _ => null
        };
        return native is not null && WorkflowPlanner.PathComparer.Equals(native, domain.Location);
    }

    internal static async Task<DeploymentStorageRoot> CaptureLifecycleRootAsync(string path, CancellationToken ct) =>
        new(path, Directory.Exists(path) ? await InventoryAsync(path, ct) : await InventoryStorageAsync(path, ct));

    internal static Task
        VerifyLifecycleRootAsync(DeploymentStorageRoot expected, string actual, CancellationToken ct) =>
        RequireStorageInventoryAsync(expected, actual, ct);

    internal static Task CopyLifecycleRootAsync(DeploymentStorageRoot root, string source, string destination,
        CancellationToken ct) =>
        CopyStorageAsync(root, source, destination, ct);

    internal static Task CopyLifecycleEvidenceAsync(string source, string destination, CancellationToken ct) =>
        CopyFileAsync(Path.GetDirectoryName(source)!, source, destination,
            OperatingSystem.IsWindows() ? (ushort)0 : (ushort)384, ct);

    internal static Task RestoreLifecycleRootAsync(DeploymentStorageRoot root, string source, CancellationToken ct) =>
        RestoreExternalRootAsync(root, source, ct);

    internal static void VerifyLifecycleDeploymentPayload(DeploymentManifest deployment, string path) =>
        DurableAcceptanceStore.VerifyDeploymentLedger(path, deployment.WorkspaceId, deployment.LedgerFormat);

    internal static void RequireLifecycleDeploymentConfiguration(DeploymentManifest deployment) =>
        RequireCompatible(deployment, deployment.Workspace);

    internal static string CreateLifecycleStage(string parent) => CreateStage(parent);

    internal static void ConfirmLifecyclePublication(string path) => ConfirmDirectoryPublication(path);
}