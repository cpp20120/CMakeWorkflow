using System.Buffers;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

internal static class DotNetNativePacks
{
    private const int MaximumAssetsBytes = 32 * 1024 * 1024;
    private const int MaximumEntries = 8192;
    private const long MaximumArchiveBytes = 256L * 1024 * 1024;
    private const long MaximumExpandedBytes = 512L * 1024 * 1024;

    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    internal static async Task<DotNetNativeRestoreIdentity> VerifyAsync(DotNetExecutionSpec spec,
        WorkspaceReadPaths paths,
        string rid, CancellationToken cancellationToken)
    {
        string project = paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.Project));
        if (Path.GetExtension(project).ToUpperInvariant() is not (".CSPROJ" or ".FSPROJ" or ".VBPROJ"))
        {
            throw new InvalidDataException("Typed NativeAOT publishing requires a concrete .NET project.");
        }

        string packages = paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "dotnet-packages"));
        string assetsPath = Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json");
        byte[] assets = await ReadSmallAsync(paths, assetsPath, MaximumAssetsBytes, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(assets);
        JsonElement root = document.RootElement;
        JsonElement restore = root.GetProperty("project").GetProperty("restore");
        JsonProperty[] folders = [.. root.GetProperty("packageFolders").EnumerateObject().Take(2)];
        if (!SamePath(restore.GetProperty("projectPath").GetString(), project))
        {
            throw new InvalidDataException("The NativeAOT restore assets projectPath must bind the selected project.");
        }

        if (!SamePath(restore.GetProperty("packagesPath").GetString(), packages))
        {
            throw new InvalidDataException(
                "The NativeAOT restore assets packagesPath must bind the isolated Workspace package store.");
        }

        if (folders.Length != 1 || !SamePath(folders[0].Name, packages))
        {
            throw new InvalidDataException(
                "The NativeAOT restore assets packageFolders must contain only the isolated Workspace package store.");
        }

        JsonElement targets = root.GetProperty("targets");
        JsonProperty[] matching = [.. root.GetProperty("project").GetProperty("frameworks").EnumerateObject()
            .Where(item => (spec.Framework is null || item.NameEquals(spec.Framework) ||
                            (item.Value.TryGetProperty("targetAlias", out JsonElement alias) &&
                             alias.GetString() == spec.Framework)) &&
                           targets.TryGetProperty(item.Name + "/" + rid, out _)).Take(2)];
        if (matching.Length != 1)
        {
            throw new InvalidDataException(
                "Restore the NativeAOT project for the explicit framework and RuntimeIdentifier before publishing.");
        }

        JsonProperty framework = matching[0];
        JsonElement target = targets.GetProperty(framework.Name + "/" + rid);
        JsonElement libraries = root.GetProperty("libraries");
        string compiler = "Microsoft.DotNet.ILCompiler";
        string nativeCompiler = "runtime." + rid + ".Microsoft.DotNet.ILCompiler";
        string nativeRuntime = "Microsoft.NETCore.App.Runtime.NativeAOT." + rid;
        ImmutableArray<DotNetNativePackIdentity> packs =
        [
            await VerifyPackAsync(paths, packages, FromTarget(target, libraries, compiler), ["build", "tools"],
                cancellationToken),
            await VerifyPackAsync(paths, packages, FromTarget(target, libraries, nativeCompiler), ["native", "tools"],
                cancellationToken),
            await VerifyPackAsync(paths, packages, FromDownloads(framework.Value, nativeRuntime), ["data", "runtimes"],
                cancellationToken)
        ];
        return new(framework.Name, Convert.ToHexStringLower(SHA256.HashData(assets)), packs);
    }

    private static PackSelection FromTarget(JsonElement target, JsonElement libraries, string id)
    {
        string prefix = id + "/";
        JsonProperty[] matches = [.. target.EnumerateObject()
            .Where(item => item.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(2)];
        return matches.Length != 1 || !libraries.TryGetProperty(matches[0].Name, out JsonElement package) ||
            package.GetProperty("type").GetString() != "package" ||
            package.GetProperty("sha512").GetString() is not { } hash
            ? throw new InvalidDataException("The selected NativeAOT restore target is missing required pack " + id +
                                           ".")
            : new(id, RequireVersion(matches[0].Name[prefix.Length..]), hash);
    }

    private static PackSelection FromDownloads(JsonElement framework, string id)
    {
        if (!framework.TryGetProperty("downloadDependencies", out JsonElement downloads))
        {
            throw new InvalidDataException("The restore assets do not identify downloaded NativeAOT runtime packs.");
        }

        JsonElement[] matches = [.. downloads.EnumerateArray().Where(item => string.Equals(
            item.GetProperty("name").GetString(), id,
            StringComparison.OrdinalIgnoreCase)).Take(2)];
        string range = matches.Length == 1
            ? matches[0].GetProperty("version").GetString() ?? string.Empty
            : string.Empty;
        string[] versions = range.StartsWith('[') && range.EndsWith(']')
            ? range[1..^1].Split(',', StringSplitOptions.TrimEntries)
            : [];
        return versions.Length != 2 || versions[0] != versions[1]
            ? throw new InvalidDataException("The restore assets do not select an exact version of " + id + ".")
            : new(id, RequireVersion(versions[0]), null);
    }

    private static async Task<DotNetNativePackIdentity> VerifyPackAsync(WorkspaceReadPaths paths, string packages,
        PackSelection pack, string[] payloadDirectories, CancellationToken cancellationToken)
    {
#pragma warning disable CA1308 // NuGet global-packages uses lowercase IDs and versions, including on case-sensitive filesystems.
        string id = pack.Id.ToLowerInvariant();
        string version = pack.Version.ToLowerInvariant();
#pragma warning restore CA1308
        string folder = Path.Combine(packages, id, version);
        string archivePath = Path.Combine(folder, id + "." + version + ".nupkg");
        byte[] metadata =
            await ReadSmallAsync(paths, Path.Combine(folder, ".nupkg.metadata"), 16 * 1024, cancellationToken);
        using JsonDocument details = JsonDocument.Parse(metadata);
        string? contentHash = details.RootElement.GetProperty("contentHash").GetString();
        if (contentHash is null || (pack.AssetsContentHash is not null && contentHash != pack.AssetsContentHash))
        {
            throw new InvalidDataException(
                "The NuGet content hash disagrees with restore evidence for " + pack.Id + ".");
        }

        using FileStream archive = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, archivePath);
        if (archive.Length > MaximumArchiveBytes)
        {
            throw new InvalidDataException(
                "A NativeAOT prerequisite package exceeds the archive verification size limit.");
        }

        string archiveHash = Convert.ToBase64String(await SHA512.HashDataAsync(archive, cancellationToken));
        string expectedArchive = Encoding.ASCII
            .GetString(await ReadSmallAsync(paths, archivePath + ".sha512", 256, cancellationToken)).Trim();
        if (archiveHash != expectedArchive)
        {
            throw new InvalidDataException(
                "The NativeAOT package archive disagrees with its NuGet download digest for " + pack.Id + ".");
        }

        archive.Position = 0;
        using ZipArchive payload = new(archive, ZipArchiveMode.Read);
        if (payload.Entries.Count > MaximumEntries)
        {
            throw new InvalidDataException("A NativeAOT prerequisite package exceeds the entry limit.");
        }

        HashSet<string> expectedFiles = new(Paths);
        long expanded = 0;
        foreach (ZipArchiveEntry entry in payload.Entries.Where(item => item.Name.Length > 0 &&
                                                                        payloadDirectories.Any(directory =>
                                                                            item.FullName.StartsWith(directory + "/",
                                                                                StringComparison.Ordinal))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.FullName.Split('/').Any(piece =>
                    piece is "" or "." or ".." || piece.Contains('\\', StringComparison.Ordinal) ||
                    piece.Contains(':', StringComparison.Ordinal)) ||
                ((entry.ExternalAttributes >> 16) & 0xf000) is not (0 or 0x8000) ||
                entry.Length > MaximumExpandedBytes - expanded || !expectedFiles.Add(entry.FullName))
            {
                throw new InvalidDataException("Invalid or oversized NativeAOT package payload for " + pack.Id + ".");
            }

            expanded += entry.Length;
            await using Stream compressed = await entry.OpenAsync(cancellationToken);
#pragma warning disable CA2000 // The using declaration owns the stream throughout this iteration, including exceptional exits.
            using FileStream installed =
                OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, Path.Combine(folder, entry.FullName));
#pragma warning restore CA2000
            bool matches = false;
            if (installed.Length == entry.Length)
            {
                byte[] installedHash = await SHA256.HashDataAsync(installed, cancellationToken);
                byte[] entryHash = await HashEntryAsync(compressed, entry.Length, cancellationToken);
                matches = CryptographicOperations.FixedTimeEquals(installedHash, entryHash);
            }

            if (!matches)
            {
                throw new InvalidDataException("Expanded NativeAOT pack files differ from the restored archive for " +
                                               pack.Id + ".");
            }
        }

        if (expectedFiles.Count == 0)
        {
            throw new InvalidDataException("NativeAOT package has no expected execution payload for " + pack.Id + ".");
        }

        foreach (string directory in payloadDirectories)
        {
            string path = Path.Combine(folder, directory);
            if (Directory.Exists(path))
            {
                VerifyExpandedDirectory(folder, path, expectedFiles, 0, cancellationToken);
            }
        }

        return new(pack.Id, pack.Version, pack.AssetsContentHash, contentHash, archiveHash);
    }

    private static void VerifyExpandedDirectory(string folder, string directory, HashSet<string> expectedFiles,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth > 32 || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The expanded NativeAOT pack contains unexpected directory links or depth.");
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("The expanded NativeAOT pack cannot contain links.");
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                VerifyExpandedDirectory(folder, entry, expectedFiles, depth + 1, cancellationToken);
            }
            else if (!expectedFiles.Contains(Path.GetRelativePath(folder, entry)
                         .Replace(Path.DirectorySeparatorChar, '/')))
            {
                throw new InvalidDataException("The expanded NativeAOT pack contains files absent from its archive.");
            }
        }
    }

    private static async Task<byte[]> HashEntryAsync(Stream input, long expectedBytes,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += count;
                if (total > expectedBytes)
                {
                    throw new InvalidDataException("A NativeAOT pack entry exceeds its declared expansion size.");
                }

                hash.AppendData(buffer.AsSpan(0, count));
            }

            return total == expectedBytes
                ? hash.GetHashAndReset()
                : throw new InvalidDataException("A NativeAOT pack entry is truncated.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<byte[]> ReadSmallAsync(WorkspaceReadPaths paths, string path, int maximumBytes,
        CancellationToken cancellationToken)
    {
        using FileStream file = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, path);
        if (file.Length > maximumBytes)
        {
            throw new InvalidDataException("NativeAOT prerequisite metadata exceeds its size limit.");
        }

        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, cancellationToken);
        return file.ReadByte() == -1
            ? bytes
            : throw new InvalidDataException("NativeAOT prerequisite metadata changed while reading it.");
    }

    private static string RequireVersion(string version) => version.Length is > 0 and <= 128 &&
                                                            char.IsAsciiDigit(version[0]) &&
                                                            version.All(character =>
                                                                char.IsAsciiLetterOrDigit(character) ||
                                                                character is '.' or '-')
        ? version
        : throw new InvalidDataException("Invalid version in NativeAOT restore evidence.");

    private static bool SamePath(string? candidate, string expected) =>
        candidate is not null && Path.IsPathFullyQualified(candidate) &&
        Paths.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)), expected);

    private sealed record PackSelection(string Id, string Version, string? AssetsContentHash);
}

internal sealed record DotNetNativePackIdentity(
    string PackageId,
    string Version,
    string? AssetsContentHash,
    string NuGetContentHash,
    string ArchiveSha512);

internal sealed record DotNetNativeRestoreIdentity(
    string Framework,
    string AssetsSha256,
    ImmutableArray<DotNetNativePackIdentity> Packs);