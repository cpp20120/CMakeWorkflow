namespace CMakeWorkflow.Core.Persistence;

// Sidecars live beside a root, so a lease survives publication of a previously vacant root.
internal static class DeploymentStorageLease
{
    internal const string LockSuffix = ".cmwf-storage.lock";
    internal const string RestoreSuffix = ".cmwf-restore";

    internal static string Checkpoint(string path) => Path.TrimEndingDirectorySeparator(path) + RestoreSuffix;

    internal static FileStream Open(string path, bool exclusive = false, bool restoring = false)
    {
        string lockPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + LockSuffix;
        if (new FileInfo(lockPath).LinkTarget is not null)
        {
            throw new InvalidDataException("Deployment lease is redirected: " + lockPath);
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        FileStream lease = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            exclusive ? FileShare.None : FileShare.ReadWrite);
        try
        {
            if (!restoring)
            {
                RequireAvailable(path);
            }

            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static void RequireAvailable(string path, ReadOnlySpan<byte> ownedCheckpoint = default)
    {
        string checkpoint = Checkpoint(Path.GetFullPath(path));
        try
        {
            _ = File.GetAttributes(checkpoint);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        if (!ownedCheckpoint.IsEmpty && CheckpointMatches(checkpoint, ownedCheckpoint))
        {
            return;
        }

        throw new InvalidOperationException("Deployment maintenance is pending: " + path);
    }

    internal static bool CheckpointMatches(string checkpoint, ReadOnlySpan<byte> expected)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(expected.Length, 1024);
        FileAttributes attributes = File.GetAttributes(checkpoint);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            new FileInfo(checkpoint).Length != expected.Length)
        {
            return false;
        }

        using FileStream stream = File.OpenRead(checkpoint);
        Span<byte> actual = stackalloc byte[expected.Length];
        stream.ReadExactly(actual);
        return stream.ReadByte() == -1 && actual.SequenceEqual(expected);
    }
}