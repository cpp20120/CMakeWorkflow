using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;
using static CMakeWorkflow.Profiling.Tests.LinuxPerfAnalysisTests;

namespace CMakeWorkflow.Profiling.Tests;

internal static class LinuxPerfLiveTests
{
    internal static async Task VerifySchedulerAsync(string cli)
    {
        Require(OperatingSystem.IsLinux(), "Live scheduler acceptance requires Linux.");
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-linux-live-scheduler-");
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = deadline.Token;
        try
        {
            string directory = temp.FullName;
            string trace = Path.Combine(directory, "live.perf.data");
            string output = await RunAsync("perf",
            [
                "record", "-a", "--clockid", "mono", "-e", "sched:sched_switch", "-e", "sched:sched_wakeup",
                "-e", "sched:sched_wakeup_new", "-o", trace, "--", Environment.ProcessPath!,
                typeof(LinuxPerfLiveTests).Assembly.Location, "--linux-perf-scheduler-workload"
            ], directory, ct);
            const string marker = "CMW_LINUX_SCHEDULER_PID=";
            string pidLine = output.Split('\n').Single(line => line.StartsWith(marker, StringComparison.Ordinal));
            int pid = int.Parse(pidLine.AsSpan(marker.Length).Trim(), CultureInfo.InvariantCulture);
            string digest = await SaveCaptureAsync(directory, trace, "scheduler", ct);
            _ = await RunAsync(Path.GetFullPath(cli), ["profile", "analyze", directory], directory, ct);
            using JsonDocument evidence = await ReadArtifactAsync(directory, "schedulerAnalysis", "artifact", ct);
            JsonElement root = evidence.RootElement;
            Require(root.GetProperty("rawTraceSha256").GetString() == digest &&
                    root.GetProperty("observedSwitchRecords").GetInt64() > 0 &&
                    root.GetProperty("observedWakeupRecords").GetInt64() > 0 &&
                    !root.GetProperty("durationsWithheld").GetBoolean(),
                "Live scheduler records were missing or unsafe.");
            HashSet<string?> workload =
            [
                .. root.GetProperty("intervals").EnumerateArray()
                    .Where(row => row.GetProperty("processId").GetInt32() == pid &&
                                  row.GetProperty("endNanoseconds").GetInt64() >
                                  row.GetProperty("startNanoseconds").GetInt64())
                    .Select(row => row.GetProperty("kind").GetString())
            ];
            Require(workload.IsSupersetOf(["Running", "Ready", "Blocked", "WakeupLatency"]),
                "The live workload did not yield all four positive interval types.");
            Console.WriteLine("PASS LinuxPerfLiveReconstructsWorkloadIntervals");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    internal static void SchedulerWorkload()
    {
        Console.WriteLine(FormattableString.Invariant($"CMW_LINUX_SCHEDULER_PID={Environment.ProcessId}"));
        using AutoResetEvent work = new(false);
        using AutoResetEvent done = new(false);
        Thread participant = new(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                _ = work.WaitOne();
                Thread.Sleep(3);
                _ = done.Set();
            }
        });
        participant.Start();
        for (int i = 0; i < 30; i++)
        {
            _ = work.Set();
            _ = done.WaitOne();
        }

        participant.Join();
    }

