using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Commands;

internal static partial class WorkflowDeploymentCommand
{
    private const string ManifestFile = "deployment.capnp";
    private const string PayloadDirectory = "workspace";
    private const string LeasePath = WorkspaceDeploymentLease.RelativePath;

    internal static Task<int> ExecuteAsync(string[] args, CancellationToken ct) => args switch
    {
        ["plan", string workspace, string plan, "--offline"] => PlanAsync(workspace, plan, includeExternal: false, ct),
        ["plan", string workspace, string plan, "--offline", "--include-external"] =>
            PlanAsync(workspace, plan, includeExternal: true, ct),
        ["apply", string workspace, string plan, string approval, string backup, "--offline"] =>
            ApplyAsync(workspace, plan, approval, backup, ct),
        ["backup", string workspace, string backup, "--offline"] => BackupAsync(workspace, backup, includeExternal: false, ct),
        ["backup", string workspace, string backup, "--offline", "--include-external"] =>
            BackupAsync(workspace, backup, includeExternal: true, ct),
        ["verify", string backup, string approval] => VerifyAsync(backup, approval, ct),
        ["restore", string workspace, string backup, string approval, "--offline", "--confirm-no-later-effects"] =>
            RestoreAsync(workspace, backup, approval, ct),
        _ => Task.FromResult(CliUsage.Write())
    };

    private static async Task<int> PlanAsync(string workspace, string plan, bool includeExternal, CancellationToken ct)
    {
        workspace = ExistingWorkspace(workspace);
        plan = ExternalDestination(workspace, plan);
        using FileStream lease = WorkspaceDeploymentLease.Open(workspace, exclusive: true);
        WorkflowStorageFormats formats = await WorkflowStorageFormats.InspectAsync(workspace, ct);
        ushort targetEpoch = DeploymentManifest.NextEpoch(formats.OperationLedgerFormat);
        if (targetEpoch == 0)
        {
            throw new InvalidOperationException("Upgrade requires a native epoch 9 through 12 workspace.");
        }
        DeploymentManifest manifest = await CaptureAsync(workspace, targetEpoch, includeExternal, ct);
        using ExternalLeases external = new(manifest, plan);
        await RequireExternalInventoriesAsync(manifest, ct);
        byte[] frame = manifest.Encode();
        string stage = plan + "." + Guid.NewGuid().ToString("N") + ".stage";
        try
        {
            await WriteManifestAsync(stage, frame, ct);
            DurableByteWriter.PublishNewFile(stage, plan);
        }
        finally
        {
            File.Delete(stage);
            File.Delete(stage + ".tmp");
        }

        PrintManifest(manifest, Digest(frame));
        Console.WriteLine(FormattableString.Invariant($"Upgrade requires a verified pre-upgrade backup and externally stopped historical writers. Epoch {targetEpoch} fences previous writers."));
        return 0;
    }

