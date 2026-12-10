using CMakeWorkflow.Profiling.Analysis;
using Microsoft.Windows.EventTracing;
using Microsoft.Windows.EventTracing.Cpu;
using Microsoft.Windows.EventTracing.Processes;

namespace CMakeWorkflow.EtwStackReader;

internal static class MicrosoftTraceScheduling
{
    internal static TraceProcessingSchedule.Result Analyze(ICpuSchedulingDataSource data, IThreadDataSource lifetimes,
        IProcess? target, TraceProcessingSchedule.Window window)
    {
        TraceProcessingSchedule.Window effectiveWindow = window.RestrictTo(
            MicrosoftTraceProcessing.UtcTicks(target?.CreateTime), MicrosoftTraceProcessing.UtcTicks(target?.ExitTime));
        TraceProcessingSchedule schedule = new(effectiveWindow);
        bool targetThreadsResolved = false;
        if (target is not null)
        {
            ILookup<int, TraceProcessingSchedule.Thread> targetThreads = lifetimes.Threads
                .Where(thread => MicrosoftTraceProcessing.SameLifetime(thread.Process, target))
                .Select(Thread).Where(thread => thread.HasValue).Select(thread => thread.GetValueOrDefault())
                .Where(thread => effectiveWindow.Intersects(thread.Started, thread.Finished)).ToLookup(thread => thread.Id);
            targetThreadsResolved = targetThreads.Count > 0;
            foreach (IContextSwitch change in data.ContextSwitches)
            {
                ObserveTransition(schedule, target, targetThreads, change.SwitchIn?.ThreadId,
                    change.SwitchIn?.Process, change.SwitchIn?.Thread,
                    change.Timestamp, change.Processor, TraceProcessingSchedule.TransitionKind.Running);
                ObserveTransition(schedule, target, targetThreads, change.SwitchOut?.ThreadId,
                    change.SwitchOut?.Process, change.SwitchOut?.Thread,
                    change.Timestamp, change.Processor, TraceProcessingSchedule.TransitionKind.OffCpu);
            }

            foreach (IReadyThreadEvent ready in data.ReadyThreadEvents)
            {
                ObserveTransition(schedule, target, targetThreads, ready.ReadiedThreadId,
                    ready.AsReadyThreadEvent2()?.ReadiedProcess, ready.ReadiedThread,
                    ready.Timestamp, ready.Processor, TraceProcessingSchedule.TransitionKind.Ready);
            }

            foreach (ICpuTimeSlice slice in data.CpuTimeSlices)
            {
                if (ForTarget(slice.Process, slice.Thread, target) && Thread(slice.Thread) is { } thread)
                {
                    schedule.ObserveRunning(thread, Instant(slice.StartTime), Instant(slice.StopTime),
                        ValidSwitchIn(slice.SwitchIn, slice, target) && ValidSwitchOut(slice.SwitchOut, slice, target));
                }
            }

            foreach (ICpuThreadActivity activity in data.ThreadActivity)
            {
                if (activity.ReadyThreadEvent is { } ready && ForTarget(activity.Process, activity.Thread, target) &&
                    Thread(activity.Thread) is { } thread)
                {
                    bool matchingReady = Thread(ready.ReadiedThread) == thread &&
                        ForTarget(ready.AsReadyThreadEvent2()?.ReadiedProcess, ready.ReadiedThread, target);
                    schedule.ObserveReady(thread, Instant(ready.Timestamp), Instant(activity.StartTime),
                        matchingReady && ValidSwitchIn(activity.SwitchIn, activity, target));
                }
            }
        }

        return schedule.Complete(data.ContextSwitches.Count > 0, data.ReadyThreadEvents.Count > 0, targetThreadsResolved);
    }

    private static void ObserveTransition(TraceProcessingSchedule schedule, IProcess target,
        ILookup<int, TraceProcessingSchedule.Thread> targetThreads, int? threadId, IProcess? process,
        IThread? thread, TraceTimestamp timestamp, int cpu, TraceProcessingSchedule.TransitionKind kind)
    {
        if (!ForTarget(process, thread, target))
        {
            if (process is null && thread?.Process is null && threadId is { } id && targetThreads.Contains(id))
            {
                TraceProcessingSchedule.Instant? time = Instant(timestamp);
                if (time is null || targetThreads[id].Any(lifetime => lifetime.Contains(time.Value.UtcTicks)))
                {
                    schedule.ObserveUnattributed(time);
                }
            }

            return;
        }

        TraceProcessingSchedule.Instant? instant = Instant(timestamp);
        if (Thread(thread) is { } identity)
        {
            schedule.ObserveTransition(identity, instant, cpu, kind);
        }
        else
        {
            schedule.ObserveUnattributed(instant);
        }
    }

    private static bool ValidSwitchIn(IContextSwitchIn? entry, ICpuTimeSlice slice, IProcess target) =>
        entry is not null && ForTarget(entry.Process, entry.Thread, target) &&
        Thread(entry.Thread) == Thread(slice.Thread) && entry.ContextSwitch.Processor == slice.Processor &&
        Instant(entry.ContextSwitch.Timestamp) == Instant(slice.StartTime);

    private static bool ValidSwitchOut(IContextSwitchOut? entry, ICpuTimeSlice slice, IProcess target) =>
        entry is not null && ForTarget(entry.Process, entry.Thread, target) &&
        Thread(entry.Thread) == Thread(slice.Thread) && entry.ContextSwitch.Processor == slice.Processor &&
        Instant(entry.ContextSwitch.Timestamp) == Instant(slice.StopTime);

    private static bool ForTarget(IProcess? process, IThread? thread, IProcess target) =>
        MicrosoftTraceProcessing.SameLifetime(process ?? thread?.Process, target) &&
        (thread?.Process is not { } owner || MicrosoftTraceProcessing.SameLifetime(owner, target));

    private static TraceProcessingSchedule.Thread? Thread(IThread? thread)
    {
        if (thread is not { Id: > 0 })
        {
            return null;
        }

        long? start = MicrosoftTraceProcessing.UtcTicks(thread.CreateTime);
        long? stop = MicrosoftTraceProcessing.UtcTicks(thread.ExitTime);
        return start is not null || stop is not null ? new(thread.Id, start, stop) : null;
    }

    private static TraceProcessingSchedule.Instant? Instant(TraceTimestamp time) => time.HasValue
        ? new(time.DateTimeOffset.UtcTicks, time.RelativeTimestamp.Nanoseconds) : null;
}
