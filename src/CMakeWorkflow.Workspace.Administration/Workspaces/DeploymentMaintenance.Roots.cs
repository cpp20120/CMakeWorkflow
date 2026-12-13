using System.Globalization;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Developer.Workspaces;

internal static partial class DeploymentMaintenance
{
    private const string ExternalPayloadDirectory = "stores";

    private static string[] ConfiguredRoots(DeploymentRoots roots) =>
        [roots.Source, roots.Tooling, roots.History, roots.Experiment, roots.ActionCache, roots.EnvironmentState];

    private static string[] ExternalPaths(string workspace, DeploymentRoots roots) =>
    [
        .. ConfiguredRoots(roots).Where(path => path.Length != 0).Select(path => Path.IsPathFullyQualified(path)
                ? CanonicalPath(path)
                : throw new InvalidDataException("Deployment storage root must be absolute: " + path))
            .Where(path => !Within(workspace, path)).Distinct(WorkflowPlanner.PathComparer)
            .Order(StringComparer.Ordinal)
    ];

    private static async Task VerifyCompanionStoresAsync(DeploymentRoots roots, CancellationToken ct)
    {
        if (File.Exists(roots.History))
        {
            await VerifyStoreDatabaseAsync(roots.History, [7, 8], ct);
        }

        if (Directory.Exists(roots.Experiment))
        {
            await ExperimentStoreMaintenance.VerifyDeploymentStoreAsync(roots.Experiment, ct);
        }

        string manifests = Path.Combine(roots.Tooling, "manifests");
        if (Directory.Exists(manifests))
        {
            foreach (string file in Directory.EnumerateFiles(manifests, "*.capnp"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.EndsWith(".native", StringComparison.Ordinal))
                {
                    _ = await Tooling.Tools.ManagedEnvironmentLocks.ReadNativeAsync(name[..^7], ct);
                }
                else
                {
                    _ = await Tooling.Tools.ManagedEnvironmentLocks.ReadAsync(name, ct);
                }
            }
        }
    }

    internal static async Task VerifyStoreDatabaseAsync(string path, int[] supportedVersions, CancellationToken ct)
    {
        SQLitePCL.Batteries.Init();
        using SqliteConnection database = new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await database.OpenAsync(ct);
        using SqliteCommand command = database.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        if (await command.ExecuteScalarAsync(ct) is not long version || !supportedVersions.Contains((int)version))
        {
            throw new InvalidDataException("Unsupported deployment storage database schema: " + path);
        }

        command.CommandText = "PRAGMA integrity_check;";
        if (await command.ExecuteScalarAsync(ct) is not "ok")
        {
            throw new InvalidDataException("Corrupt deployment storage database: " + path);
        }

        command.CommandText = "PRAGMA foreign_key_check;";
        if (await command.ExecuteScalarAsync(ct) is not null)
        {
            throw new InvalidDataException("Deployment storage database has dangling foreign keys: " + path);
        }
    }

    private static async Task<IReadOnlyList<DeploymentStorageRoot>> CaptureExternalRootsAsync(string workspace,
        DeploymentRoots roots, CancellationToken ct, bool adoptionSnapshot = false)
    {
        List<DeploymentStorageRoot> result = [];
        foreach (string path in ExternalPaths(workspace, roots))
        {
            if (HasStorageEntry(path))
            {
                result.Add(new(path, await InventoryStorageAsync(path, ct)));
            }
        }

        ValidateIndependentRoots(workspace, result, adoptionSnapshot ? roots.Tooling : null);
        return result;
    }

    private static void ValidateIndependentRoots(string workspace, IReadOnlyList<DeploymentStorageRoot> roots,
        string? observedToolingParent = null)
    {
        foreach (DeploymentStorageRoot root in roots)
        {
            if (Within(root.Path, workspace) ||
                (!WorkflowPlanner.PathComparer.Equals(root.Path, observedToolingParent) &&
                 roots.Any(other => other != root && Within(root.Path, other.Path))))
            {
                throw new InvalidDataException(
                    "Overlapping deployment roots require a dedicated storage configuration: " + root.Path);
            }
        }
    }

    private static void ValidateRootMapping(DeploymentManifest manifest, DeploymentRoots roots,
        bool adoptionSnapshot = false)
    {
        string[] configured = ExternalPaths(manifest.Workspace, roots);
        ValidateIndependentRoots(manifest.Workspace, manifest.ExternalRoots, adoptionSnapshot ? roots.Tooling : null);
        foreach (DeploymentStorageRoot root in manifest.ExternalRoots)
        {
            if (!configured.Contains(root.Path, WorkflowPlanner.PathComparer) ||
                !WorkflowPlanner.PathComparer.Equals(CanonicalPath(root.Path), root.Path))
            {
                throw new InvalidDataException("Backup external root is outside the approved storage configuration.");
            }
        }

        foreach (string path in configured)
        {
            if (manifest.ExternalRoots.All(root => !WorkflowPlanner.PathComparer.Equals(root.Path, path)) &&
                HasStorageEntry(path))
            {
                throw new InvalidOperationException("An external storage root appeared after deployment approval: " +
                                                    path);
            }
        }
    }

