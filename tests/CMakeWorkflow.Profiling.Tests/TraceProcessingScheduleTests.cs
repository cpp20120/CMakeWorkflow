using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Analysis;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Tests;

internal static class TraceProcessingScheduleTests
{
    private static readonly TraceProcessingAnalyzer.Target Target = new("scheduler_probe", "probe.exe", 42,
        new DateTimeOffset(2026, 1, 2, 1, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 1, 2, 1, 0, 0, TimeSpan.Zero).AddMilliseconds(10), Scheduler: true);

    private static TraceProcessingSchedule.Window Window => new(Target.Started.UtcTicks, Target.Finished.UtcTicks);

    private static TraceProcessingSchedule.Thread Thread => new(9, Target.Started.UtcTicks, Target.Finished.UtcTicks);

    internal static async Task RunAsync()
    {
        SchedulerKeepsReusedLifetimesSeparate();
        SchedulerRejectsIncompleteIntervalsAndInconsistentClocks();
        SchedulerDistinguishesUnavailableAndZero();
        SchedulerWithholdsIntervalsAfterEventLoss();
        SchedulerRetainsEarliestTimelineAndFullCounts();
        await SchedulerProjectsWorkerResponseAndExistingMetricsAsync();
    }

    private static void SchedulerKeepsReusedLifetimesSeparate()
    {
        TraceProcessingSchedule.Window window = Window;
        TraceProcessingSchedule.Window process = window.RestrictTo(At(1).UtcTicks, At(9).UtcTicks);
        Require(!window.Intersects(window.Start - 100, window.Start - 1) &&
                !window.Intersects(window.End + 1, null) &&
                window.Intersects(null, window.Start) && window.Intersects(window.End, null) &&
                !process.Contains(window.Start) && !process.Contains(window.End) &&
                process.Contains(At(1).UtcTicks) && process.Contains(At(9).UtcTicks),
            "Reused PID lifetimes outside the capture must be excluded. Exact boundaries are included.");
        TraceProcessingSchedule fold = new(window);
        TraceProcessingSchedule.Thread oldThread = new(9, At(0).UtcTicks, At(4).UtcTicks);
        TraceProcessingSchedule.Thread newThread = new(9, At(5).UtcTicks, At(10).UtcTicks);
        fold.ObserveTransition(oldThread, At(1), 0, TraceProcessingSchedule.TransitionKind.Running);
        fold.ObserveTransition(oldThread, At(3), 0, TraceProcessingSchedule.TransitionKind.OffCpu);
        fold.ObserveTransition(oldThread, At(6), 0, TraceProcessingSchedule.TransitionKind.Ready);
        fold.ObserveTransition(newThread, At(6), 1, TraceProcessingSchedule.TransitionKind.Ready);
        fold.ObserveTransition(newThread, At(7), 1, TraceProcessingSchedule.TransitionKind.Running);
        fold.ObserveTransition(newThread, At(9), 1, TraceProcessingSchedule.TransitionKind.OffCpu);
        fold.ObserveRunning(oldThread, At(1), At(3));
        fold.ObserveRunning(newThread, At(7), At(9));
        fold.ObserveReady(oldThread, At(3), At(7));
        fold.ObserveReady(newThread, At(6), At(7));
        TraceProcessingSchedule.Result result = fold.Complete(hasSwitches: true, hasReadyEvents: true);
        Require(result is
        {
            Unattributed: 1, Threads.Count: 2, Totals.In: 2, Totals.Out: 2, Totals.Ready: 1,
            Totals.ReadyIntervals: 1, Totals.RunningNanoseconds: 4_000_000
        } &&
                result.Threads[0] is { Metrics.ReadyIntervals: 0, Metrics.IncompleteReady: 1 } &&
                result.Threads[1] is { Metrics.ReadyNanoseconds: 1_000_000 },
            "A reused TID crossed a lifetime boundary or lost its own duration.");
        Console.WriteLine("PASS " + nameof(SchedulerKeepsReusedLifetimesSeparate));
    }

