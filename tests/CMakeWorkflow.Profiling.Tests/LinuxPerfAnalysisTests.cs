using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Profiling.Analysis;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Tests;

internal static class LinuxPerfAnalysisTests
{
    internal static async Task RunAsync(string fixtures)
    {
        SchedulerKeepsGenerationsAndMeasuresClosedPairs();
        SchedulerWithholdsLossAndMixedClocks();
        SchedulerDiscardsReusedAndCrossCpuOpenIntervals();
        await SchedulerAcceptsCompactPluginEventsAsync();
        await BinaryFixturesPreserveLegacyStacksAndMissingWakeupsAsync(fixtures);
    }

    private static void SchedulerKeepsGenerationsAndMeasuresClosedPairs()
    {
        PerfSchedulerReplay replay = Replay("""
                                            # event : name = sched:sched_switch, use_clockid = 1, clockid = 1
                                            # event : name = sched:sched_wakeup, use_clockid = 1, clockid = 1
                                              init 0 [000] 0.000000000: PERF_RECORD_FORK(10:10):(1:1)
                                              work 10     0.000000001: PERF_RECORD_FORK(10:42):(10:10)
                                              work 42 [000] 0.000000010: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42
                                              work 42 [000] 0.000000020: sched:sched_switch: prev_pid=42 prev_state=S ==> next_pid=0
                                              wake 52 [002] 0.000000025: sched:sched_wakeup: comm=work pid=42 target_cpu=1
                                              work 42 [001] 0.000000030: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42
                                              work 42 [001] 0.000000040: sched:sched_switch: prev_pid=42 prev_state=R+ ==> next_pid=0
                                              work 42 [002] 0.000000045: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42
                                              work 42 [002] 0.000000047: sched:sched_switch: prev_pid=42 prev_state=D ==> next_pid=0
                                              work 42 [002] 0.000000049: PERF_RECORD_EXIT(10:42):(10:10)
                                              init 0 [000] 0.000000050: PERF_RECORD_FORK(10:10):(1:1)
                                              work 10 [000] 0.000000051: PERF_RECORD_FORK(10:42):(10:10)
                                              wake 52 [000] 0.000000052: sched:sched_wakeup_new: comm=work pid=42 target_cpu=0
                                              work 42 [000] 0.000000054: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42
                                              work 42 [000] 0.000000057: sched:sched_switch: prev_pid=42 prev_state=X ==> next_pid=0
                                            """);
        LinuxSchedulerReconstruction.Result result = replay.Complete();
        LinuxSchedulerReconstruction.TaskRow[] reused = [.. result.Tasks.Where(task => task.Tid == 42)];
        Require(!result.Unsafe && result.Unattributed == 0 && result.Incomplete == 1
                && result.Totals[(int)LinuxSchedulerReconstruction.Kind.Running] ==
                new LinuxSchedulerReconstruction.Totals(4, 25, 10)
                && result.Totals[(int)LinuxSchedulerReconstruction.Kind.Ready] ==
                new LinuxSchedulerReconstruction.Totals(3, 12, 5)
                && result.Totals[(int)LinuxSchedulerReconstruction.Kind.Blocked] ==
                new LinuxSchedulerReconstruction.Totals(1, 5, 5)
                && result.Totals[(int)LinuxSchedulerReconstruction.Kind.WakeupLatency] ==
                new LinuxSchedulerReconstruction.Totals(2, 7, 5)
                && reused.Length == 2 && reused[0].Exit == 49 && reused[1].Start == 51
                && reused[0].Generation != reused[1].Generation &&
                reused[0].ProcessGeneration != reused[1].ProcessGeneration
                && result.Processes[0].Start is null && result.Processes[0].Superseded == 50,
            "Scheduler joined PID/TID reuse, synthesized a boundary, or mismeasured an interval.");
        Console.WriteLine("PASS " + nameof(SchedulerKeepsGenerationsAndMeasuresClosedPairs));
    }

