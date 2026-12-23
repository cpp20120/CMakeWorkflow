using System.Runtime.InteropServices;

namespace CMakeWorkflow.Core.Persistence;

// Native libc open/openat flags, not the portable flags used by System.Native.
// Linux ARM and ARM64 use the ARM UAPI layout for O_DIRECTORY and O_NOFOLLOW;
// the asm-generic values would instead request O_DIRECT and O_LARGEFILE there.
internal static class UnixOpenFlags
{
    private static bool UsesArmLinuxLayout => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;

    internal static int Directory => OperatingSystem.IsMacOS() ? 0x100000 : UsesArmLinuxLayout ? 0x4000 : 0x10000;
    internal static int NoFollow => OperatingSystem.IsMacOS() ? 0x100 : UsesArmLinuxLayout ? 0x8000 : 0x20000;
    internal static int CloseOnExec => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    internal static int NonBlocking => OperatingSystem.IsMacOS() ? 0x4 : 0x800;
}
