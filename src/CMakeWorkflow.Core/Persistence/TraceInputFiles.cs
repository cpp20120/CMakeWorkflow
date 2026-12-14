using System.Security.Cryptography;
using System.Text;

namespace CMakeWorkflow.Core.Persistence;

internal static class TraceInputFiles
{
    internal static async Task<string> HashAsync(string path, Action<string>? guard, CancellationToken ct)
    {
        guard?.Invoke(path);
        if (!IsDirectory(path))
        {
            return await CommandExecution.Sha256Async(path, ct);
        }

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in Enumerate(path, guard, ct).Order(StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(path, file).Replace('\\', '/');
            hash.AppendData(
                Encoding.UTF8.GetBytes(relative + "\0" + await CommandExecution.Sha256Async(file, ct) + "\n"));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static bool IsDirectory(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"Linked trace input is unavailable: {path}");
        }

        bool directory = (attributes & FileAttributes.Directory) != 0;
        if (!directory)
        {
            DeploymentStorageFile.RequireRegular(path);
        }

        return directory;
    }

    internal static IEnumerable<string> Enumerate(string folder, Action<string>? guard, CancellationToken ct)
    {
        Stack<string> directories = new();
        directories.Push(folder);
        while (directories.TryPop(out string? current))
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(current))
            {
                ct.ThrowIfCancellationRequested();
                guard?.Invoke(path);
                if (IsDirectory(path))
                {
                    directories.Push(path);
                }
                else
                {
                    yield return path;
                }
            }
        }
    }
}