    private static void SchedulerWithholdsLossAndMixedClocks()
    {
        const string prefix = """
                              # event : name = sched:sched_switch, use_clockid = 1, clockid = 1
                              init 0 [000] 0.000000000: PERF_RECORD_FORK(42:42):(1:1)
                              work 42 [000] 0.000000001: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42
                              work 42 [000] 0.000000001: sched:sched_switch: prev_pid=42 prev_state=R ==> next_pid=0
                              """;
        LinuxSchedulerReconstruction.Result zero = Replay(prefix).Complete();
        Require(!zero.Unsafe && zero.Intervals.Single() is { Start: 1, End: 1 } && !zero.WakeSource,
            "An observed zero interval or absent wakeup provider changed.");
        string[] gaps =
        [
            "init 0 [000] 0.000000002: PERF_RECORD_LOST lost 5",
            "# event : name = sched:sched_wakeup, use_clockid = 1, clockid = 4",
            "work 42 [000] 0.000000000: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42",
            "work 42 [000] 0.000000002: sched:sched_switch: next_pid=42"
        ];
        foreach (string gap in gaps)
        {
            LinuxSchedulerReconstruction.Result result = Replay(prefix + "\n" + gap).Complete();
            Require(result.Unsafe && result.Intervals.Length == 0 && result.Switches >= 2,
                "A loss, conflicting clock, out-of-order record or invalid payload produced durations.");
        }

        Require(Replay(prefix).Complete(externalLoss: true) is { Unsafe: true, Intervals.Length: 0 },
            "Loss observed by the binary worker did not withhold durations.");
        LinuxSchedulerReconstruction.Result discontinuity = Replay("""
                                                                   init 0 [000] 0.000000000: PERF_RECORD_FORK(42:42):(1:1)
                                                                   other 0 [000] 0.000000000: PERF_RECORD_FORK(53:53):(1:1)
                                                                   work 42 [000] 0.000000001: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42
                                                                   other 53 [000] 0.000000002: sched:sched_switch: prev_pid=53 prev_state=S ==> next_pid=0
                                                                   work 42 [000] 0.000000003: sched:sched_switch: prev_pid=42 prev_state=S ==> next_pid=0
                                                                   """).Complete();
        Require(discontinuity.Intervals.Length == 0 && discontinuity.Incomplete > 0,
            "A CPU discontinuity produced a running interval.");
        Console.WriteLine("PASS " + nameof(SchedulerWithholdsLossAndMixedClocks));
    }

    private static void SchedulerDiscardsReusedAndCrossCpuOpenIntervals()
    {
        LinuxSchedulerReconstruction.Result result = Replay("""
                                                            work 42 [000] 0.000000001: PERF_RECORD_FORK(42:42):(1:1)
                                                            work 42 [000] 0.000000002: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42
                                                            work 42 [000] 0.000000003: PERF_RECORD_FORK(42:42):(1:1)
                                                            work 42 [000] 0.000000004: sched:sched_switch: prev_pid=42 prev_state=R+ ==> next_pid=0
                                                            work 42 [001] 0.000000005: sched:sched_switch: prev_pid=0 prev_state=R ==> next_pid=42
                                                            work 42 [001] 0.000000006: sched:sched_switch: prev_pid=42 prev_state=X ==> next_pid=0
                                                            """).Complete();
        Require(result.Tasks.Length == 2 && result.Tasks[0].Superseded == 3 && result.Tasks[0].Exit is null &&
                result.Intervals.Single() is { Kind: LinuxSchedulerReconstruction.Kind.Running, Start: 5, End: 6 } &&
                result.Incomplete == 3 && !result.Unsafe,
            "An absent task exit or unqualified cross-CPU clock joined unrelated endpoints.");
        Console.WriteLine("PASS " + nameof(SchedulerDiscardsReusedAndCrossCpuOpenIntervals));
    }

    private static async Task SchedulerAcceptsCompactPluginEventsAsync()
    {
        const string compact = """
                               # event : name = sched:sched_switch, use_clockid = 1, clockid = 1
                               # event : name = sched:sched_wakeup, use_clockid = 1, clockid = 1
                               init 0 [000] 0.000000000: PERF_RECORD_FORK(42:42):(1:1)
                               work 42 [000] 0.000000010: sched:sched_switch: swapper/0:0 [120] R ==> work:42 [120]
                               work 42 [000] 0.000000020: sched:sched_switch: work:42 [120] S ==> swapper/0:0 [120]
                               wake 52 [001] 0.000000022: sched:sched_wakeup: work:42 [120] success=0 CPU:000
                               wake 52 [001] 0.000000025: sched:sched_wakeup_new: work:42 [120] CPU:000
                               work 42 [000] 0.000000030: sched:sched_switch: swapper/0:0 [120] R ==> work:42 [120]
                               work 42 [000] 0.000000040: sched:sched_switch: work:42 [120] X ==> swapper/0:0 [120]
                               """;
        LinuxSchedulerReconstruction.Result result = Replay(compact).Complete();
        Require(!result.Unsafe && result.RejectedRecords == 0 && result.Switches == 4 && result.Wakeups == 1 &&
                result.Totals[(int)LinuxSchedulerReconstruction.Kind.Running] ==
                new LinuxSchedulerReconstruction.Totals(2, 20, 10) &&
                result.Totals[(int)LinuxSchedulerReconstruction.Kind.Blocked] ==
                new LinuxSchedulerReconstruction.Totals(1, 5, 5) &&
                result.Totals[(int)LinuxSchedulerReconstruction.Kind.Ready] ==
                new LinuxSchedulerReconstruction.Totals(1, 5, 5) &&
                result.Totals[(int)LinuxSchedulerReconstruction.Kind.WakeupLatency] ==
                new LinuxSchedulerReconstruction.Totals(1, 5, 5),
            "Compact sched plugin fields or failed wakeup semantics changed interval evidence.");
        using StringReader reader = new(compact);
        using StringWriter writer = new();
        Require(await PerfSchedulerAnalyzer.ParseAsync(reader, writer, CancellationToken.None) == 9,
            "The timeline did not retain both switch endpoints and the successful wakeup.");
        Require(Replay(compact + "\nwork 42 [000] 0.000000050: sched:sched_switch: work:bad [120] S ==> idle:0 [120]")
                .Complete() is { Unsafe: true, RejectedRecords: 1, Intervals.Length: 0 },
            "An invalid compact record did not invalidate interval evidence.");
        Console.WriteLine("PASS " + nameof(SchedulerAcceptsCompactPluginEventsAsync));
    }