    private static async Task<int> ApplyAsync(string workspace, string planFile, string approval, string backup,
        CancellationToken ct)
    {
        workspace = ExistingWorkspace(workspace);
        string planPath = ExternalDestination(workspace, planFile);
        backup = ExternalDestination(workspace, backup);
        (DeploymentManifest plan, byte[] frame) = await ReadManifestAsync(planPath, approval, ct);
        RequireCompatible(plan, workspace);
        if (plan.UpgradeTargetEpoch == 0)
        {
            throw new InvalidDataException("The approved frame is not a supported upgrade plan.");
        }
        ushort targetEpoch = plan.UpgradeTargetEpoch;

        using FileStream lease = WorkspaceDeploymentLease.Open(workspace, exclusive: true);
        string ledgerPath = WorkflowLedgerPath.Resolve(workspace);
        string journal = ledgerPath + "-journal";
        if (Path.Exists(journal))
        {
            _ = await VerifyBackupAsync(backup, approval, ct);
            DurableAcceptanceStore.RecoverInterruptedDeploymentUpgrade(workspace);
            if (File.Exists(journal))
            {
                // SQLite may leave an inactive journal when a killed transaction
                // never wrote pages. Delete it only when the ledger matches the
                // verified pre-upgrade bytes, under the exclusive offline lease.
                string relative = Path.GetRelativePath(workspace, ledgerPath).Replace(Path.DirectorySeparatorChar, '/');
                DeploymentEntry original = plan.Entries.Single(entry => entry.Path == relative && !entry.Directory);
                await ArtifactStoreFiles.VerifyAsync(ledgerPath, original.Sha256, original.Length, ct);
                File.Delete(journal);
            }
        }
        using (DurableAcceptanceStore ledger = new(workspace, readOnly: true))
        {
            if (ledger.NativeFormatEpoch == targetEpoch)
            {
                if (ledger.ReadDeploymentUpgradeApproval(targetEpoch) != Digest(frame))
                {
                    throw new InvalidOperationException("The destination epoch has a different upgrade approval.");
                }
                using ExternalLeases committedExternal = new(plan, backup);
                _ = await VerifyBackupAsync(backup, approval, ct);
                await ledger.VerifyDeploymentAsync(ct, plan.ExternalRoots.Count == 0 ? null : plan.Roots.History, plan.ExternalRoots.Count != 0);
                Console.WriteLine("Approved upgrade already committed.");
                return 0;
            }
        }

        DeploymentManifest current = await CaptureAsync(workspace, targetEpoch, plan.ExternalRoots.Count != 0, ct);
        if (!frame.AsSpan().SequenceEqual(current.Encode()))
        {
            throw new InvalidOperationException("Approved upgrade plan is stale. Inspect and plan the stopped deployment again.");
        }

        using ExternalLeases external = new(current, backup);
        await RequireExternalInventoriesAsync(current, ct);
        await PublishBackupAsync(current, frame, backup, ct);
        await RequireInventoryAsync(workspace, current, ct);
        await DurableAcceptanceStore.UpgradeDeploymentEpochAsync(workspace, plan.WorkspaceId, Digest(frame), targetEpoch, ct);
        await RecoveryFaults.HitAsync("deployment-upgrade-after-commit", null, ct);
        using DurableAcceptanceStore upgraded = new(workspace, readOnly: true);
        if (upgraded.NativeFormatEpoch != targetEpoch || upgraded.ReadDeploymentUpgradeApproval(targetEpoch) != Digest(frame))
        {
            throw new InvalidDataException("Committed deployment upgrade receipt failed verification.");
        }
        await upgraded.VerifyDeploymentAsync(ct, current.ExternalRoots.Count == 0 ? null : current.Roots.History, current.ExternalRoots.Count != 0);
        Console.WriteLine(FormattableString.Invariant($"Approved upgrade committed at epoch {targetEpoch}."));
        return 0;
    }

    private static async Task<int> BackupAsync(string workspace, string backup, bool includeExternal, CancellationToken ct)
    {
        workspace = ExistingWorkspace(workspace);
        backup = ExternalDestination(workspace, backup);
        using FileStream lease = WorkspaceDeploymentLease.Open(workspace, exclusive: true);
        DeploymentManifest manifest = await CaptureAsync(workspace, upgradeTarget: 0, includeExternal, ct);
        using ExternalLeases external = new(manifest, backup);
        await RequireExternalInventoriesAsync(manifest, ct);
        byte[] frame = manifest.Encode();
        await PublishBackupAsync(manifest, frame, backup, ct);
        PrintManifest(manifest, Digest(frame));
        return 0;
    }

    private static async Task<int> VerifyAsync(string backup, string approval, CancellationToken ct)
    {
        DeploymentManifest manifest = await VerifyBackupAsync(CanonicalPath(backup), approval, ct);
        PrintManifest(manifest, approval);
        return 0;
    }

