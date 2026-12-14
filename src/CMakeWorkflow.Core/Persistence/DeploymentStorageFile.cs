using System.Runtime.InteropServices;

namespace CMakeWorkflow.Core.Persistence;

internal static class DeploymentStorageFile
{
    internal static void RequireRegular(string path)
    {
        FileAttributes type = File.GetAttributes(path);
        if ((type & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            !IsRegular(path))
        {
            throw new InvalidDataException("Storage entry is redirected, special or unavailable: " + path);
        }
    }

    private static bool IsRegular(string path)
    {
        const int fileType = 0xf000;
        const int regular = 0x8000;
        if (OperatingSystem.IsLinux())
        {
            // Linux's fixed-size statx uses AT_SYMLINK_NOFOLLOW and the STATX_TYPE field.
            return LinuxStat(-100, path, 0x100, 1, out LinuxFileInfo status) == 0 &&
                   (status.Mask & 1) != 0 && (status.Mode & fileType) == regular;
        }

        if (OperatingSystem.IsMacOS())
        {
            // Darwin arm64 uses the 64-bit inode layout for the plain lstat symbol.
            int result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? DarwinStat(path, out DarwinFileInfo status)
                : DarwinStat64(path, out status);
            return result == 0 && (status.Mode & fileType) == regular;
        }

        return OperatingSystem.IsWindows();
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileInfo
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(28)] internal ushort Mode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinFileInfo
    {
        [FieldOffset(4)] internal ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx", BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int LinuxStat(int directory, [MarshalAs(UnmanagedType.LPStr)] string path, int flags,
        uint mask, out LinuxFileInfo status);

    [DllImport("libc", EntryPoint = "lstat", BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int DarwinStat([MarshalAs(UnmanagedType.LPStr)] string path, out DarwinFileInfo status);

    [DllImport("libc", EntryPoint = "lstat$INODE64", BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int DarwinStat64([MarshalAs(UnmanagedType.LPStr)] string path, out DarwinFileInfo status);
}