    private static async Task BinaryFixturesPreserveLegacyStacksAndMissingWakeupsAsync(string fixtures)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(1));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-linux-perf-fixtures-");
        try
        {
            string upstream = Path.Combine(fixtures, "upstream.perf.data");
            string digest = await ProfileArtifactHash.Sha256Async(upstream, ct);
            (string timeline, JsonObject summary) = await PerfSchedulerAnalyzer.AnalyzeEvidenceAsync(
                upstream, temp.FullName, "switches", digest, false, ct);
            string[] transitions = await File.ReadAllLinesAsync(timeline, ct);
            Require(transitions.Length == 570 && summary["observedSwitchRecords"]?.GetValue<long>() == 285 &&
                    summary["observedWakeupRecords"] is null && summary["wakeupLatency"] is null &&
                    summary["rejectedRecords"]?.GetValue<long>() == 0,
                "Real switch replay or missing provider semantics differ: " +
                summary.ToJsonString() + FormattableString.Invariant($"; timeline rows={transitions.Length}"));

            string cpu = Path.Combine(fixtures, "cpu-fp.perf.data");
            (string stackPath, string? mappingsPath) = await PerfStackAnalyzer.AnalyzeWithModulesAsync(cpu,
                temp.FullName, "cpu", await ProfileArtifactHash.Sha256Async(cpu, ct), symbols: null, ct);
            using JsonDocument stacks = JsonDocument.Parse(await File.ReadAllTextAsync(stackPath, ct));
            using JsonDocument mappings = JsonDocument.Parse(await File.ReadAllTextAsync(mappingsPath!, ct));
            JsonElement workload = mappings.RootElement.GetProperty("mappings").EnumerateArray().Single(row =>
                row.GetProperty("recordedPath").GetString()!.EndsWith("/profile-target", StringComparison.Ordinal));
            Require(stacks.RootElement.GetProperty("samples").GetInt32() == 52 &&
                    workload.GetProperty("record").GetString() == "MMAP2" &&
                    workload.GetProperty("startAddress").GetString() == "0x563e4fab9000" &&
                    workload.GetProperty("buildId").GetString() == "eef48bd25c501942660ec2ea92963279543bca4e" &&
                    workload.GetProperty("processId").GetUInt32() == 807438,
                "Real module/Build ID evidence changed the existing stack projection.");

            PerfModuleEvidence mmap = new();
            Require(
                mmap.Observe(
                    "work 42/43 1.000000002: PERF_RECORD_MMAP 42/43: [0x1000(0x20) @ 0x10]: /tmp/cmw-p11-perf/profile-target"),
                "The old MMAP record was not recognized.");
            string oldPath = await mmap.PublishAsync(cpu, temp.FullName, "old-mmap",
                await ProfileArtifactHash.Sha256Async(cpu, ct), symbols: null, ct);
            using JsonDocument old = JsonDocument.Parse(await File.ReadAllTextAsync(oldPath, ct));
            JsonElement oldRow = old.RootElement.GetProperty("mappings").EnumerateArray().Single();
            Require(oldRow.GetProperty("buildIdSource").GetString() == "perf build ID table" &&
                    oldRow.GetProperty("buildId").GetString() == "eef48bd25c501942660ec2ea92963279543bca4e" &&
                    oldRow.GetProperty("fileOffsetBytes").GetUInt64() == 16 &&
                    oldRow.GetProperty("perfNanoseconds").GetInt64() == 1_000_000_002,
                "Legacy MMAP lost file offset, time, or Build ID table attribution.");
            Console.WriteLine("PASS " + nameof(BinaryFixturesPreserveLegacyStacksAndMissingWakeupsAsync));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static PerfSchedulerReplay Replay(string text)
    {
        PerfSchedulerReplay replay = new();
        using StringReader reader = new(text);
        while (reader.ReadLine() is { } line)
        {
            replay.Observe(line);
        }

        return replay;
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new UnreachableException(message);
        }
    }
}