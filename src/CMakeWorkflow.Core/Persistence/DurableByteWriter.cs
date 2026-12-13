using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CMakeWorkflow.Core.Persistence;

// Atomically writes already-encoded bytes and durably commits the destination.
// Callers own directory creation, leases, serialization and recovery policy.
/// <summary>Atomically replaces encoded checkpoint bytes and confirms storage durability.</summary>
/// <remarks>
/// Caller owns serialization, directory creation, exclusive writer leases and recovery policy.
/// Uses a fixed .tmp sibling, so concurrent writers to one destination are invalid.
/// Success follows file flush, replacement and platform-specific durability sync. Failure after replacement
/// may leave new bytes visible without confirmed durability; callers must not dispatch based on mere file existence.
/// Interrupted temporary files are left for caller recovery/cleanup; the writer does not infer execution outcomes.
/// </remarks>
internal static class DurableByteWriter
{
    /// <summary>Persists bytes before returning dispatch-safe durability confirmation.</summary>
    /// <remarks>
    /// Cancellation is checked during write and before replacement. Once replacement begins, sync may complete
    /// without observing subsequent cancellation; a canceled outer operation does not prove the file remained unchanged.
    /// Optional callbacks are fault-injection barriers, not durability acknowledgements.
    /// </remarks>
    internal static async Task WriteAsync(string path, ReadOnlyMemory<byte> bytes,
        CancellationToken ct, Func<Task>? afterFlushed = null, Func<Task>? afterReplaced = null,
        Func<Task>? beforeDirectorySync = null)
    {
        path = Path.GetFullPath(path);
        string temporary = path + ".tmp";
        await using (FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(bytes, ct);
            ct.ThrowIfCancellationRequested();
            // Flush managed buffers, then synchronize the OS file buffers to storage.
            await stream.FlushAsync(ct);
            RandomAccess.FlushToDisk(stream.SafeFileHandle);

            if (OperatingSystem.IsMacOS())
            {
                FullSync(stream);
            }
        }

        if (afterFlushed is not null)
        {
            await afterFlushed();
        }

        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileExW(WindowsPath(temporary), WindowsPath(path), 0x1 | 0x8))
            {
                throw NativeError("Checkpoint replacement");
            }
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.Move(temporary, path, overwrite: true);
            if (afterReplaced is not null)
            {
                await afterReplaced();
            }

            if (beforeDirectorySync is not null)
            {
                await beforeDirectorySync();
            }

            for (string? parent = Path.GetDirectoryName(path);
                 parent is not null;
                 parent = Path.GetDirectoryName(parent))
            {
                SyncDirectory(parent);
            }

            if (OperatingSystem.IsMacOS())
            {
                using FileStream committed = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                FullSync(committed);
            }
        }
        else
        {
            throw new PlatformNotSupportedException(
                "Durable workflow checkpoints require Linux, macOS or Windows.");
        }
    }

    // The caller has flushed a verified file on the same filesystem and holds the store lease.
    internal static void PublishNewFile(string temporary, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileExW(WindowsPath(temporary), WindowsPath(destination), 0x8))
            {
                throw NativeError("Artifact publication");
            }
        }
        else
        {
            File.Move(temporary, destination);
            for (string? parent = Path.GetDirectoryName(destination);
                 parent is not null;
                 parent = Path.GetDirectoryName(parent))
            {
                SyncDirectory(parent);
            }

            if (OperatingSystem.IsMacOS())
            {
                using FileStream committed =
                    File.Open(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                FullSync(committed);
            }
        }
    }

    // Both paths are siblings on a local filesystem. The caller excludes other
    // publishers and flushes all staged files before committing the directory.
    internal static void PublishNewDirectory(string temporary, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileExW(WindowsPath(temporary), WindowsPath(destination), 0x8))
            {
                throw NativeError("Deployment directory publication");
            }

            return;
        }

        Directory.Move(temporary, destination);
        for (string? parent = Path.GetDirectoryName(destination);
             parent is not null;
             parent = Path.GetDirectoryName(parent))
        {
            SyncDirectory(parent);
        }
    }

    internal static void SyncDeploymentFile(FileStream stream)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!FlushFileBuffers(stream.SafeFileHandle))
            {
                throw NativeError("Sync deployment file");
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            FullSync(stream);
        }
        else
        {
            SyncDescriptor(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), "Sync deployment file");
        }
    }

    internal static void SyncDeploymentDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            SyncDirectory(path);
        }
    }

    private static string WindowsPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static IOException NativeError(string operation)
    {
        Win32Exception error = new(Marshal.GetLastPInvokeError());
        return new IOException(operation + " failed; checkpoint durability is unconfirmed: " + error.Message, error);
    }

    private static void SyncDirectory(string directory)
    {
        // O_RDONLY | O_DIRECTORY | O_CLOEXEC; never leak directory descriptors to workers.
        int fd = Open(directory, OperatingSystem.IsMacOS() ? 0x100000 | 0x1000000 : 0x10000 | 0x80000);
        if (fd < 0)
        {
            throw NativeError("Open checkpoint directory");
        }

        try
        {
            SyncDescriptor(fd, "Sync checkpoint directory");
        }
        finally
        {
            _ = Close(fd);
        }
    }

    private static void SyncDescriptor(int fd, string operation)
    {
        int result;
        do
        {
            result = Fsync(fd);
        } while (result != 0 && Marshal.GetLastPInvokeError() == 4); // EINTR

        if (result != 0)
        {
            throw NativeError(operation);
        }
    }

    private static void FullSync(FileStream stream)
    {
        int result;
        do
        {
            result = Fcntl(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), 51);
        } // F_FULLFSYNC
        while (result != 0 && Marshal.GetLastPInvokeError() == 4);

        if (result != 0)
        {
            throw NativeError("Full sync checkpoint");
        }
    }


    // Marshal the Unix path explicitly as UTF-8 without source-generated unsafe interop.
    // Preserve errno across the native-buffer release: NativeError reads it at the call site.
    private static int Open(string path, int flags)
    {
        nint utf8Path = Marshal.StringToCoTaskMemUTF8(path);
        int fd;
        int error;
        try
        {
            fd = OpenNative(utf8Path, flags);
            error = Marshal.GetLastPInvokeError();
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8Path);
        }

        Marshal.SetLastPInvokeError(error);
        return fd;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int OpenNative(nint utf8Path, int flags);


    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Fsync(int fd);

    [DllImport("libc", EntryPoint = "close")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Close(int fd);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Fcntl(int fd, int command);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool MoveFileExW(string source, string target, uint flags);
}