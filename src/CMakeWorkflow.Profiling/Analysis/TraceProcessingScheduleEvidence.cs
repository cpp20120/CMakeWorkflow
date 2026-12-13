using System.Globalization;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;

namespace CMakeWorkflow.Profiling.Analysis;

internal sealed class TraceProcessingScheduleEvidence(
    TraceProcessingProtocol.Header header,
    TraceProcessingSchedule.Result schedule,
    TraceProcessingAnalyzer.Target target)
{
    internal const string Method =
        "Microsoft TraceProcessing ETW correlated scheduling within the target lifetime and capture window";

    private bool TargetResolved => header.Status is TraceProcessingProtocol.Availability.Available
        or TraceProcessingProtocol.Availability.MissingSamples;

    private bool HasEventLoss => header.LostEvents > 0 || header.LostBuffers > 0;

    private bool EventCoverageIncomplete => HasEventLoss || schedule.Unattributed > 0 ||
                                            header.TraceStartUtcTicks > target.Started.UtcTicks ||
                                            header.TraceEndUtcTicks < target.Finished.UtcTicks;

    private bool HasSwitches => TargetResolved && schedule.TargetThreadsResolved && schedule.HasSwitches;
    private bool HasReadyEvents => TargetResolved && schedule.TargetThreadsResolved && schedule.HasReadyEvents;

    internal string Status => !TargetResolved || (!HasSwitches && !HasReadyEvents) ? "unavailable"
        : EventCoverageIncomplete || !HasSwitches || !HasReadyEvents ||
          ExcludedRunning(schedule.Totals) > 0 || ExcludedReady(schedule.Totals) > 0 ? "partial" : "complete";

    internal void AddSummary(JsonObject summary, List<WorkflowProfileMeasurement> measurements, string variant)
    {
        AddMetrics(summary, schedule.Totals, measurements, variant);
        JsonArray threads = [];
        foreach (TraceProcessingSchedule.ThreadRow row in schedule.Threads)
        {
            JsonObject thread = new()
            {
                ["threadId"] = row.Thread.Id,
                ["threadStartedAt"] = FormatUtc(row.Thread.Started),
                ["threadFinishedAt"] = FormatUtc(row.Thread.Finished),
                ["cpuSamples"] = null
            };
            AddMetrics(thread, row.Metrics, null, variant);
            threads.Add((JsonNode)thread);
        }

        JsonArray unsupported = new("PMC", "per-thread CPU sample totals");
        if (!HasSwitches)
        {
            unsupported.Add((JsonNode?)"context switches");
            unsupported.Add((JsonNode?)"running intervals");
        }

        if (!HasReadyEvents)
        {
            unsupported.Add((JsonNode?)"ready events");
        }

        if (!HasSwitches || !HasReadyEvents)
        {
            unsupported.Add((JsonNode?)"ready-thread latency");
        }

        summary["schedulingStatus"] = Status;
        summary["contextSwitchAvailability"] = Availability(schedule.HasSwitches);
        summary["readyThreadAvailability"] = Availability(schedule.HasReadyEvents);
        summary["intervalsWithheldForEventLoss"] = HasEventLoss;
        summary["unattributedSchedulingEvents"] = schedule.Unattributed;
        summary["threads"] = threads;
        summary["threadRowsOmitted"] = schedule.OmittedThreads;
        summary["timelineEventsRecorded"] = schedule.Timeline.Count;
        summary["timelineEventsDropped"] = schedule.OmittedTransitions;
        summary["timelineSemantics"] = "Observed ready, switch-in, and switch-out transitions ordered by trace time.";
        summary["unsupportedCapabilities"] = unsupported;
        summary["measurementSemantics"] =
            "Unweighted CPU samples, observed scheduler events, and sums of complete intervals in milliseconds.";
    }

    internal async Task WriteTimelineAsync(string path, CancellationToken ct)
    {
        // The worker retains a bounded projection, so publishing it as one
        // text artifact leaves the previous timeline intact on cancellation.
        System.Text.StringBuilder contents = new();
        foreach (TraceProcessingSchedule.Transition transition in schedule.Timeline)
        {
            ct.ThrowIfCancellationRequested();
            JsonObject row = new()
            {
                ["threadId"] = transition.Thread.Id,
                ["threadStartedAt"] = FormatUtc(transition.Thread.Started),
                ["threadFinishedAt"] = FormatUtc(transition.Thread.Finished),
                ["timestamp"] = FormatUtc(transition.Time.UtcTicks),
                ["traceNanoseconds"] = transition.Time.Nanoseconds,
                ["cpu"] = transition.Cpu >= 0 ? transition.Cpu : (int?)null,
                ["state"] = transition.Kind switch
                {
                    TraceProcessingSchedule.TransitionKind.Running => "running",
                    TraceProcessingSchedule.TransitionKind.OffCpu => "offcpu",
                    TraceProcessingSchedule.TransitionKind.Ready => "ready",
                    _ => throw new InvalidDataException("Unknown scheduler transition kind.")
                }
            };
            _ = contents.Append(row.ToJsonString()).Append('\n');
        }

        await ProfileArtifactWriter.WriteTextAsync(path, contents.ToString(), ct);
    }

    private void AddMetrics(JsonObject destination, TraceProcessingSchedule.Metrics stats,
        List<WorkflowProfileMeasurement>? measurements, string variant)
    {
        long excludedRunning = ExcludedRunning(stats);
        long excludedReady = ExcludedReady(stats);
        bool hasRunning = HasSwitches && !HasEventLoss &&
                          (stats.RunningIntervals > 0 || (!EventCoverageIncomplete && excludedRunning == 0));
        bool hasLatency = HasSwitches && HasReadyEvents && !HasEventLoss &&
                          (stats.ReadyIntervals > 0 || (!EventCoverageIncomplete && excludedReady == 0));

        Count("contextSwitchesIn", "targetContextSwitchesIn", stats.In, HasSwitches);
        Count("contextSwitchesOut", "targetContextSwitchesOut", stats.Out, HasSwitches);
        Count("readyEvents", "targetReadyEvents", stats.Ready, HasReadyEvents);
        Add("readyLatencySamples", "intervals", hasLatency ? stats.ReadyIntervals : null);
        Add("readyLatencySumMilliseconds", "ms", hasLatency ? Milliseconds(stats.ReadyNanoseconds) : null);
        Add("scheduledRunningMilliseconds", "ms", hasRunning ? Milliseconds(stats.RunningNanoseconds) : null);
        Add("readyLatencyMeanMilliseconds", "ms", hasLatency && stats.ReadyIntervals > 0
            ? Milliseconds(stats.ReadyNanoseconds) / stats.ReadyIntervals
            : null);
        destination["readyLatencyMaxMilliseconds"] = hasLatency && stats.ReadyIntervals > 0
            ? JsonValue.Create(Milliseconds(stats.MaxReadyNanoseconds), ProfileJson.Default.Double)
            : null;
        destination["completeRunningIntervalsObserved"] = HasSwitches ? stats.RunningIntervals : (long?)null;
        destination["incompleteRunningIntervals"] = HasSwitches ? excludedRunning : (long?)null;
        destination["unpairedReadyEvents"] = HasReadyEvents ? excludedReady : (long?)null;
        return;

        void Count(string name, string targetName, long value, bool available) =>
            Add(measurements is null ? name : targetName, "events",
                available && (value > 0 || !EventCoverageIncomplete) ? value : null);

        void Add(string name, string unit, double? value)
        {
            destination[name] = value is { } number ? JsonValue.Create(number, ProfileJson.Default.Double) : null;
            if (value is { } observed)
            {
                measurements?.Add(new(name, unit, observed, variant, Method));
            }
        }
    }

    private string Availability(bool observed) => !TargetResolved ? "target_unresolved"
        : !schedule.TargetThreadsResolved ? "target_threads_unresolved"
        : observed ? "observed" : "no_provider_events";

    private static long ExcludedRunning(TraceProcessingSchedule.Metrics stats) =>
        Math.Max(stats.IncompleteRunning, Math.Max(stats.In, stats.Out) - stats.RunningIntervals);

    private static long ExcludedReady(TraceProcessingSchedule.Metrics stats) =>
        Math.Max(stats.IncompleteReady, stats.Ready - stats.ReadyIntervals);

    private static double Milliseconds(long nanoseconds) => nanoseconds / 1_000_000.0;

    private static string? FormatUtc(long? ticks) => ticks is { } value
        ? new DateTimeOffset(value, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture)
        : null;
}