    internal static async Task VerifyOfflineSymbolsAsync(string cli, string target)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Live Linux perf is required.");
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-linux-offline-symbols-");
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = deadline.Token;
        try
        {
            string directory = temp.FullName;
            string source = Directory.CreateDirectory(Path.Combine(directory, "original")).FullName;
            string executable = Path.Combine(source, "offline-workload");
            File.Copy(target, executable);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            string trace = Path.Combine(directory, "live.perf.data");
            _ = await RunAsync("perf",
            [
                "record", "-e", "cpu-clock:u", "--user-callchains", "--call-graph", "dwarf,8192",
                "--no-buildid-cache", "-F", "49", "-o", trace, "--", executable
            ], directory, ct);
            string digest = await SaveCaptureAsync(directory, trace, "cpu", ct);
            string symbols = Path.Combine(directory, "symbols");
            string mirror = Path.Combine(symbols, executable.TrimStart(Path.DirectorySeparatorChar));
            _ = Directory.CreateDirectory(Path.GetDirectoryName(mirror)!);
            File.Move(executable, mirror);
            cli = Path.GetFullPath(cli);
            string[] arguments = ["profile", "analyze", directory, "--symfs", symbols];
            _ = await RunAsync(cli, arguments, directory, ct);
            using JsonDocument modules = await ReadArtifactAsync(directory, "modules", member: null, ct);
            using JsonDocument stacks = await ReadArtifactAsync(directory, "stacks", member: null, ct);
            JsonElement map = modules.RootElement.GetProperty("mappings").EnumerateArray().First(row =>
                row.GetProperty("recordedPath").GetString() == executable);
            int total = stacks.RootElement.GetProperty("samples").GetInt32();
            byte[] buildId = Convert.FromHexString(map.GetProperty("buildId").GetString()!);
            Require(!File.Exists(executable) && total > 0 && HasWorkloadSymbol(stacks.RootElement)
                    && modules.RootElement.GetProperty("rawTraceSha256").GetString() == digest,
                "The isolated symbol root did not resolve the recorded workload.");

            IEnumerable<string> dependencies = modules.RootElement.GetProperty("mappings").EnumerateArray()
                .Where(row => row.GetProperty("buildId").ValueKind == JsonValueKind.String)
                .Select(row => row.GetProperty("recordedPath").GetString()!)
                .Where(path => Path.IsPathFullyQualified(path) && File.Exists(path))
                .Distinct(StringComparer.Ordinal);
            foreach (string dependency in dependencies)
            {
                string destination = Path.Combine(symbols, dependency.TrimStart(Path.DirectorySeparatorChar));
                _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(dependency, destination);
            }

            _ = await RunAsync(cli, arguments, directory, ct);
            using JsonDocument unwound = await ReadArtifactAsync(directory, "stacks", member: null, ct);
            Require(HasWorkloadSymbol(unwound.RootElement) &&
                    unwound.RootElement.GetProperty("stacks").EnumerateArray().Any(row =>
                        row.GetProperty("frames").GetArrayLength() > 1 &&
                        row.GetProperty("frames").EnumerateArray().Any(frame =>
                            frame.GetString() == "main @ offline-workload")),
                "Perf did not unwind a workload callchain with the matching dependency ELF files.");
            byte[] elf = await File.ReadAllBytesAsync(mirror, ct);
            int note = elf.AsSpan().IndexOf(buildId);
            Require(note >= 0 && elf.AsSpan(note + buildId.Length).IndexOf(buildId) < 0,
                "Could not isolate the ELF Build ID.");
            elf[note] ^= 0x80;
            File.SetUnixFileMode(mirror, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await File.WriteAllBytesAsync(mirror, elf, ct);
            _ = await RunAsync(cli, arguments, directory, ct);
            using JsonDocument mismatch = await ReadArtifactAsync(directory, "stacks", member: null, ct);
            Require(mismatch.RootElement.GetProperty("samples").GetInt32() == total &&
                    !HasWorkloadSymbol(mismatch.RootElement) &&
                    await ProfileArtifactHash.Sha256Async(trace, ct) == digest,
                "A mismatched ELF Build ID resolved symbols or changed raw evidence.");
            Console.WriteLine("PASS LinuxPerfOfflineElfAndDwarfRejectWrongBuildId");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static bool HasWorkloadSymbol(JsonElement stacks) => stacks.GetProperty("hotFunctions").EnumerateArray()
        .Any(frame => frame.GetProperty("frame").GetString() == "main @ offline-workload");

    private static async Task<string> SaveCaptureAsync(string directory, string trace, string mode,
        CancellationToken ct)
    {
        string digest = await ProfileArtifactHash.Sha256Async(trace, ct);
        JsonObject capture = new()
        {
            ["captureId"] = "live",
            ["backend"] = "perf",
            ["mode"] = mode,
            ["status"] = "complete",
            ["eventSource"] = "perf record",
            ["rawTrace"] = Path.GetRelativePath(directory, trace),
            ["rawTraceSha256"] = digest
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "live.results.json"), capture.ToJsonString(), ct);
        return digest;
    }

    private static async Task<JsonDocument> ReadArtifactAsync(string directory, string field, string? member,
        CancellationToken ct)
    {
        using JsonDocument summary =
            JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "analysis.json"), ct));
        JsonElement link = summary.RootElement[0].GetProperty(field);
        return JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(directory, (member is null ? link : link.GetProperty(member)).GetString()!), ct));
    }

    private static async Task<string> RunAsync(string executable, string[] arguments, string directory,
        CancellationToken ct)
    {
        CommandResult command = await new ProfileProcess().RunAsync(executable, arguments, directory,
            TimeSpan.FromMinutes(1), null, ct);
        ProfileEnvironment.RequireSuccess(command, executable);
        return command.Stdout ?? command.Output;
    }
}