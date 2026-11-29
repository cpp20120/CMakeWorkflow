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

    internal static void RequireAvailable(string path)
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
        throw new InvalidOperationException("Deployment restore is pending: " + path);
    }
}
