using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;

namespace CMakeWorkflow.Performance;

internal sealed record ResourceSample(
    long? ResidentBytes, long? PeakWorkingSetBytes, double? UserCpuMs, double? KernelCpuMs,
    double? TotalCpuMs, int? Threads, int? OpenFileDescriptors, int? Handles,
    long? VoluntaryContextSwitches, long? InvoluntaryContextSwitches, long? StorageReadBytes,
    long? StorageWriteBytes, int? VisibleDescendants = null, long? VisibleTreeResidentBytes = null,
    long? ReadSyscallBytes = null, long? WriteSyscallBytes = null)
{
    internal static ResourceSample Read(Process process, bool sampleTree = false)
    {
        process.Refresh();
        string root = "/proc/" + process.Id.ToString(CultureInfo.InvariantCulture);
        int? handles = OperatingSystem.IsWindows() ? Try(() => process.HandleCount) : null;
        int? fds = OperatingSystem.IsLinux() ? Try(() => Directory.GetFileSystemEntries(root + "/fd").Length) : null;
        Dictionary<string, long> status = OperatingSystem.IsLinux() ? ReadCounters(root + "/status") : [];
        Dictionary<string, long> io = OperatingSystem.IsLinux() ? ReadCounters(root + "/io") : [];
        (int? Descendants, long? Rss) = sampleTree && OperatingSystem.IsLinux()
            ? ReadVisibleTree(process.Id) : (null, null);
        return new(Try(() => process.WorkingSet64), Try(() => process.PeakWorkingSet64),
            Try(() => process.UserProcessorTime.TotalMilliseconds), Try(() => process.PrivilegedProcessorTime.TotalMilliseconds),
            Try(() => process.TotalProcessorTime.TotalMilliseconds), Try(() => process.Threads.Count), fds, handles,
            Value(status, "voluntary_ctxt_switches"), Value(status, "nonvoluntary_ctxt_switches"),
            Value(io, "read_bytes"), Value(io, "write_bytes"), Descendants, Rss, Value(io, "rchar"), Value(io, "wchar"));
    }

    private static (int?, long?) ReadVisibleTree(int root)
    {
        long sum = 0;
        HashSet<int> observed = [];
        Queue<(int Pid, int? Parent)> queue = new();
        queue.Enqueue((root, null));
        while (queue.TryDequeue(out (int Pid, int? Parent) entry))
        {
            if (observed.Count >= 4096)
            {
                return (null, null);
            }

            if (observed.Contains(entry.Pid))
            {
                continue;
            }

            string directory = "/proc/" + entry.Pid.ToString(CultureInfo.InvariantCulture);
            Dictionary<string, long> status = ReadCounters(directory + "/status");
            if (!status.TryGetValue("VmRSS", out long rss) ||
                (entry.Parent.HasValue && Value(status, "PPid") != entry.Parent))
            {
                continue;
            }

            _ = observed.Add(entry.Pid);
            sum += rss * 1024;
            try
            {
                foreach (string task in Directory.EnumerateDirectories(directory + "/task"))
                {
                    try
                    {
                        foreach (string child in File.ReadAllText(Path.Combine(task, "children"))
                            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (int.TryParse(child, CultureInfo.InvariantCulture, out int pid))
                            {
                                queue.Enqueue((pid, entry.Pid));
                            }
                        }
                    }
                    catch (IOException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { return (null, null); }
        }

        return observed.Count == 0 ? (null, null) : (observed.Count - 1, sum);
    }

    private static T? Try<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException
            or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    private static long? Value(Dictionary<string, long> values, string name) =>
        values.TryGetValue(name, out long value) ? value : null;

    internal static Dictionary<string, long> ReadCounters(string path)
    {
        Dictionary<string, long> parsed = new(StringComparer.Ordinal);
        try
        {
            foreach (string line in File.ReadLines(path))
            {
                int colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon < 0)
                {
                    continue;
                }

                ReadOnlySpan<char> value = line.AsSpan(colon + 1).Trim();
                int space = value.IndexOf(' ');
                if (space >= 0)
                {
                    value = value[..space];
                }

                if (long.TryParse(value, CultureInfo.InvariantCulture, out long number))
                {
                    parsed[line[..colon]] = number;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return parsed;
    }
}

internal sealed record ManagedSample(long AllocatedBytes, long LiveManagedBytes, long LastGcHeapBytes,
    int Gen0, int Gen1, int Gen2, double TotalGcPauseMs)
{
    internal static ManagedSample Read() => new(GC.GetTotalAllocatedBytes(precise: true), GC.GetTotalMemory(false),
        GC.GetGCMemoryInfo().HeapSizeBytes, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
        GC.GetTotalPauseDuration().TotalMilliseconds);
}

internal static class Measurement
{
    internal const string Version = "P5.A-2";

    internal static async Task<object> ProvenanceAsync(Options options, CancellationToken ct)
    {
        string commit = await ProbeAsync("git", ["rev-parse", "HEAD"], ct) ??
            throw new InvalidOperationException("Run the campaign inside the benchmark source checkout.");
        string? status = await ProbeAsync("git", ["status", "--porcelain", "--untracked-files=normal"], ct);
        string? kernel = OperatingSystem.IsWindows() ? Environment.OSVersion.VersionString : await ProbeAsync("uname", ["-r"], ct);
        string? cpu = OperatingSystem.IsLinux() ? await ProbeAsync("lscpu", ["--json"], ct) :
            OperatingSystem.IsMacOS() ? await ProbeAsync("sysctl", ["-n", "machdep.cpu.brand_string"], ct) :
            Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        Dictionary<string, long> memory = OperatingSystem.IsLinux() ? ResourceSample.ReadCounters("/proc/meminfo") : [];
        string[] names = ["DOTNET_TieredCompilation", "DOTNET_TieredPGO", "DOTNET_ReadyToRun", "DOTNET_gcServer",
            "DOTNET_GCHeapHardLimit", "DOTNET_PROCESSOR_COUNT", "COMPlus_TieredCompilation", "COMPlus_TieredPGO",
            "COMPlus_ReadyToRun", "COMPlus_gcServer", "DOTNET_PerfMapEnabled",
            "CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS", "CMAKEWORKFLOW_INCREMENTAL_DISPATCH",
            "CMAKEWORKFLOW_HOST_LOG_LEVEL", "CMAKEWORKFLOW_HOST_LOG_FORMAT"];
        string? gitDiff = await ProbeAsync("git", ["diff", "--binary", "HEAD", "--"], ct);
        string? runner = await ProbeAsync("git", ["hash-object", typeof(Measurement).Assembly.Location], ct);
        return new
        {
            suite = Version,
            commit,
            dirty = status is null ? (bool?)null : status.Length != 0,
            runner,
            trackedDiffSha256 = gitDiff is null ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(gitDiff))),
            scratchRoot = options.ScratchRoot ?? Path.GetTempPath(),
            scratchFilesystem = OperatingSystem.IsLinux()
                ? await ProbeAsync("findmnt", ["-n", "-o", "FSTYPE", "-T", options.ScratchRoot ?? Path.GetTempPath()], ct) : null,
            scratchDevice = OperatingSystem.IsLinux()
                ? await ProbeAsync("findmnt", ["-n", "-o", "SOURCE", "-T", options.ScratchRoot ?? Path.GetTempPath()], ct) : null,
            utcTimestamp = DateTimeOffset.UtcNow,
            os = RuntimeInformation.OSDescription,
            kernel,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            cpu,
            logicalCpuAvailable = Environment.ProcessorCount,
            availableMemoryBytes = memory.TryGetValue("MemAvailable", out long available) ? available * 1024 : (long?)null,
            totalMemoryBytes = memory.TryGetValue("MemTotal", out long total) ? total * 1024 : (long?)null,
            gcAvailableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            runtime = RuntimeInformation.FrameworkDescription,
            runnerMode = "JIT",
            options.HostMode,
            build = typeof(Measurement).Assembly.GetCustomAttributes(false).OfType<System.Reflection.AssemblyConfigurationAttribute>()
                .Single().Configuration,
            sdk = await ProbeAsync("dotnet", ["--version"], ct),
            compiler = await ProbeAsync("cmake", ["--version"], ct),
            garbageCollector = new { GCSettings.IsServerGC, latency = GCSettings.LatencyMode.ToString() },
            processLimits = OperatingSystem.IsLinux() ? await File.ReadAllTextAsync("/proc/self/limits", ct) : null,
            environment = names.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal),
            host = await FingerprintAsync(options.Host, ct),
            worker = await FingerprintAsync(options.Worker, ct),
            hostConfiguration = new { options.Clients, options.Operations, options.RpcProbes, transport = options.Ssh is null ? "local" : "openssh", checkpointing = "production defaults" },
            cache = new { application = options.Cache, action = "disabled for inspect", osPageCache = "uncontrolled" },
            options.Profile,
            options.Iterations,
            options.Warmup,
            options.Timeout,
            options.RssLimitMb,
            profiler = options.Profile == "profiling" ? options.ProfilerMode : null
        };
    }

    private static async Task<object?> FingerprintAsync(string? name, CancellationToken ct)
    {
        if (name is null)
        {
            return null;
        }

        string path = Path.GetFullPath(name);
        string managed = Path.ChangeExtension(path, ".dll");
        return new
        {
            name = Path.GetFileName(path),
            sha256 = await HashFileAsync(path, ct),
            managedSha256 = File.Exists(managed) ? await HashFileAsync(managed, ct) : null
        };
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using FileStream stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    internal static ProcessStartInfo StartInfo(string executable, IEnumerable<string> arguments, string? root = null)
    {
        ProcessStartInfo info = new(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = root ?? Environment.CurrentDirectory
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    internal static async Task<string?> ProbeAsync(string executable, string[] args, CancellationToken ct, string? root = null)
    {
        try
        {
            (int exit, string output, _) = await CommandAsync(executable, args, ct, root);
            return exit == 0 ? output.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    internal static async Task<(int Exit, string Output, string Error)> CommandAsync(string executable,
        string[] args, CancellationToken ct, string? root = null)
    {
        using Process process = Process.Start(StartInfo(executable, args, root)) ??
            throw new InvalidOperationException("Unable to start " + executable);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            await StopAsync(process);
        }
    }

    internal static async Task StopAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }

    internal static double ElapsedMs(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
