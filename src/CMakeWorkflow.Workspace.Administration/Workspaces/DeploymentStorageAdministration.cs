using System.Collections.Immutable;
using System.Security.Cryptography;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Developer.Workspaces;

public sealed record DeploymentPlanRequest(string Workspace, string Plan, bool IncludeExternal = false);
public sealed record DeploymentBackupRequest(string Workspace, string Backup, bool IncludeExternal = false);
public sealed record DeploymentApprovalRequest(string Backup, string ApprovalSha256);
public sealed record DeploymentUpgradeRequest(string Workspace, string Plan, string ApprovalSha256, string Backup);
public sealed record DeploymentRestoreRequest(string Workspace, string Backup, string ApprovalSha256, bool ConfirmNoLaterEffects);

public sealed record DeploymentStorageRoots(string Source, string Tooling, string History, string Experiment,
    string ActionCache, string EnvironmentState);
public sealed record DeploymentInventoryEntry(string Path, bool Directory, long Length, string Sha256, ushort Mode, string? LinkTarget);
public sealed record DeploymentExternalInventory(string Path, ImmutableArray<DeploymentInventoryEntry> Entries);
public sealed record DeploymentInventoryReview(string Workspace, string WorkspaceId, string LedgerFormat,
    ushort CatalogVersion, ushort UpgradeTargetEpoch, bool UnixModes, string RuntimeId, string ApprovalSha256,
    DeploymentStorageRoots Roots, ImmutableArray<DeploymentInventoryEntry> Entries,
    ImmutableArray<DeploymentExternalInventory> ExternalRoots);

public sealed record DeploymentUpgradeResult(ushort Epoch, bool AlreadyCommitted);
public enum DeploymentRestoreResult
{
    None,
    Restored,
    AlreadyVerified,
    MultiStoreRestored
}

public interface IDeploymentStorageAdministration
{
    void InitializeNativeWorkspace(string workspace);
    Task<WorkflowStorageFormats> InspectStorageAsync(string workspace, CancellationToken ct = default);
    Task<DeploymentInventoryReview> PlanOfflineAsync(DeploymentPlanRequest request, CancellationToken ct = default);
    Task<DeploymentUpgradeResult> ApplyOfflineAsync(DeploymentUpgradeRequest request, CancellationToken ct = default);
    Task<DeploymentInventoryReview> BackupOfflineAsync(DeploymentBackupRequest request, CancellationToken ct = default);
    Task<DeploymentInventoryReview> VerifyBackupAsync(DeploymentApprovalRequest request, CancellationToken ct = default);
    Task<DeploymentRestoreResult> RestoreOfflineAsync(DeploymentRestoreRequest request, CancellationToken ct = default);
}

/// <summary>Offline storage operations against the original native deployment authority.</summary>
/// <remarks>The caller must stop independent and historical writers before use and retain the exact approved plan,
/// digest, and backup. A restore requires the caller to confirm that no later external effects would be discarded.
/// The existing lease, inventory verification, exact backup frames and recovery checkpoints remain authoritative.</remarks>
public sealed class DeploymentStorageAdministration : IDeploymentStorageAdministration
{
    public void InitializeNativeWorkspace(string workspace) =>
        BinaryWorkflowAdmission.InitializeWorkspace(Path.GetFullPath(workspace));

    public Task<WorkflowStorageFormats> InspectStorageAsync(string workspace, CancellationToken ct = default) =>
        WorkflowStorageFormats.InspectAsync(Path.GetFullPath(workspace), ct);

    public async Task<DeploymentInventoryReview> PlanOfflineAsync(DeploymentPlanRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Review(await DeploymentMaintenance.PlanAsync(request.Workspace, request.Plan, request.IncludeExternal, ct));
    }

    public Task<DeploymentUpgradeResult> ApplyOfflineAsync(DeploymentUpgradeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return DeploymentMaintenance.ApplyAsync(request.Workspace, request.Plan, request.ApprovalSha256, request.Backup, ct);
    }

    public async Task<DeploymentInventoryReview> BackupOfflineAsync(DeploymentBackupRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Review(await DeploymentMaintenance.BackupAsync(request.Workspace, request.Backup, request.IncludeExternal, ct));
    }

    public async Task<DeploymentInventoryReview> VerifyBackupAsync(DeploymentApprovalRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Review(await DeploymentMaintenance.VerifyAsync(request.Backup, request.ApprovalSha256, ct));
    }

    public Task<DeploymentRestoreResult> RestoreOfflineAsync(DeploymentRestoreRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.ConfirmNoLaterEffects
            ? DeploymentMaintenance.RestoreAsync(request.Workspace, request.Backup, request.ApprovalSha256, ct)
            : throw new InvalidOperationException("Restore requires confirmation that no later external effects would be discarded.");
    }

    private static DeploymentInventoryReview Review(DeploymentManifest manifest) => new(manifest.Workspace,
        manifest.WorkspaceId, manifest.LedgerFormat, manifest.CatalogVersion, manifest.UpgradeTargetEpoch, manifest.UnixModes,
        manifest.RuntimeId, Convert.ToHexStringLower(SHA256.HashData(manifest.Encode())),
        new(manifest.Roots.Source, manifest.Roots.Tooling, manifest.Roots.History, manifest.Roots.Experiment,
            manifest.Roots.ActionCache, manifest.Roots.EnvironmentState),
        [.. manifest.Entries.Select(Entry)],
        [.. manifest.ExternalRoots.Select(static root => new DeploymentExternalInventory(root.Path, [.. root.Entries.Select(Entry)]))]);

    private static DeploymentInventoryEntry Entry(DeploymentEntry entry) =>
        new(entry.Path, entry.Directory, entry.Length, entry.Sha256, entry.Mode, entry.LinkTarget);
}