    private static void SchedulerRejectsIncompleteIntervalsAndInconsistentClocks()
    {
        TraceProcessingSchedule fold = new(Window);
        fold.ObserveTransition(Thread, At(0), 0, TraceProcessingSchedule.TransitionKind.Running);
        fold.ObserveTransition(Thread, At(10), 0, TraceProcessingSchedule.TransitionKind.OffCpu);
        fold.ObserveTransition(Thread, At(2), 0, TraceProcessingSchedule.TransitionKind.Ready);
        fold.ObserveRunning(Thread, At(-3), At(-1));
        fold.ObserveRunning(Thread, At(-1), At(1));
        fold.ObserveRunning(Thread, At(9), At(11));
        fold.ObserveRunning(Thread, At(0), null);
        fold.ObserveRunning(Thread, At(1), At(2) with { Nanoseconds = 0 });
        fold.ObserveRunning(Thread, At(1), At(2), matched: false);
        fold.ObserveReady(Thread, At(2), null);
        TraceProcessingSchedule.Result result = fold.Complete(true, true);
        JsonObject summary = Project(result);
        Require(result.Totals is
        {
            In: 1, Out: 1, IncompleteRunning: 5, IncompleteReady: 1,
            RunningIntervals: 0, ReadyIntervals: 0
        } &&
                summary["schedulingStatus"]?.GetValue<string>() == "partial" &&
                summary["scheduledRunningMilliseconds"] is null && summary["readyLatencySamples"] is null,
            "Incomplete or unmatched endpoints produced fabricated durations.");
        Console.WriteLine("PASS " + nameof(SchedulerRejectsIncompleteIntervalsAndInconsistentClocks));
    }

    private static void SchedulerDistinguishesUnavailableAndZero()
    {
        TraceProcessingSchedule fold = new(Window);
        JsonObject absent = Project(fold.Complete(false, false));
        JsonObject zero = Project(fold.Complete(true, true));
        JsonObject missingReady = Project(fold.Complete(true, false));
        JsonObject missingSwitches = Project(fold.Complete(false, true));
        JsonObject missingThreads = Project(fold.Complete(true, true, targetThreadsResolved: false));
        fold.ObserveTransition(Thread, At(2), 0, TraceProcessingSchedule.TransitionKind.Ready);
        fold.ObserveReady(Thread, At(2), At(2));
        JsonObject zeroLength = Project(fold.Complete(true, true));
        Require(absent["schedulingStatus"]?.GetValue<string>() == "unavailable" &&
                absent["targetContextSwitchesIn"] is null && absent["targetReadyEvents"] is null &&
                absent["scheduledRunningMilliseconds"] is null && absent["readyLatencySamples"] is null &&
                zero["targetContextSwitchesIn"]?.GetValue<double>() == 0 &&
                zero["targetReadyEvents"]?.GetValue<double>() == 0 &&
                zero["scheduledRunningMilliseconds"]?.GetValue<double>() == 0 &&
                zero["readyLatencySumMilliseconds"]?.GetValue<double>() == 0 &&
                zero["readyLatencyMeanMilliseconds"] is null &&
                missingReady["targetContextSwitchesIn"]?.GetValue<double>() == 0 &&
                missingReady["targetReadyEvents"] is null && missingReady["readyLatencySamples"] is null &&
                missingSwitches["targetReadyEvents"]?.GetValue<double>() == 0 &&
                missingSwitches["targetContextSwitchesIn"] is null &&
                missingSwitches["scheduledRunningMilliseconds"] is null &&
                missingThreads["contextSwitchAvailability"]?.GetValue<string>() == "target_threads_unresolved" &&
                missingThreads["targetContextSwitchesIn"] is null &&
                zeroLength["readyLatencySamples"]?.GetValue<double>() == 1 &&
                zeroLength["readyLatencyMeanMilliseconds"]?.GetValue<double>() == 0,
            "Missing providers were indistinguishable from measured zero.");
        Console.WriteLine("PASS " + nameof(SchedulerDistinguishesUnavailableAndZero));
    }

