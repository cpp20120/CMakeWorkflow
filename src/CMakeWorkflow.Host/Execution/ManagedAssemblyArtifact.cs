using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Sources;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Publishes and materializes an executable managed assembly with its complete runtime output tree.</summary>
internal static class ManagedAssemblyArtifact
{
    private const string FormatMarker = "cmakeworkflow-managed-assembly-v1";
    private const string ArchiveFiles = "files/";
    private const int MaximumEntries = 8192;
    private const int BufferSize = 65536;
    private const long MaximumArchiveBytes = 256L * 1024 * 1024;
    private const long MaximumContentBytes = 240L * 1024 * 1024;
    private static readonly DateTimeOffset ArchiveTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static string StagingDirectory(string runInput) => Path.Combine(runInput, ".cmwf-managed-assembly");

    internal static async Task<(string Sha256, long Length)> PublishAsync(WorkspaceReadPaths paths,
        string assembly, string snapshot, CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(assembly)!;
        string assemblyName = Path.GetFileName(assembly);
        SortedDictionary<string, string> files = CollectFiles(directory, cancellationToken);
        RequireRuntimeFiles(assemblyName, files.Keys);

        bool created = false;
        try
        {
            await using FileStream output = new(snapshot, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                BufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough);
            created = true;
            using (ZipArchive archive = new(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                archive.CreateEntry(FormatMarker, CompressionLevel.NoCompression).LastWriteTime = ArchiveTimestamp;
                long total = 0;
                foreach ((string relative, string source) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
#pragma warning disable CA2000 // This using declaration owns the stream; PEReader uses LeaveOpen.
                    using FileStream input = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, source);
#pragma warning restore CA2000
                    long length = input.Length;
                    if (length > MaximumContentBytes - total)
                    {
                        throw new InvalidDataException("Managed artifact runtime files exceed their total size limit.");
                    }

                    total += length;
                    if (relative == assemblyName)
                    {
                        VerifyManagedEntryPoint(input);
                    }

                    DateTime stamp = File.GetLastWriteTimeUtc(input.SafeFileHandle);
                    ZipArchiveEntry entry =
                        archive.CreateEntry(ArchiveFiles + relative, CompressionLevel.NoCompression);
                    entry.LastWriteTime = ArchiveTimestamp;
                    entry.ExternalAttributes = OperatingSystem.IsWindows()
                        ? 0
                        : (int)(File.GetUnixFileMode(input.SafeFileHandle) & UnixFileMode.UserExecute) << 16;

                    await using Stream compressed = await entry.OpenAsync(cancellationToken);
                    await CopyExactlyAsync(input, compressed, length, cancellationToken);
                    if (input.Length != length || File.GetLastWriteTimeUtc(input.SafeFileHandle) != stamp)
                    {
                        throw new InvalidDataException(
                            "A managed artifact runtime file changed while being published: " + relative);
                    }
                }
            }

            if (output.Length > MaximumArchiveBytes)
            {
                throw new InvalidDataException("Managed artifact bundle exceeds its archive size limit.");
            }

            await output.FlushAsync(cancellationToken);
            output.Position = 0;
            return (Convert.ToHexStringLower(await SHA256.HashDataAsync(output, cancellationToken)), output.Length);
        }
        catch when (created)
        {
            TryDeleteFile(snapshot);
            throw;
        }
    }

