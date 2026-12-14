using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.DotNet.Tooling;

public sealed record DotNetInstalledWorkload(string Id, string SdkFeatureBand, string RelativePath);

public sealed record DotNetWorkloadManifest(
    string Id,
    string SdkFeatureBand,
    string Version,
    string RelativePath,
    string Sha256);

public sealed record DotNetWorkloadSetFile(string SdkFeatureBand, string Version, string RelativePath, string Sha256);

public enum DotNetInstalledPackKind
{
    Other,
    Targeting,
    Runtime,
    Host
}

public sealed record DotNetInstalledPack(string Id, string Version, DotNetInstalledPackKind Kind, string RelativePath);

public sealed record DotNetSdkInventory(
    string LockSha256,
    string SdkVersion,
    ImmutableArray<DotNetInstalledWorkload> Workloads,
    ImmutableArray<DotNetWorkloadManifest> WorkloadManifests,
    ImmutableArray<DotNetWorkloadSetFile> WorkloadSetFiles,
    ImmutableArray<DotNetInstalledPack> Packs)
{
    /// <summary>Reads the filesystem inventory of an SDK already verified by the managed tool store.</summary>
    public static async Task<DotNetSdkInventory> ReadAsync(DotNetToolchainInstallation installation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(installation);
        cancellationToken.ThrowIfCancellationRequested();
        DirectoryInfo sdk = new(installation.SdkRoot);
        ManagedToolStore.CheckDirectoryPath(sdk.FullName);
        if (!sdk.Exists)
        {
            throw new DirectoryNotFoundException(sdk.FullName);
        }

        Scan scan = new(sdk, cancellationToken);
        ImmutableArray<DotNetInstalledWorkload>.Builder workloads =
            ImmutableArray.CreateBuilder<DotNetInstalledWorkload>();
        DirectoryInfo metadata = ChildDirectory(sdk, "metadata");
        foreach (DirectoryInfo band in scan.Entries(ChildDirectory(metadata, "workloads")).OfType<DirectoryInfo>())
        {
            foreach (FileInfo marker in scan.Entries(ChildDirectory(band, "InstalledWorkloads")).OfType<FileInfo>())
            {
                workloads.Add(new(marker.Name, band.Name, scan.RelativePath(marker)));
            }
        }

        ImmutableArray<DotNetWorkloadManifest>.Builder manifests =
            ImmutableArray.CreateBuilder<DotNetWorkloadManifest>();
        ImmutableArray<DotNetWorkloadSetFile>.Builder sets = ImmutableArray.CreateBuilder<DotNetWorkloadSetFile>();
        foreach (DirectoryInfo band in scan.Entries(ChildDirectory(sdk, "sdk-manifests")).OfType<DirectoryInfo>())
        {
            foreach (DirectoryInfo entry in scan.Entries(band).OfType<DirectoryInfo>())
            {
                if (entry.Name.Equals("workloadsets", StringComparison.OrdinalIgnoreCase))
                {
                    await scan.AddSetFilesAsync(sets, band.Name, entry);
                }
                else
                {
                    await scan.AddManifestAsync(manifests, band.Name, entry.Name, entry, null);
                    foreach (DirectoryInfo version in scan.Entries(entry).OfType<DirectoryInfo>())
                    {
                        await scan.AddManifestAsync(manifests, band.Name, entry.Name, version, version.Name);
                    }
                }
            }
        }

        ImmutableArray<DotNetInstalledPack>.Builder packs = ImmutableArray.CreateBuilder<DotNetInstalledPack>();
        foreach (DirectoryInfo pack in scan.Entries(ChildDirectory(sdk, "packs")).OfType<DirectoryInfo>())
        {
            foreach (DirectoryInfo version in scan.Entries(pack).OfType<DirectoryInfo>())
            {
                DirectoryInfo data = ChildDirectory(version, "data");
                DotNetInstalledPackKind kind = FindFile(data, "FrameworkList.xml") is not null
                    ? DotNetInstalledPackKind.Targeting
                    : FindFile(data, "RuntimeList.xml") is not null
                        ? DotNetInstalledPackKind.Runtime
                        : pack.Name.StartsWith("Microsoft.NETCore.App.Host.", StringComparison.OrdinalIgnoreCase)
                            ? DotNetInstalledPackKind.Host
                            : DotNetInstalledPackKind.Other;
                packs.Add(new(pack.Name, version.Name, kind, scan.RelativePath(version)));
            }
        }

        return new(installation.LockSha256, installation.SdkVersion, workloads.ToImmutable(), manifests.ToImmutable(),
            sets.ToImmutable(), packs.ToImmutable());
    }

    private static DirectoryInfo ChildDirectory(DirectoryInfo parent, string name)
    {
        DirectoryInfo directory = new(Path.Combine(parent.FullName, name));
        ManagedToolStore.RejectLink(directory);
        return directory;
    }

    private static FileInfo? FindFile(DirectoryInfo parent, string name)
    {
        FileInfo file = new(Path.Combine(parent.FullName, name));
        ManagedToolStore.RejectLink(file);
        return file.Exists ? file : null;
    }

    private sealed class Scan(DirectoryInfo sdk, CancellationToken cancellationToken)
    {
        private const int MaxEntries = 8192;
        private const int MaxMetadataFileBytes = 4 * 1024 * 1024;
        private const int MaxTotalMetadataBytes = 32 * 1024 * 1024;
        private int entryCount;
        private long metadataBytes;

        internal IEnumerable<FileSystemInfo> Entries(DirectoryInfo directory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!directory.Exists)
            {
                return [];
            }

            List<FileSystemInfo> entries = [];
            foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++entryCount > MaxEntries)
                {
                    throw new InvalidDataException("Managed .NET SDK inventory exceeded its entry limit.");
                }

                ManagedToolStore.RejectLink(entry);
                entries.Add(entry);
            }

            return entries.OrderBy(item => item.Name, StringComparer.Ordinal);
        }

        internal string RelativePath(FileSystemInfo entry) =>
            Path.GetRelativePath(sdk.FullName, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');

        internal async Task AddManifestAsync(ImmutableArray<DotNetWorkloadManifest>.Builder manifests,
            string band, string id, DirectoryInfo directory, string? version)
        {
            if (FindFile(directory, "WorkloadManifest.json") is not { } file)
            {
                return;
            }

            byte[] bytes = await ReadMetadataAsync(file);
            if (version is null)
            {
                using JsonDocument document = JsonDocument.Parse(bytes, new()
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                version = document.RootElement.ValueKind == JsonValueKind.Object &&
                          document.RootElement.TryGetProperty("version", out JsonElement value) &&
                          value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
                if (string.IsNullOrEmpty(version))
                {
                    throw new InvalidDataException("Unversioned SDK manifest is missing its version: " +
                                                   RelativePath(file));
                }
            }

            manifests.Add(new(id, band, version, RelativePath(file), Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }

        internal async Task AddSetFilesAsync(ImmutableArray<DotNetWorkloadSetFile>.Builder sets, string band,
            DirectoryInfo directory)
        {
            foreach (DirectoryInfo version in Entries(directory).OfType<DirectoryInfo>())
            {
                foreach (FileInfo file in Entries(version).OfType<FileInfo>()
                             .Where(file => file.Name.EndsWith(".workloadset.json", StringComparison.Ordinal)))
                {
                    byte[] bytes = await ReadMetadataAsync(file);
                    sets.Add(new(band, version.Name, RelativePath(file),
                        Convert.ToHexStringLower(SHA256.HashData(bytes))));
                }
            }
        }

        private async Task<byte[]> ReadMetadataAsync(FileInfo file)
        {
            await using FileStream stream = file.OpenRead();
            long length = stream.Length;
            if (length > MaxMetadataFileBytes || (metadataBytes += length) > MaxTotalMetadataBytes)
            {
                throw new InvalidDataException("Managed .NET SDK inventory exceeded its metadata size limit.");
            }

            byte[] bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            return stream.ReadByte() == -1
                ? bytes
                : throw new InvalidDataException("Managed .NET SDK metadata changed during inspection: " +
                                                 RelativePath(file));
        }
    }
}