    private static void SchedulerWithholdsIntervalsAfterEventLoss()
    {
        TraceProcessingSchedule.Result schedule = MatchedSchedule();
        JsonObject lost = Project(schedule, lostEvents: 1);
        JsonObject buffers = Project(schedule, lostBuffers: 1);
        JsonObject shortTrace = Project(new TraceProcessingSchedule(Window).Complete(true, true),
            traceEnd: Window.End - 1);
        foreach (JsonObject summary in new[] { lost, buffers })
        {
            Require(summary["schedulingStatus"]?.GetValue<string>() == "partial" &&
                    summary["targetContextSwitchesIn"]?.GetValue<double>() == 1 &&
                    summary["targetReadyEvents"]?.GetValue<double>() == 1 &&
                    summary["scheduledRunningMilliseconds"] is null &&
                    summary["readyLatencySumMilliseconds"] is null &&
                    summary["intervalsWithheldForEventLoss"]?.GetValue<bool>() == true,
                "Known ETW loss exported unqualified intervals.");
        }

        Require(shortTrace["schedulingStatus"]?.GetValue<string>() == "partial" &&
                shortTrace["targetContextSwitchesIn"] is null && shortTrace["targetReadyEvents"] is null,
            "A trace ending before the capture reported observed zeros.");
        Console.WriteLine("PASS " + nameof(SchedulerWithholdsIntervalsAfterEventLoss));
    }

    private static void SchedulerRetainsEarliestTimelineAndFullCounts()
    {
        TraceProcessingSchedule fold = new(Window);
        int limit = TraceProcessingSchedule.MaximumTimelineRows;
        for (int i = limit + 1; i >= 0; i--)
        {
            fold.ObserveTransition(Thread, new(Window.Start, i), 0, TraceProcessingSchedule.TransitionKind.Ready);
        }

        TraceProcessingSchedule.Result result = fold.Complete(false, true);
        Require(result.OmittedTransitions == 2 && result.Totals.Ready == limit + 2 &&
                result.Timeline.Count == limit && result.Timeline[0].Time.Nanoseconds == 0 &&
                result.Timeline[^1].Time.Nanoseconds == limit - 1,
            "The bounded timeline changed total counts or retained the wrong events.");
        Console.WriteLine("PASS " + nameof(SchedulerRetainsEarliestTimelineAndFullCounts));
    }

