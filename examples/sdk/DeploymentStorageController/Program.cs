using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.Host.Workflows;
using System.Security.Cryptography;

DirectoryInfo temp = OperatingSystem.IsMacOS()
    ? Directory.CreateDirectory(Path.Combine("/private/tmp", "cmwf-deploy-" + Guid.NewGuid().ToString("N")[..12]))
    : Directory.CreateTempSubdirectory("cmwf-sdk-deploy-");
using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
CancellationToken ct = deadline.Token;
try
{
    string root = temp.FullName;
    string workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(workspace, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    Environment.SetEnvironmentVariable("CMAKEWORKFLOW_HISTORY_DB", Path.Combine(workspace, "history.sqlite"));
    Environment.SetEnvironmentVariable("CMAKEWORKFLOW_TOOL_STORE", Path.Combine(workspace, "tooling"));
    Environment.SetEnvironmentVariable("CMAKEWORKFLOW_STATE_DIR", Path.Combine(workspace, "state"));
    Environment.SetEnvironmentVariable("CMAKEWORKFLOW_EXPERIMENT_STORE", Path.Combine(workspace, "controller"));
    Environment.SetEnvironmentVariable("CMAKEWORKFLOW_ARTIFACT_CAS", Path.Combine(workspace, "actions"));
    Environment.SetEnvironmentVariable("CMAKEWORKFLOW_INCREMENTAL_DISPATCH", null);
    Environment.SetEnvironmentVariable("CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS", null);
    Environment.SetEnvironmentVariable("XDG_DATA_HOME", root);

    IDeploymentStorageAdministration storage = new DeploymentStorageAdministration();
    storage.InitializeNativeWorkspace(workspace);
    WorkflowStorageFormats before = await storage.InspectStorageAsync(workspace, ct);
    Check(before.OperationLedgerFormat == "binary-11", "Native epoch-11 fixture");
    string sentinel = Path.Combine(workspace, "evidence.txt");
    await File.WriteAllTextAsync(sentinel, "original evidence", ct);
    string backup = Path.Combine(root, "pre-upgrade");
    string planPath = Path.Combine(root, "upgrade.capnp");
    DeploymentInventoryReview plan = await storage.PlanOfflineAsync(new(workspace, planPath), ct);
    byte[] frame = await File.ReadAllBytesAsync(planPath, ct);
    Check(plan.UpgradeTargetEpoch == 12 && plan.LedgerFormat == "binary-11" &&
        plan.ApprovalSha256 == Convert.ToHexStringLower(SHA256.HashData(frame)), "Canonical upgrade plan and exact digest");
    await RefuseAsync<InvalidDataException>(() => storage.ApplyOfflineAsync(new(workspace, planPath,
        new string('0', 64), backup), ct));
    Check(!Directory.Exists(backup), "Wrong digest did not create backup");
    await File.WriteAllTextAsync(sentinel, "later effects", ct);
    await RefuseAsync<InvalidOperationException>(() => storage.ApplyOfflineAsync(new(workspace, planPath, plan.ApprovalSha256, backup), ct));
    Check(!Directory.Exists(backup) && await File.ReadAllTextAsync(sentinel, ct) == "later effects", "Stale plan preserved later effects");
    await File.WriteAllTextAsync(sentinel, "original evidence", ct);
    // Exact bytes are restored before applying the originally reviewed plan.
    DeploymentUpgradeResult applied = await storage.ApplyOfflineAsync(new(workspace, planPath, plan.ApprovalSha256, backup), ct);
    Check(applied == new DeploymentUpgradeResult(12, false) &&
        (await storage.InspectStorageAsync(workspace, ct)).OperationLedgerFormat == "binary-12", "Typed atomic epoch upgrade");
    Check(await storage.ApplyOfflineAsync(new(workspace, planPath, plan.ApprovalSha256, backup), ct) ==
        new DeploymentUpgradeResult(12, true), "Committed upgrade replay");
    DeploymentInventoryReview verified = await storage.VerifyBackupAsync(new(backup, plan.ApprovalSha256), ct);
    Check(verified.ApprovalSha256 == plan.ApprovalSha256 && verified.WorkspaceId == plan.WorkspaceId &&
        verified.Entries.SequenceEqual(plan.Entries), "Exact verified pre-upgrade backup");
    await RefuseAsync<InvalidOperationException>(() => storage.RestoreOfflineAsync(new(workspace, backup, plan.ApprovalSha256, false), ct));
    await RefuseAsync<InvalidDataException>(() => storage.RestoreOfflineAsync(new(workspace, backup, plan.ApprovalSha256, true), ct));
    Check((await storage.InspectStorageAsync(workspace, ct)).OperationLedgerFormat == "binary-12", "Restore refused divergent live state");

    Directory.Move(workspace, Path.Combine(root, "upgraded-saved"));
    Check(await storage.RestoreOfflineAsync(new(workspace, backup, plan.ApprovalSha256, true), ct) == DeploymentRestoreResult.Restored,
        "Verified restore at original vacant path");
    Check((await storage.InspectStorageAsync(workspace, ct)).OperationLedgerFormat == "binary-11" &&
        await File.ReadAllTextAsync(sentinel, ct) == "original evidence", "Exact source epoch and evidence restored");
    Check(await storage.RestoreOfflineAsync(new(workspace, backup, plan.ApprovalSha256, true), ct) == DeploymentRestoreResult.AlreadyVerified, "Restore replay");

    string external = Path.Combine(root, "external-cas");
    ArtifactCas cas = new(external);
    await cas.InitializeIndexedAsync(ct);
    Environment.SetEnvironmentVariable("CMAKEWORKFLOW_ARTIFACT_CAS", external);
    string multiBackup = Path.Combine(root, "multi-backup");
    await RefuseAsync<InvalidOperationException>(() => storage.BackupOfflineAsync(new(workspace, multiBackup), ct));
    DeploymentInventoryReview multi = await storage.BackupOfflineAsync(new(workspace, multiBackup, IncludeExternal: true), ct);
    Check(multi.ExternalRoots.Any(item => item.Path == external && !item.Entries.IsEmpty), "Explicit companion storage captured");
    Check((await storage.VerifyBackupAsync(new(multiBackup, multi.ApprovalSha256), ct)).ApprovalSha256 == multi.ApprovalSha256, "Multi-store backup verified");
    Directory.Move(workspace, Path.Combine(root, "restored-saved"));
    Directory.Move(external, Path.Combine(root, "external-saved"));
    Check(await storage.RestoreOfflineAsync(new(workspace, multiBackup, multi.ApprovalSha256, true), ct) == DeploymentRestoreResult.MultiStoreRestored &&
        Directory.Exists(external) && await File.ReadAllTextAsync(sentinel, ct) == "original evidence",
        "Verified native deployment and companion storage restored");

    string copied = Path.Combine(backup, "workspace", "evidence.txt");
    await File.WriteAllTextAsync(copied, "tampered", ct);
    await RefuseAsync<InvalidDataException>(() => storage.VerifyBackupAsync(new(backup, plan.ApprovalSha256), ct));
    Console.WriteLine("PASS package-only typed native deployment plan, stale/digest refusal, epoch cutover, backup verification, restore/replay, and multi-store recovery.");
}
finally
{
    temp.Delete(recursive: true);
}

static void Check(bool success, string description)
{
    if (!success)
    {
        throw new InvalidOperationException(description);
    }
}

static async Task RefuseAsync<T>(Func<Task> operation) where T : Exception
{
    try
    {
        await operation();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException("Expected refusal: " + typeof(T).Name);
}
