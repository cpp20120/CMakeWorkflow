using System.Security.Cryptography;

#if EXPERIMENT_SDK
namespace CMakeWorkflow.Client.Experiments;
#else
namespace CMakeWorkflow.Sources;
#endif

#if EXPERIMENT_SDK
internal
#else
public
#endif
    static class DotNetSourceTree
{
    private const int MaximumEntries = 32768;
    private const int MaximumDepth = 64;
    private const long MaximumBytes = 16L * 1024 * 1024 * 1024;

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".cmakeworkflow", "bin", "obj", "node_modules"
    };

    /// <summary>Computes a canonical source manifest identity for a bounded directory tree.</summary>
    /// <remarks>The Host supplies a workspace-confined file opener. Directory membership and file content are
    /// observed during capture. Generated directories and repository administration directories are excluded.</remarks>
    public static async Task<string> ComputeAsync(string workspace, string directory,
        Func<string, FileStream> openRead, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(openRead);
        SourcePathPolicy.Validate(directory);
        string root = Path.GetFullPath(workspace);
        string current = root;
        foreach (string segment in directory.Split('/'))
        {
            if (ExcludedDirectories.Contains(segment))
            {
                throw new InvalidDataException("A .NET source tree cannot select an excluded directory.");
            }

            current = Path.Combine(current, segment);
            RequirePlainEntry(new DirectoryInfo(current));
        }

        int visited = 0;
        Stack<(DirectoryInfo Directory, int Depth)> pending = new();
        pending.Push((new DirectoryInfo(current), 1));
        List<(string Relative, string Full)> files = [];
        HashSet<string> identities =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        while (pending.TryPop(out (DirectoryInfo Directory, int Depth) folder))
        {
            RequirePlainEntry(folder.Directory);
            foreach (FileSystemInfo entry in folder.Directory.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++visited > MaximumEntries || folder.Depth > MaximumDepth)
                {
                    throw new InvalidDataException("A .NET source tree exceeds its entry or directory depth limit.");
                }

                if (entry is DirectoryInfo subdirectory && ExcludedDirectories.Contains(entry.Name))
                {
                    continue;
                }

                RequirePlainEntry(entry);
                if (entry is DirectoryInfo descendant)
                {
                    pending.Push((descendant, folder.Depth + 1));
                    continue;
                }

                string path = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                SourcePathPolicy.Validate(path);
                if (!identities.Add(path))
                {
                    throw new InvalidDataException("A .NET source tree contains duplicate file identities.");
                }

                files.Add((path, entry.FullName));
            }
        }

        long total = 0;
        List<SnapshotFile> fingerprints = new(files.Count);
        foreach ((string relative, string full) in files.OrderBy(file => file.Relative, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream stream = openRead(full);
            long length = stream.Length;
            if (length > MaximumBytes - total)
            {
                throw new InvalidDataException("A .NET source tree exceeds its total content limit.");
            }

            total += length;
            DateTime stamp = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (stream.Position != length || stream.Length != length ||
                File.GetLastWriteTimeUtc(stream.SafeFileHandle) != stamp)
            {
                throw new InvalidDataException("A .NET source tree file changed while being fingerprinted: " +
                                               relative);
            }

            fingerprints.Add(new(relative, hash, length));
        }

        return SnapshotIdentity.GetId(fingerprints);
    }

    private static void RequirePlainEntry(FileSystemInfo entry)
    {
        if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("A .NET source tree cannot follow filesystem links: " + entry.FullName);
        }

        if (!entry.Exists)
        {
            throw new IOException("A .NET source tree entry is missing: " + entry.FullName);
        }
    }
}