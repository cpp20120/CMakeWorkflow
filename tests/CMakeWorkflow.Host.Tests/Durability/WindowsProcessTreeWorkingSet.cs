using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace CMakeWorkflow.Host.Tests.Durability;

[SupportedOSPlatform("windows")]
internal static partial class WindowsProcessTreeWorkingSet
{
    internal static (long Rss, bool ObservedChildren) Sample(int rootPid, DateTime rootStart)
    {
        const uint snapProcess = 0x00000002;
        const int noMoreFiles = 18;
        using SnapshotHandle snapshot = CreateToolhelp32Snapshot(snapProcess, 0);
        if (snapshot.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        Dictionary<int, List<int>> children = [];
        ProcessEntry entry = new() { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        for (int present = Process32First(snapshot, ref entry);
             present != 0;
             present = Process32Next(snapshot, ref entry))
        {
            int parent = checked((int)entry.ParentProcessId);
            if (!children.TryGetValue(parent, out List<int>? list))
            {
                list = [];
                children.Add(parent, list);
            }

            list.Add(checked((int)entry.ProcessId));
        }

        int lastError = Marshal.GetLastPInvokeError();
        if (lastError != noMoreFiles)
        {
            throw new Win32Exception(lastError);
        }

        Queue<int> pending = new();
        HashSet<int> visited = [];
        pending.Enqueue(rootPid);
        long total = 0;
        bool observedChildren = false;
        while (pending.TryDequeue(out int pid))
        {
            if (!visited.Add(pid))
            {
                continue;
            }

            try
            {
                using Process process = Process.GetProcessById(pid);
                if (process.StartTime.ToUniversalTime() >= rootStart)
                {
                    total = checked(total + process.WorkingSet64);
                    observedChildren |= pid != rootPid;
                    if (children.TryGetValue(pid, out List<int>? descendants))
                    {
                        foreach (int child in descendants)
                        {
                            pending.Enqueue(child);
                        }
                    }
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // A short-lived process can exit between the snapshot and the query.
            }
        }

        return (total, observedChildren);
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessEntry
    {
        internal uint Size;
        internal uint Usage;
        internal uint ProcessId;
        internal nuint DefaultHeapId;
        internal uint ModuleId;
        internal uint Threads;
        internal uint ParentProcessId;
        internal int BasePriority;
        internal uint Flags;
        internal fixed ushort ImageName[260];
    }

    private sealed class SnapshotHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle) != 0;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SnapshotHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int Process32First(SnapshotHandle snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int Process32Next(SnapshotHandle snapshot, ref ProcessEntry entry);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CloseHandle(nint handle);
}