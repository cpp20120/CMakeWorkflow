using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Ecosystems;

/// <summary>Local discovery scope supplied by a trusted caller after resolving Workspace authority.</summary>
public sealed class EcosystemWorkspace
{
    private const int MaximumEntries = 100_000;
    private const int MaximumDepth = 32;

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", "node_modules", ".npm", ".pnpm", ".pnpm-store", ".yarn",
        ".cache", ".turbo", ".next", ".nuxt", ".svelte-kit", ".cmakeworkflow", ".dotnet", ".nuget",
        ".vs", "TestResults", "coverage", "dist", "build", "artifacts", "out", "obj", "bin", "CMakeFiles"
    };

    private readonly WorkspaceReadPaths paths;

    public EcosystemWorkspace(Guid id, string root)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Workspace identity must be nonempty.", nameof(id));
        }

        Id = id;
        paths = new(Path.GetFullPath(root));
        if (!Directory.Exists(Root))
        {
            throw new DirectoryNotFoundException(Root);
        }
    }

    public Guid Id { get; }
    public string Root => paths.WorkspaceDirectory;

    public string Relative(string path) => Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');

    public string RequirePath(string path)
    {
        string full = Path.GetFullPath(path, Root);
        string relative = Path.GetRelativePath(Root, full);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Path escapes Workspace: " + path);
        }

        string current = Root;
        foreach (string segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsLink(current))
            {
                throw new InvalidDataException("Workspace discovery excludes filesystem links: " + Relative(current));
            }
        }

        return full;
    }

    public bool HasFile(string path)
    {
        try
        {
            return File.Exists(RequirePath(path));
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    public async Task<byte[]> ReadAsync(string path, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        await using FileStream stream = OpenMetadata(path);
        long length = stream.Length;
        if (length > maximumBytes)
        {
            throw new InvalidDataException("Workspace metadata exceeds its size limit: " + Relative(path));
        }

        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        byte[] extra = new byte[1];
        return await stream.ReadAsync(extra, cancellationToken) == 0
            ? bytes
            : throw new InvalidDataException("Workspace metadata changed during inspection: " + Relative(path));
    }

    /// <summary>Copies a bounded Workspace file through the same no-follow descriptor resolver as metadata reads.</summary>
    public async Task CopyMetadataAsync(string path, Stream destination, long maximumBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        await using FileStream source = OpenMetadata(path);
        long length = source.Length;
        if (length > maximumBytes)
        {
            throw new InvalidDataException("Workspace metadata exceeds its size limit: " + Relative(path));
        }

        long stamp = File.GetLastWriteTimeUtc(source.SafeFileHandle).Ticks;
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int count = Math.Min(buffer.Length, (int)Math.Min(int.MaxValue, remaining));
            await source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken);
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            remaining -= count;
        }

        if (source.Length != length || File.GetLastWriteTimeUtc(source.SafeFileHandle).Ticks != stamp)
        {
            throw new InvalidDataException("Workspace metadata changed during inspection: " + Relative(path));
        }
    }

    public IEnumerable<string> Directories(ICollection<EcosystemDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        Stack<(string Path, int Depth)> pending = new();
        pending.Push((Root, 0));
        int count = 0;
        while (pending.TryPop(out (string Path, int Depth) current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = RequirePath(current.Path);
            yield return current.Path;
            List<string> children = [];
            foreach (string entry in Directory.EnumerateFileSystemEntries(current.Path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > MaximumEntries)
                {
                    throw new InvalidDataException("Workspace discovery exceeded the entry limit.");
                }

                if (ExcludedDirectories.Contains(Path.GetFileName(entry)))
                {
                    continue;
                }

                if (IsLink(entry))
                {
                    diagnostics.Add(new("filesystem-link", Relative(entry), "Filesystem link excluded from discovery.",
                        false));
                }
                else if (Directory.Exists(entry) && !File.Exists(Path.Combine(entry, "CMakeCache.txt")))
                {
                    if (current.Depth == MaximumDepth)
                    {
                        throw new InvalidDataException("Workspace discovery exceeded the directory depth limit.");
                    }

                    children.Add(entry);
                }
            }

            foreach (string child in children.OrderDescending(StringComparer.Ordinal))
            {
                pending.Push((child, current.Depth + 1));
            }
        }
    }

    private FileStream OpenMetadata(string path)
    {
        try
        {
            return OperationArtifactFile.OpenRead(Root, RequirePath(path));
        }
        catch (ApplicationRefusal error)
        {
            throw new InvalidDataException("Unsafe Workspace metadata path: " + Relative(path), error);
        }
    }

    private static bool IsLink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}