    private static async Task<int> RestoreAsync(string workspace, string backup, string approval, CancellationToken ct)
    {
        workspace = CanonicalPath(workspace);
        backup = ExternalDestination(workspace, backup);
        DeploymentManifest manifest = await VerifyBackupAsync(backup, approval, ct);
        RequireCompatible(manifest, workspace);
        if (manifest.ExternalRoots.Count != 0)
        {
            await RestoreExternalAsync(manifest, backup, approval, ct);
            Console.WriteLine("Verified multi-store deployment restored at its original paths.");
            return 0;
        }
        DeploymentStorageLease.RequireAvailable(workspace);
        if (Directory.Exists(workspace))
        {
            using FileStream lease = WorkspaceDeploymentLease.Open(workspace, exclusive: true);
            await RequireInventoryAsync(workspace, manifest, ct);
            ConfirmDirectoryPublication(workspace);
            Console.WriteLine("The original workspace already contains the verified backup.");
            return 0;
        }
        if (Path.Exists(workspace))
        {
            throw new InvalidOperationException("Restore requires the original workspace path to be vacant.");
        }

        string parent = Path.GetDirectoryName(workspace)!;
        string stage = CreateStage(parent);
        try
        {
            string restored = Path.Combine(stage, PayloadDirectory);
            await CopyTreeAsync(Path.Combine(backup, PayloadDirectory), restored, manifest.Entries, ct);
            await VerifySnapshotAsync(restored, manifest, ct);
            await RecoveryFaults.HitAsync("deployment-restore-before-publish", null, ct);
            ct.ThrowIfCancellationRequested();
            DurableByteWriter.PublishNewDirectory(restored, workspace);
            await RecoveryFaults.HitAsync("deployment-restore-after-publish", null, ct);
            Console.WriteLine("Verified backup restored at the original workspace path.");
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
        return 0;
    }

    private static async Task<DeploymentManifest> CaptureAsync(string workspace, ushort upgradeTarget, bool includeExternal, CancellationToken ct,
        bool adoptionSnapshot = false, bool fencedInventory = false)
    {
        WorkflowStorageFormats formats = await WorkflowStorageFormats.InspectAsync(workspace, ct);
        if (formats.OperationLedgerFormat is not ("binary-9" or "binary-10" or "binary-11" or "binary-12" or "binary-13") ||
            (upgradeTarget != 0 && upgradeTarget != DeploymentManifest.NextEpoch(formats.OperationLedgerFormat)))
        {
            throw new InvalidOperationException("Unsupported deployment layout or upgrade target.");
        }
        DeploymentRoots roots = DiscoverRoots(formats.SourceStore, formats.ToolStore);
        IReadOnlyList<DeploymentStorageRoot> external = includeExternal
            ? await CaptureExternalRootsAsync(workspace, roots, ct, adoptionSnapshot)
            : [];
        if (!includeExternal)
        {
            RequireLocalRoots(workspace, roots);
        }
        using DurableAcceptanceStore ledger = new(workspace, readOnly: true);
        if (fencedInventory)
        {
            DurableAcceptanceStore.VerifyDeploymentLedger(workspace, ledger.WorkspaceId, formats.OperationLedgerFormat);
        }
        else
        {
            await ledger.VerifyDeploymentAsync(ct, includeExternal ? roots.History : null, includeExternal);
            if (Directory.Exists(roots.ActionCache) &&
                !WorkflowPlanner.PathComparer.Equals(roots.ActionCache, formats.DocumentStore))
            {
                _ = await new ArtifactCas(roots.ActionCache).CollectAsync(apply: false, verifyPayloads: true, ct);
            }
            if (includeExternal)
            {
                await VerifyCompanionStoresAsync(roots, ct);
            }
        }
        List<DeploymentEntry> entries = await InventoryAsync(workspace, ct);
        return new DeploymentManifest(workspace, ledger.WorkspaceId, formats.OperationLedgerFormat,
            (ushort)(formats.DocumentCatalogVersion ?? 0), upgradeTarget, !OperatingSystem.IsWindows(),
            RuntimePlatform(), roots, entries)
        {
            ExternalRoots = external
        };
    }

    private static string ExistingWorkspace(string path)
    {
        string canonical = CanonicalPath(path);
        return Directory.Exists(canonical)
            ? canonical
            : throw new DirectoryNotFoundException("An existing workspace is required.");
    }

    private static string CanonicalPath(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return WorkflowPlanner.PathComparer.Equals(BuildTreeOwnership.CanonicalPath(full), full)
            ? full
            : throw new InvalidDataException("Deployment paths must be canonical and cannot be redirected.");
    }

    private static string ExternalDestination(string workspace, string path)
    {
        string full = CanonicalPath(path);
        return Within(workspace, full) || Within(full, workspace)
            ? throw new ArgumentException("Deployment files must be outside the workspace namespace.", nameof(path))
            : full;
    }

    private static bool Within(string parent, string path)
    {
        string relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static DeploymentRoots DiscoverRoots(string source, string tooling)
    {
        string data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        string state = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_STATE_DIR") is { Length: > 0 } stateDirectory
            ? Path.Combine(Path.GetFullPath(stateDirectory), "host-id")
            : Path.Combine(data, "CMakeWorkflow", "host-id");
        string actions = Environment.GetEnvironmentVariable("CMAKEWORKFLOW_ARTIFACT_CAS") ?? "";
        return new(source, tooling, HistoryStore.DefaultDatabasePath, ExperimentCommand.ExperimentStore(), actions, state);
    }

    private static void RequireLocalRoots(string workspace, DeploymentRoots roots)
    {
        foreach (string root in new[] { roots.Source, roots.Tooling, roots.History, roots.Experiment, roots.ActionCache,
                     roots.EnvironmentState })
        {
            if (root.Length == 0)
            {
                continue;
            }
            if (!Path.IsPathFullyQualified(root))
            {
                throw new InvalidOperationException("Deployment storage root must be absolute: " + root);
            }
            if (!Within(workspace, CanonicalPath(root)) && HasStorageEntry(root))
            {
                throw new InvalidOperationException("External storage root requires separate coordination: " + root);
            }
        }
    }

    private static string RuntimePlatform()
    {
        string system = OperatingSystem.IsLinux() ? "linux" :
            OperatingSystem.IsWindows() ? "win" :
            OperatingSystem.IsMacOS() ? "osx" :
            throw new PlatformNotSupportedException("Deployment storage requires Linux, Windows or macOS.");
        return system + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    }

    private static bool HasStorageEntry(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void RequireCompatible(DeploymentManifest manifest, string workspace)
    {
        if (!WorkflowPlanner.PathComparer.Equals(manifest.Workspace, workspace) ||
            manifest.UnixModes == OperatingSystem.IsWindows() ||
            manifest.RuntimeId != RuntimePlatform())
        {
            throw new InvalidDataException("Backup requires the original deployment path and matching runtime platform.");
        }
        string tooling = Tooling.Tools.ManagedToolStore.GetRoot();
        DeploymentRoots roots = DiscoverRoots(Sources.SourceStorePaths.ForWorkspace(workspace), tooling);
        if (manifest.Roots != roots)
        {
            throw new InvalidDataException("Configured deployment roots differ from the approved manifest.");
        }
        if (manifest.ExternalRoots.Count == 0)
        {
            RequireLocalRoots(workspace, roots);
        }
        else
        {
            ValidateRootMapping(manifest, roots);
        }
    }

    private static async Task PublishBackupAsync(DeploymentManifest manifest, byte[] frame, string backup, CancellationToken ct)
    {
        string approval = Digest(frame);
        if (Directory.Exists(backup))
        {
            _ = await VerifyBackupAsync(backup, approval, ct);
            ConfirmDirectoryPublication(backup);
            return;
        }

        string stage = CreateStage(Path.GetDirectoryName(backup)!);
        try
        {
            string payload = Path.Combine(stage, PayloadDirectory);
            await CopyTreeAsync(manifest.Workspace, payload, manifest.Entries, ct);
            await VerifySnapshotAsync(payload, manifest, ct);
            await CopyExternalPayloadsAsync(manifest, stage, ct);
            await RequireInventoryAsync(manifest.Workspace, manifest, ct);
            await RequireExternalInventoriesAsync(manifest, ct);
            await WriteManifestAsync(Path.Combine(stage, ManifestFile), frame, ct);
            await RecoveryFaults.HitAsync("deployment-backup-before-publish", null, ct);
            ct.ThrowIfCancellationRequested();
            DurableByteWriter.PublishNewDirectory(stage, backup);
            await RecoveryFaults.HitAsync("deployment-backup-after-publish", null, ct);
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                Directory.Delete(stage, recursive: true);
            }
        }
    }

    private static void ConfirmDirectoryPublication(string path)
    {
        for (string? directory = path; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            DurableByteWriter.SyncDeploymentDirectory(directory);
        }
    }

    private static async Task WriteManifestAsync(string path, byte[] frame, CancellationToken ct)
    {
        await DurableByteWriter.WriteAsync(path, frame, ct);
        using FileStream manifest = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        DurableByteWriter.SyncDeploymentFile(manifest);
    }

    private static async Task<DeploymentManifest> VerifyBackupAsync(string backup, string approval, CancellationToken ct)
    {
        if (!Directory.Exists(backup) || !File.Exists(Path.Combine(backup, ManifestFile)))
        {
            throw new InvalidDataException("Backup has no committed deployment manifest and payload.");
        }
        (DeploymentManifest manifest, _) = await ReadManifestAsync(Path.Combine(backup, ManifestFile), approval, ct);
        if (Directory.EnumerateFileSystemEntries(backup).Count() != (manifest.ExternalRoots.Count == 0 ? 2 : 3))
        {
            throw new InvalidDataException("Unexpected entries in deployment backup.");
        }
        await VerifySnapshotAsync(Path.Combine(backup, PayloadDirectory), manifest, ct);
        await VerifyExternalPayloadsAsync(manifest, backup, ct);
        return manifest;
    }

    private static async Task<(DeploymentManifest Manifest, byte[] Frame)> ReadManifestAsync(string file, string approval,
        CancellationToken ct)
    {
        using FileStream stream = OpenFile(Path.GetDirectoryName(file)!, file);
        if (stream.Length is < 16 or > DeploymentManifest.MaximumFrameBytes)
        {
            throw new InvalidDataException("Invalid deployment manifest length.");
        }
        byte[] frame = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(frame, ct);
        return stream.ReadByte() == -1 && string.Equals(Digest(frame), approval, StringComparison.Ordinal)
            ? (DeploymentManifest.Decode(frame), frame)
            : throw new InvalidDataException("Deployment manifest does not match the approved SHA-256.");
    }

    private static async Task VerifySnapshotAsync(string payload, DeploymentManifest manifest, CancellationToken ct)
    {
        await RequireInventoryAsync(payload, manifest, ct);
        DurableAcceptanceStore.VerifyDeploymentLedger(payload, manifest.WorkspaceId, manifest.LedgerFormat);
    }

    private static async Task RequireInventoryAsync(string root, DeploymentManifest expected, CancellationToken ct)
    {
        List<DeploymentEntry> actual = await InventoryAsync(root, ct);
        if (!actual.SequenceEqual(expected.Entries))
        {
            throw new InvalidDataException("Deployment file inventory differs from its approved manifest: " + root);
        }
    }

    private static async Task<List<DeploymentEntry>> InventoryAsync(string root, CancellationToken ct, bool allowLinks = false)
    {
        List<DeploymentEntry> entries = [];
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.TryPop(out string? path))
        {
            ct.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative == LeasePath || relative.EndsWith(DeploymentStorageLease.LockSuffix, StringComparison.Ordinal))
            {
                continue;
            }
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 && allowLinks && !OperatingSystem.IsWindows() && path != root)
            {
                string? link = new FileInfo(path).LinkTarget;
                if (link is null || Path.IsPathRooted(link) ||
                    !Within(root, BuildTreeOwnership.CanonicalPath(Path.Combine(Path.GetDirectoryName(path)!, link))))
                {
                    throw new InvalidDataException("Deployment symbolic link is redirected outside its owned root: " + path);
                }
                entries.Add(new(relative, false, 0, "", 0, link));
                continue;
            }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                relative.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith("-journal", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Deployment contains a redirected or uncheckpointed entry: " + path);
            }
            if (entries.Count >= (allowLinks ? DeploymentManifest.MaximumExternalEntries : DeploymentManifest.MaximumEntries))
            {
                throw new InvalidDataException("Deployment exceeds the manifest entry limit.");
            }

            ushort mode = 0;
            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode unixMode = File.GetUnixFileMode(path);
                if ((int)unixMode > 511)
                {
                    throw new InvalidDataException("Deployment contains unsupported Unix permission bits: " + path);
                }
                mode = (ushort)unixMode;
            }
            if ((attributes & FileAttributes.Directory) != 0)
            {
                entries.Add(new(relative, true, 0, "", mode));
                foreach (string child in Directory.EnumerateFileSystemEntries(path))
                {
                    pending.Push(child);
                }
            }
            else
            {
                using FileStream file = OpenFile(root, path);
                long length = file.Length;
                string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
                if (file.Position != length || length != file.Length)
                {
                    throw new InvalidDataException("Deployment file changed while reading: " + path);
                }
                entries.Add(new(relative, false, length, digest, mode));
            }
        }
        entries.Sort(static (left, right) => string.CompareOrdinal(left.Path, right.Path));
        return entries;
    }

    private static async Task CopyTreeAsync(string source, string destination, IReadOnlyList<DeploymentEntry> entries, CancellationToken ct)
    {
        foreach (DeploymentEntry entry in entries)
        {
            string relative = entry.Path.Replace('/', Path.DirectorySeparatorChar);
            string output = Path.GetFullPath(Path.Combine(destination, relative));
            if (!Within(destination, output) || Path.IsPathRooted(relative))
            {
                throw new InvalidDataException("Deployment manifest path escapes the workspace.");
            }
            if (entry.Directory)
            {
                _ = Directory.CreateDirectory(output);
                continue;
            }

            if (entry.LinkTarget is { } link)
            {
                _ = File.CreateSymbolicLink(output, link);
                continue;
            }
            string input = Path.Combine(source, relative);
            await CopyFileAsync(source, input, output, entry.Mode, ct);
        }

        foreach (DeploymentEntry entry in entries.Reverse().Where(entry => entry.Directory))
        {
            string path = Path.Combine(destination, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            SetMode(path, entry.Mode);
            DurableByteWriter.SyncDeploymentDirectory(path);
        }
    }

    private static async Task CopyFileAsync(string root, string input, string output, ushort mode, CancellationToken ct)
    {
        using FileStream reader = OpenFile(root, input);
        await using FileStream writer = new(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await reader.CopyToAsync(writer, ct);
        await writer.FlushAsync(ct);
        SetMode(output, mode);
        DurableByteWriter.SyncDeploymentFile(writer);
    }

    private static void SetMode(string path, ushort mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, (UnixFileMode)mode);
        }
    }

    private static string CreateStage(string parent)
    {
        string path = Path.Combine(parent, ".cmwf-deployment-" + Guid.NewGuid().ToString("N") + ".stage");
        _ = OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static FileStream OpenFile(string root, string file)
    {
        try
        {
            return OperationArtifactFile.OpenRead(root, file);
        }
        catch (Host.Protocol.ApplicationRefusal error)
        {
            throw new InvalidDataException("Deployment entry is not a safe regular file: " + file, error);
        }
    }

    private static string Digest(ReadOnlySpan<byte> frame) => Convert.ToHexStringLower(SHA256.HashData(frame));

    private static void PrintManifest(DeploymentManifest manifest, string digest)
    {
        Console.WriteLine($"workspace={manifest.Workspace}");
        Console.WriteLine($"workspaceId={manifest.WorkspaceId} ledger={manifest.LedgerFormat} catalog={manifest.CatalogVersion} targetEpoch={manifest.UpgradeTargetEpoch}");
        Console.WriteLine($"approvalSha256={digest} entries={manifest.Entries.Count} runtime={manifest.RuntimeId}");
        Console.WriteLine($"source={manifest.Roots.Source}");
        Console.WriteLine($"tooling={manifest.Roots.Tooling}");
        Console.WriteLine($"history={manifest.Roots.History}");
        Console.WriteLine($"experiment={manifest.Roots.Experiment}");
        Console.WriteLine($"actionCache={manifest.Roots.ActionCache}");
        Console.WriteLine($"environmentState={manifest.Roots.EnvironmentState}");
    }
}