    private static async Task<List<DeploymentEntry>> InventoryStorageAsync(string path, CancellationToken ct)
    {
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
        {
            if (HasStorageEntry(path + suffix))
            {
                throw new InvalidDataException("External SQLite database has uncheckpointed sidecars: " + path);
            }
        }

        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) != 0)
        {
            return await InventoryAsync(path, ct, allowLinks: true);
        }

        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
        {
            throw new InvalidDataException("External storage file is redirected: " + path);
        }

        using FileStream file = OpenFile(Path.GetDirectoryName(path)!, path);
        long length = file.Length;
        string hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(file, ct));
        if (file.Position != length || file.Length != length)
        {
            throw new InvalidDataException("External storage file changed while reading: " + path);
        }

        ushort mode = OperatingSystem.IsWindows() ? (ushort)0 : (ushort)File.GetUnixFileMode(path);
        return mode <= 511
            ? [new(".", false, length, hash, mode)]
            : throw new InvalidDataException("External storage file has unsupported Unix permission bits: " + path);
    }

    private static string StoragePayload(string backup, int index) =>
        Path.Combine(backup, ExternalPayloadDirectory, index.ToString(CultureInfo.InvariantCulture));

    private static async Task RequireExternalInventoriesAsync(DeploymentManifest manifest, CancellationToken ct,
        bool adoptionSnapshot = false)
    {
        if (adoptionSnapshot || manifest.ExternalRoots.Count != 0)
        {
            ValidateRootMapping(manifest, manifest.Roots, adoptionSnapshot);
        }

        foreach (DeploymentStorageRoot root in manifest.ExternalRoots)
        {
            await RequireStorageInventoryAsync(root, root.Path, ct);
        }
    }

    private static async Task RequireStorageInventoryAsync(DeploymentStorageRoot expected, string path,
        CancellationToken ct)
    {
        if (!(await InventoryStorageAsync(path, ct)).SequenceEqual(expected.Entries))
        {
            throw new InvalidDataException("External storage differs from its approved inventory: " + path);
        }
    }

    private static async Task CopyExternalPayloadsAsync(DeploymentManifest manifest, string stage, CancellationToken ct)
    {
        if (manifest.ExternalRoots.Count == 0)
        {
            return;
        }

        string directory = Path.Combine(stage, ExternalPayloadDirectory);
        _ = Directory.CreateDirectory(directory);
        for (int i = 0; i < manifest.ExternalRoots.Count; i++)
        {
            DeploymentStorageRoot root = manifest.ExternalRoots[i];
            string target = StoragePayload(stage, i);
            await CopyStorageAsync(root, root.Path, target, ct);
            await RequireStorageInventoryAsync(root, target, ct);
            await RecoveryFaults.HitAsync("deployment-backup-after-storage-stage",
                i.ToString(CultureInfo.InvariantCulture), ct);
        }

        DurableByteWriter.SyncDeploymentDirectory(directory);
    }

    private static async Task VerifyExternalPayloadsAsync(DeploymentManifest manifest, string backup,
        CancellationToken ct)
    {
        if (manifest.ExternalRoots.Count != 0 &&
            Directory.EnumerateFileSystemEntries(Path.Combine(backup, ExternalPayloadDirectory)).Count() !=
            manifest.ExternalRoots.Count)
        {
            throw new InvalidDataException("Unexpected external storage payloads.");
        }

        for (int i = 0; i < manifest.ExternalRoots.Count; i++)
        {
            await RequireStorageInventoryAsync(manifest.ExternalRoots[i], StoragePayload(backup, i), ct);
        }
    }

    private static Task CopyStorageAsync(DeploymentStorageRoot root, string source, string destination,
        CancellationToken ct) =>
        root.Entries.Count == 1 && root.Entries[0] is { Directory: false, Path: "." }
            ? CopyFileAsync(Path.GetDirectoryName(source)!, source, destination, root.Entries[0].Mode, ct)
            : CopyTreeAsync(source, destination, root.Entries, ct);

    private static async Task RestoreExternalAsync(DeploymentManifest manifest, string backup, string approval,
        CancellationToken ct)
    {
        string workspace = manifest.Workspace;
        using ExternalLeases leases = new(manifest, backup, restoring: true);
        bool workspaceExists = Directory.Exists(workspace);
        using FileStream? workspaceLease = workspaceExists
            ? WorkspaceDeploymentLease.Open(workspace, exclusive: true, restoring: true)
            : null;
        if (workspaceExists)
        {
            await VerifySnapshotAsync(workspace, manifest, ct);
        }
        else if (HasStorageEntry(workspace))
        {
            throw new InvalidOperationException("Restore requires a vacant deployment path.");
        }

        byte[] approved = Convert.FromHexString(approval);
        string[] paths = [workspace, .. manifest.ExternalRoots.Select(root => root.Path)];
        foreach (string path in paths)
        {
            await RequireMatchingCheckpointAsync(path, approved, ct);
        }

        foreach (DeploymentStorageRoot root in manifest.ExternalRoots)
        {
            if (HasStorageEntry(root.Path))
            {
                await RequireStorageInventoryAsync(root, root.Path, ct);
            }
        }

        // Every marker is durable before the first publication. Published roots
        // are recognized by their exact approved bytes on restart.
        foreach (string path in paths)
        {
            await WriteManifestAsync(DeploymentStorageLease.Checkpoint(path), approved, ct);
        }

        for (int i = 0; i < manifest.ExternalRoots.Count; i++)
        {
            DeploymentStorageRoot root = manifest.ExternalRoots[i];
            if (!HasStorageEntry(root.Path))
            {
                await RestoreExternalRootAsync(root, StoragePayload(backup, i), ct);
                await RecoveryFaults.HitAsync("deployment-restore-after-storage-publish",
                    i.ToString(CultureInfo.InvariantCulture), ct);
            }
        }

        if (!workspaceExists)
        {
            string stage = CreateStage(Path.GetDirectoryName(workspace)!);
            try
            {
                string payload = Path.Combine(stage, PayloadDirectory);
                await CopyTreeAsync(Path.Combine(backup, PayloadDirectory), payload, manifest.Entries, ct);
                await VerifySnapshotAsync(payload, manifest, ct);
                await RecoveryFaults.HitAsync("deployment-restore-before-publish", null, ct);
                DurableByteWriter.PublishNewDirectory(payload, workspace);
            }
            finally
            {
                Directory.Delete(stage, recursive: true);
            }
        }

        await RequireExternalInventoriesAsync(manifest, ct);
        await VerifySnapshotAsync(workspace, manifest, ct);
        using (DurableAcceptanceStore ledger = new(workspace, readOnly: true))
        {
            await ledger.VerifyDeploymentAsync(ct, manifest.Roots.History, externalSources: true);
        }

        await VerifyCompanionStoresAsync(manifest.Roots, ct);
        await RecoveryFaults.HitAsync("deployment-restore-before-activate", null, ct);

        foreach (string path in paths.Reverse())
        {
            ConfirmDirectoryPublication(Path.GetDirectoryName(path)!);
            File.Delete(DeploymentStorageLease.Checkpoint(path));
            ConfirmDirectoryPublication(Path.GetDirectoryName(path)!);
        }

        await RecoveryFaults.HitAsync("deployment-restore-after-publish", null, ct);
    }

    private static async Task RequireMatchingCheckpointAsync(string path, byte[] approval, CancellationToken ct)
    {
        string checkpoint = DeploymentStorageLease.Checkpoint(path);
        if (HasStorageEntry(checkpoint))
        {
            using FileStream file = OpenFile(Path.GetDirectoryName(checkpoint)!, checkpoint);
            byte[] actual = new byte[approval.Length];
            await file.ReadExactlyAsync(actual, ct);
            if (file.ReadByte() != -1 || !actual.AsSpan().SequenceEqual(approval))
            {
                throw new InvalidOperationException("An unrelated restoration is pending: " + path);
            }
        }
    }

    private static async Task RestoreExternalRootAsync(DeploymentStorageRoot root, string source, CancellationToken ct)
    {
        string stage = CreateStage(Path.GetDirectoryName(root.Path)!);
        try
        {
            string payload = Path.Combine(stage, "payload");
            await CopyStorageAsync(root, source, payload, ct);
            await RequireStorageInventoryAsync(root, payload, ct);
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(payload))
            {
                DurableByteWriter.PublishNewDirectory(payload, root.Path);
            }
            else
            {
                DurableByteWriter.PublishNewFile(payload, root.Path);
            }
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    private sealed class ExternalLeases : IDisposable
    {
        private readonly List<FileStream> held = [];

        internal ExternalLeases(DeploymentManifest manifest, string output, bool restoring = false,
            string[]? local = null)
        {
            if (manifest.ExternalRoots.Count == 0 && local is null)
            {
                return;
            }

            try
            {
                ValidateRootMapping(manifest, manifest.Roots, adoptionSnapshot: local is not null);
                string[] paths = restoring
                    ? [manifest.Workspace, .. manifest.ExternalRoots.Select(root => root.Path)]
                    : [.. manifest.ExternalRoots.Select(root => root.Path)];
                foreach (string root in paths.Concat(local ?? []).Distinct(WorkflowPlanner.PathComparer)
                             .Order(StringComparer.Ordinal))
                {
                    if (Within(root, output) || Within(output, root))
                    {
                        throw new InvalidOperationException("Deployment output overlaps an owned storage root: " +
                                                            root);
                    }

                    held.Add(DeploymentStorageLease.Open(root, exclusive: true, restoring));
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            foreach (FileStream lease in held.AsEnumerable().Reverse())
            {
                lease.Dispose();
            }
        }
    }
}