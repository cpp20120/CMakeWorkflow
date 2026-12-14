namespace CMakeWorkflow.Commands;

internal static class WorkflowDeploymentCommand
{
    internal static Task<int> ExecuteAsync(string[] args, CancellationToken ct) => args switch
    {
        ["plan", string workspace, string plan, "--offline"] => PlanAsync(workspace, plan, includeExternal: false, ct),
        ["plan", string workspace, string plan, "--offline", "--include-external"] =>
            PlanAsync(workspace, plan, includeExternal: true, ct),
        ["apply", string workspace, string plan, string approval, string backup, "--offline"] =>
            ApplyAsync(workspace, plan, approval, backup, ct),
        ["backup", string workspace, string backup, "--offline"] => BackupAsync(workspace, backup,
            includeExternal: false, ct),
        ["backup", string workspace, string backup, "--offline", "--include-external"] =>
            BackupAsync(workspace, backup, includeExternal: true, ct),
        ["verify", string backup, string approval] => VerifyAsync(backup, approval, ct),
        ["restore", string workspace, string backup, string approval, "--offline", "--confirm-no-later-effects"] =>
            RestoreAsync(workspace, backup, approval, ct),
        _ => Task.FromResult(CliUsage.Write())
    };

    private static async Task<int> PlanAsync(string workspace, string plan, bool includeExternal, CancellationToken ct)
    {
        DeploymentManifest manifest = await DeploymentMaintenance.PlanAsync(workspace, plan, includeExternal, ct);
        PrintManifest(manifest, Digest(manifest));
        Console.WriteLine(FormattableString.Invariant(
            $"Upgrade requires a verified pre-upgrade backup and externally stopped historical writers. Epoch {manifest.UpgradeTargetEpoch} fences previous writers."));
        return 0;
    }

    private static async Task<int> ApplyAsync(string workspace, string plan, string approval, string backup,
        CancellationToken ct)
    {
        Console.WriteLine(await DeploymentMaintenance.ApplyAsync(workspace, plan, approval, backup, ct));
        return 0;
    }

    private static async Task<int> BackupAsync(string workspace, string backup, bool includeExternal,
        CancellationToken ct)
    {
        DeploymentManifest manifest = await DeploymentMaintenance.BackupAsync(workspace, backup, includeExternal, ct);
        PrintManifest(manifest, Digest(manifest));
        return 0;
    }

    private static async Task<int> VerifyAsync(string backup, string approval, CancellationToken ct)
    {
        PrintManifest(await DeploymentMaintenance.VerifyAsync(backup, approval, ct), approval);
        return 0;
    }

    private static async Task<int> RestoreAsync(string workspace, string backup, string approval, CancellationToken ct)
    {
        Console.WriteLine(await DeploymentMaintenance.RestoreAsync(workspace, backup, approval, ct));
        return 0;
    }

    private static string Digest(DeploymentManifest manifest) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(manifest.Encode()));

    private static void PrintManifest(DeploymentManifest manifest, string digest)
    {
        Console.WriteLine($"workspace={manifest.Workspace}");
        Console.WriteLine(
            $"workspaceId={manifest.WorkspaceId} ledger={manifest.LedgerFormat} catalog={manifest.CatalogVersion} targetEpoch={manifest.UpgradeTargetEpoch}");
        Console.WriteLine($"approvalSha256={digest} entries={manifest.Entries.Count} runtime={manifest.RuntimeId}");
        Console.WriteLine($"source={manifest.Roots.Source}");
        Console.WriteLine($"tooling={manifest.Roots.Tooling}");
        Console.WriteLine($"history={manifest.Roots.History}");
        Console.WriteLine($"experiment={manifest.Roots.Experiment}");
        Console.WriteLine($"actionCache={manifest.Roots.ActionCache}");
        Console.WriteLine($"environmentState={manifest.Roots.EnvironmentState}");
    }
}