    private static async Task SchedulerProjectsWorkerResponseAndExistingMetricsAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-schedule-contract-");
        try
        {
            string worker = Path.Combine(temp.FullName, "trusted-worker.exe");
            string etl = Path.Combine(temp.FullName, "test.etl");
            await File.WriteAllTextAsync(worker, "");
            await File.WriteAllTextAsync(etl, "scheduler fixture");
            string digest = await ProfileArtifactHash.Sha256Async(etl, CancellationToken.None);
            ScheduleWorker fixture = new();
            TraceProcessingAnalyzer analyzer = new(fixture, worker);
            Require(await analyzer.TryAnalyzeAsync(etl, temp.FullName, digest, Target, CancellationToken.None) is null,
                "CPU-only worker was accepted for scheduler analysis.");
            fixture.AdvertiseScheduling = true;
            EtwAnalysisResult result =
                await analyzer.TryAnalyzeAsync(etl, temp.FullName, digest, Target, CancellationToken.None)
                ?? throw new UnreachableException("Scheduler worker was not selected.");
            using JsonDocument summary = JsonDocument.Parse(await File.ReadAllTextAsync(result.Summary));
            JsonElement root = summary.RootElement;
            string[] timeline = await File.ReadAllLinesAsync(result.Timeline!);
            using JsonDocument first = JsonDocument.Parse(timeline[0]);
            WorkflowProfileAnalysis analysis =
                result.Analysis ?? throw new UnreachableException("Missing typed evidence.");
            Require(root.GetProperty("workerCapability").GetString() == TraceProcessingScheduleProtocol.Capability &&
                    root.GetProperty("rawTraceSha256").GetString() == digest &&
                    root.GetProperty("targetContextSwitchesIn").GetInt64() == 1 &&
                    root.GetProperty("scheduledRunningMilliseconds").GetDouble() == 5 &&
                    root.GetProperty("readyLatencyMeanMilliseconds").GetDouble() == 2 &&
                    analysis.Status == "complete" &&
                    analysis.Measurements.Single(value => value.Name == "readyLatencySamples") is
                    { Unit: "intervals", Value: 1, Variant: "probe.scheduler" } &&
                    analysis.Measurements.Single(value => value.Name == "scheduledRunningMilliseconds") is
                    { Unit: "ms", Value: 5 } &&
                    timeline.Length == 3 && first.RootElement.GetProperty("state").GetString() == "ready" &&
                    first.RootElement.GetProperty("traceNanoseconds").GetInt64() == 1_000_000 &&
                    first.RootElement.GetProperty("threadStartedAt").GetDateTimeOffset() == Target.Started,
                "The versioned worker output changed ETW metric names, evidence units, or timestamp domains.");
            Console.WriteLine("PASS " + nameof(SchedulerProjectsWorkerResponseAndExistingMetricsAsync));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static TraceProcessingSchedule.Result MatchedSchedule()
    {
        TraceProcessingSchedule fold = new(Window);
        fold.ObserveTransition(Thread, At(2) with { Nanoseconds = 1_000_000 }, 0,
            TraceProcessingSchedule.TransitionKind.Ready);
        fold.ObserveTransition(Thread, At(4) with { Nanoseconds = 3_000_000 }, 0,
            TraceProcessingSchedule.TransitionKind.Running);
        fold.ObserveTransition(Thread, At(7) with { Nanoseconds = 8_000_000 }, 0,
            TraceProcessingSchedule.TransitionKind.OffCpu);
        fold.ObserveReady(Thread, At(2) with { Nanoseconds = 1_000_000 }, At(4) with { Nanoseconds = 3_000_000 });
        fold.ObserveRunning(Thread, At(4) with { Nanoseconds = 3_000_000 }, At(7) with { Nanoseconds = 8_000_000 });
        return fold.Complete(true, true);
    }

    private static TraceProcessingSchedule.Instant At(int milliseconds) =>
        new(Target.Started.AddMilliseconds(milliseconds).UtcTicks, milliseconds * 1_000_000L);

    private static JsonObject Project(TraceProcessingSchedule.Result schedule, long lostEvents = 0,
        long lostBuffers = 0, long? traceEnd = null)
    {
        JsonObject summary = [];
        TraceProcessingScheduleEvidence model = new(new(TraceProcessingProtocol.Availability.Available,
                lostEvents, lostBuffers, 0, Window.Start, traceEnd ?? Window.End, Window.Start, Window.End,
                "probe.exe"),
            schedule, Target);
        model.AddSummary(summary, [], "probe.scheduler");
        return summary;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new UnreachableException(message);
        }
    }

    private sealed class ScheduleWorker : IProfileProcess
    {
        internal bool AdvertiseScheduling { get; set; }

        public Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arguments is ["--capabilities"])
            {
                return Task.FromResult(new CommandResult(0, AdvertiseScheduling
                    ? TraceProcessingProtocol.Capability + "\n" + TraceProcessingScheduleProtocol.Capability
                    : TraceProcessingProtocol.Capability, false));
            }

            Require(arguments is [TraceProcessingScheduleProtocol.Command, _, _, "42", _, _],
                "The scheduler command and capture PID were not sent.");
            using BinaryWriter writer = new(File.Create(arguments[2]));
            TraceProcessingProtocol.WriteHeader(writer, new(TraceProcessingProtocol.Availability.Available, 0, 0, 0,
                Window.Start, Window.End, Window.Start, Window.End, "probe.exe"));
            writer.Write(0);
            writer.Write(0);
            TraceProcessingScheduleProtocol.Write(writer, MatchedSchedule());
            return Task.FromResult(new CommandResult(0, "", false));
        }
    }
}