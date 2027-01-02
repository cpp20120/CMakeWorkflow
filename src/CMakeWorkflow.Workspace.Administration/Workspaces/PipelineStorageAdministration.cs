using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Pipelines.Persistence;

namespace CMakeWorkflow.Developer.Workspaces;

public sealed record PipelineMigrationPlanRequest(string LedgerPath, string PlanPath);
public sealed record PipelineMigrationApproval(string LedgerPath, string PlanPath, string Sha256);
public sealed record OfflinePipelineMigrationRequest(string LedgerPath, string PlanPath, string ApprovalSha256, string BackupPath);
public sealed record PipelineMigrationResult(string LedgerPath, string PlanPath, string ApprovalSha256, string BackupPath);

public interface IPipelineStorageAdministration
{
    Task<PipelineMigrationApproval> PlanAsync(PipelineMigrationPlanRequest request, CancellationToken ct = default);
    Task<PipelineMigrationResult> ApplyOfflineAsync(OfflinePipelineMigrationRequest request, CancellationToken ct = default);
}

/// <summary>Offline migration of historical pipeline storage using the existing native ledger cutover.</summary>
/// <remarks>The caller must own the filesystem authority. Planning is read-only with respect to the ledger;
/// applying requires explicit approval of exact plan bytes and the ledger's exclusive deployment lease.
/// The existing transactional migration, verified backup and replay receipt remain authoritative.</remarks>
public sealed class PipelineStorageAdministration : IPipelineStorageAdministration
{
    public async Task<PipelineMigrationApproval> PlanAsync(PipelineMigrationPlanRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string ledger = Path.GetFullPath(request.LedgerPath);
        string plan = Path.GetFullPath(request.PlanPath);
        string sha = await PipelineLedger.PlanMigrationAsync(ledger, plan, ct);
        return new(ledger, plan, sha);
    }

    /// <summary>Applies an explicit offline cutover on the blocking SQLite migration worker.</summary>
    /// <remarks>Cancellation cooperates at the durable migration checkpoints; an interruption after commit
    /// does not undo committed evidence. Retrying the identical request verifies its durable receipt.</remarks>
    public Task<PipelineMigrationResult> ApplyOfflineAsync(OfflinePipelineMigrationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string ledger = Path.GetFullPath(request.LedgerPath);
        string plan = Path.GetFullPath(request.PlanPath);
        string backup = Path.GetFullPath(request.BackupPath);
        return Task.Run(() =>
        {
            PipelineLedger.ApplyMigration(ledger, plan, request.ApprovalSha256, backup,
                fault => RecoveryFaults.HitAsync(fault, null, ct).GetAwaiter().GetResult(), ct);
            return new PipelineMigrationResult(ledger, plan, request.ApprovalSha256, backup);
        }, ct);
    }
}
