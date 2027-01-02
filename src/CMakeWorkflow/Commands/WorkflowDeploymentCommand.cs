namespace CMakeWorkflow.Commands;

internal static class WorkflowDeploymentCommand
{
    internal static Task<int> ExecuteAsync(IDeploymentStorageAdministration administration, string[] args, CancellationToken ct) => args switch
    {
        ["plan", string workspace, string plan, "--offline"] => PlanAsync(administration, workspace, plan, includeExternal: false, ct),
        ["plan", string workspace, string plan, "--offline", "--include-external"] =>
            PlanAsync(administration, workspace, plan, includeExternal: true, ct),
        ["apply", string workspace, string plan, string approval, string backup, "--offline"] =>
            ApplyAsync(administration, workspace, plan, approval, backup, ct),
        ["backup", string workspace, string backup, "--offline"] => BackupAsync(administration, workspace, backup,
            includeExternal: false, ct),
        ["backup", string workspace, string backup, "--offline", "--include-external"] =>
            BackupAsync(administration, workspace, backup, includeExternal: true, ct),
        ["verify", string backup, string approval] => VerifyAsync(administration, backup, approval, ct),
        ["restore", string workspace, string backup, string approval, "--offline", "--confirm-no-later-effects"] =>
            RestoreAsync(administration, workspace, backup, approval, ct),
        _ => Task.FromResult(CliUsage.Write())
    };

    private static async Task<int> PlanAsync(IDeploymentStorageAdministration administration, string workspace, string plan, bool includeExternal, CancellationToken ct)
    {
        DeploymentInventoryReview manifest = await administration.PlanOfflineAsync(new(workspace, plan, includeExternal), ct);
        PrintManifest(manifest, manifest.ApprovalSha256);
        Console.WriteLine(FormattableString.Invariant(
            $"Upgrade requires a verified pre-upgrade backup and externally stopped historical writers. Epoch {manifest.UpgradeTargetEpoch} fences previous writers."));
        return 0;
    }

    private static async Task<int> ApplyAsync(IDeploymentStorageAdministration administration, string workspace, string plan, string approval, string backup,
        CancellationToken ct)
    {
        DeploymentUpgradeResult result = await administration.ApplyOfflineAsync(new(workspace, plan, approval, backup), ct);
        Console.WriteLine(result.AlreadyCommitted ? "Approved upgrade already committed." :
            FormattableString.Invariant($"Approved upgrade committed at epoch {result.Epoch}."));
        return 0;
    }

    private static async Task<int> BackupAsync(IDeploymentStorageAdministration administration, string workspace, string backup, bool includeExternal,
        CancellationToken ct)
    {
        DeploymentInventoryReview manifest = await administration.BackupOfflineAsync(new(workspace, backup, includeExternal), ct);
        PrintManifest(manifest, manifest.ApprovalSha256);
        return 0;
    }

    private static async Task<int> VerifyAsync(IDeploymentStorageAdministration administration, string backup, string approval, CancellationToken ct)
    {
        PrintManifest(await administration.VerifyBackupAsync(new(backup, approval), ct), approval);
        return 0;
    }

    private static async Task<int> RestoreAsync(IDeploymentStorageAdministration administration, string workspace, string backup, string approval, CancellationToken ct)
    {
        DeploymentRestoreResult result = await administration.RestoreOfflineAsync(new(workspace, backup, approval, true), ct);
        Console.WriteLine(result switch
        {
            DeploymentRestoreResult.MultiStoreRestored => "Verified multi-store deployment restored at its original paths.",
            DeploymentRestoreResult.AlreadyVerified => "The original workspace already contains the verified backup.",
            DeploymentRestoreResult.Restored => "Verified backup restored at the original workspace path.",
            DeploymentRestoreResult.None => throw new InvalidDataException("Deployment restore did not report a result."),
            _ => throw new InvalidDataException("Unknown deployment restore result.")
        });
        return 0;
    }

    private static void PrintManifest(DeploymentInventoryReview manifest, string digest)
    {
        Console.WriteLine($"workspace={manifest.Workspace}");
        Console.WriteLine(
            $"workspaceId={manifest.WorkspaceId} ledger={manifest.LedgerFormat} catalog={manifest.CatalogVersion} targetEpoch={manifest.UpgradeTargetEpoch}");
        Console.WriteLine($"approvalSha256={digest} entries={manifest.Entries.Length} runtime={manifest.RuntimeId}");
        Console.WriteLine($"source={manifest.Roots.Source}");
        Console.WriteLine($"tooling={manifest.Roots.Tooling}");
        Console.WriteLine($"history={manifest.Roots.History}");
        Console.WriteLine($"experiment={manifest.Roots.Experiment}");
        Console.WriteLine($"actionCache={manifest.Roots.ActionCache}");
        Console.WriteLine($"environmentState={manifest.Roots.EnvironmentState}");
    }
}