    internal static async Task<string> MaterializeAsync(WorkspaceReadPaths paths, string snapshot,
        ProcessArtifactEvidence evidence,
        string assemblyName, string destination, CancellationToken cancellationToken)
    {
        if (Path.Exists(destination))
        {
            throw new InvalidDataException("Managed artifact staging directory already exists.");
        }

        _ = OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(destination)
            : Directory.CreateDirectory(destination,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            string stagingArchive = Path.Combine(destination, "bundle");
            string stagingFiles = Directory.CreateDirectory(Path.Combine(destination, "files")).FullName;
            using FileStream source = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, snapshot);
            if (source.Length != evidence.Length || source.Length > MaximumArchiveBytes)
            {
                throw new InvalidDataException("Managed assembly dependency size changed after publication.");
            }

            await using (FileStream copy = new(stagingArchive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                             BufferSize, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
            {
                await CopyExactlyAsync(source, copy, evidence.Length, cancellationToken);
                copy.Position = 0;
                byte[] digest = await SHA256.HashDataAsync(copy, cancellationToken);
                if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(evidence.Sha256)))
                {
                    throw new InvalidDataException("Managed assembly dependency digest changed after publication.");
                }

                copy.Position = 0;
                using ZipArchive archive = new(copy, ZipArchiveMode.Read, leaveOpen: true);
                await ExtractAsync(archive, paths, stagingFiles, assemblyName, cancellationToken);
            }

            return Path.Combine(stagingFiles, assemblyName);
        }
        catch
        {
            TryDeleteDirectory(destination);
            throw;
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static SortedDictionary<string, string> CollectFiles(string root, CancellationToken cancellationToken)
    {
        SortedDictionary<string, string> files = new(StringComparer.Ordinal);
        HashSet<string> identities = new(StringComparer.OrdinalIgnoreCase);
        Stack<DirectoryInfo> pending = new();
        pending.Push(new(root));
        while (pending.TryPop(out DirectoryInfo? directory))
        {
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidDataException("Managed artifact runtime directories cannot contain links.");
            }

            foreach (FileSystemInfo item in directory.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = Path.GetRelativePath(root, item.FullName).Replace(Path.DirectorySeparatorChar, '/');
                SourcePathPolicy.Validate(path);
                if (path.Length > 1024 || item.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    !identities.Add(path) || identities.Count > MaximumEntries)
                {
                    throw new InvalidDataException(
                        "Managed artifact runtime tree contains an unsafe entry or exceeds its entry limit.");
                }

                if (item is DirectoryInfo descendant)
                {
                    pending.Push(descendant);
                }
                else
                {
                    files.Add(path, item.FullName);
                }
            }
        }

        return files;
    }

    private static async Task ExtractAsync(ZipArchive archive, WorkspaceReadPaths paths, string destination,
        string assemblyName, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count is < 4 or > MaximumEntries + 1 ||
            archive.Entries.Count(entry => entry.FullName == FormatMarker) != 1 ||
            archive.GetEntry(FormatMarker) is not { Length: 0 })
        {
            throw new InvalidDataException("Unsupported managed assembly artifact format.");
        }

        long total = 0;
        HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = entry.FullName;
            if (name == FormatMarker)
            {
                continue;
            }

            if (!name.StartsWith(ArchiveFiles, StringComparison.Ordinal) || name.Length > ArchiveFiles.Length + 1024 ||
                entry.Length > MaximumContentBytes - total || entry.Length != entry.CompressedLength ||
                ((entry.ExternalAttributes >> 16) & 0xF000) != 0)
            {
                throw new InvalidDataException("Managed artifact contains an unsupported archive entry.");
            }

            string path = name[ArchiveFiles.Length..];
            SourcePathPolicy.Validate(path);
            if (!files.Add(path))
            {
                throw new InvalidDataException("Managed artifact contains a duplicate path.");
            }

            total += entry.Length;
            string file = paths.Require(Path.Combine(destination, path));
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await using Stream content = await entry.OpenAsync(cancellationToken);
            await using FileStream output = new(file, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                BufferSize, FileOptions.Asynchronous);
            await CopyExactlyAsync(content, output, entry.Length, cancellationToken);
            if (!OperatingSystem.IsWindows() && ((entry.ExternalAttributes >> 16) & (int)UnixFileMode.UserExecute) != 0)
            {
                File.SetUnixFileMode(output.SafeFileHandle,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        RequireRuntimeFiles(assemblyName, files);
    }

    private static void RequireRuntimeFiles(string assembly, IEnumerable<string> files)
    {
        string stem = Path.GetFileNameWithoutExtension(assembly);
        HashSet<string> names = new(files, StringComparer.Ordinal);
        if (!names.Contains(assembly) ||
            !names.Contains(stem + ".deps.json") ||
            !names.Contains(stem + ".runtimeconfig.json"))
        {
            throw new InvalidDataException(
                "Managed artifact requires its assembly, dependency manifest and runtime configuration.");
        }
    }

    private static void VerifyManagedEntryPoint(FileStream input)
    {
        using PEReader image = new(input, PEStreamOptions.LeaveOpen);
        if (!image.HasMetadata || !image.GetMetadataReader().IsAssembly ||
            image.PEHeaders.CorHeader is not { EntryPointTokenOrRelativeVirtualAddress: not 0 })
        {
            throw new InvalidDataException("Managed assembly artifact does not contain a CLR application entry point.");
        }

        input.Position = 0;
    }

    private static async Task CopyExactlyAsync(Stream input, Stream output, long length,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[BufferSize];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (read > length)
            {
                throw new InvalidDataException("Managed artifact file exceeded its declared size.");
            }

            length -= read;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        if (length != 0)
        {
            throw new InvalidDataException("Managed artifact file ended before its declared size.");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}