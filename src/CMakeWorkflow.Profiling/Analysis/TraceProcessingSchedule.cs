namespace CMakeWorkflow.Profiling.Analysis;

// The SDK correlates kernel events. This fold applies the capture window and
// lifetime rules to those observations before any projection or aggregation.
internal sealed class TraceProcessingSchedule(TraceProcessingSchedule.Window window)
{
    internal const int MaximumTimelineRows = 10_000;
    internal const int MaximumThreadRows = 20_000;

    internal enum TransitionKind : byte
    {
        Running,
        OffCpu,
        Ready
    }

    internal readonly record struct Window(long Start, long End)
    {
        internal bool Contains(long utcTicks) => utcTicks >= Start && utcTicks <= End;

        internal bool Intersects(long? start, long? stop) =>
            (start is null || start <= End) && (stop is null || stop >= Start);

        internal Window RestrictTo(long? start, long? stop) =>
            new(Math.Max(Start, start ?? Start), Math.Min(End, stop ?? End));
    }

    internal readonly record struct Instant(long UtcTicks, long Nanoseconds);

    internal readonly record struct Thread(int Id, long? Started, long? Finished)
    {
        internal bool Contains(long time) =>
            (Started is null || time >= Started) && (Finished is null || time <= Finished);
    }

    internal readonly record struct Transition(Thread Thread, Instant Time, int Cpu, TransitionKind Kind);

    internal readonly record struct Metrics(
        long In,
        long Out,
        long Ready,
        long RunningIntervals,
        long RunningNanoseconds,
        long ReadyIntervals,
        long ReadyNanoseconds,
        long MaxReadyNanoseconds,
        long IncompleteRunning,
        long IncompleteReady);

    internal readonly record struct ThreadRow(Thread Thread, Metrics Metrics);

    internal sealed record Result(
        bool HasSwitches,
        bool HasReadyEvents,
        bool TargetThreadsResolved,
        long Unattributed,
        Metrics Totals,
        IReadOnlyList<ThreadRow> Threads,
        long OmittedThreads,
        IReadOnlyList<Transition> Timeline,
        long OmittedTransitions);

    private readonly Dictionary<Thread, Counts> threads = [];

    // Keep the earliest transitions when the SDK returns switches and ready events in separate streams.
    private readonly PriorityQueue<Transition, (long Time, long Sequence)> timeline =
        new(Comparer<(long Time, long Sequence)>.Create((left, right) => right.CompareTo(left)));

    private long observedTransitions;
    private long unattributed;

    internal void ObserveUnattributed(Instant? instant)
    {
        if (instant is null || window.Contains(instant.Value.UtcTicks))
        {
            unattributed++;
        }
    }

    internal void ObserveTransition(Thread thread, Instant? instant, int cpu, TransitionKind kind)
    {
        if (instant is not { } time || !window.Contains(time.UtcTicks) || !thread.Contains(time.UtcTicks))
        {
            if (instant is null || window.Contains(instant.Value.UtcTicks))
            {
                unattributed++;
            }

            return;
        }

        Counts counts = ForThread(thread);
        switch (kind)
        {
            case TransitionKind.Running: counts.In++; break;
            case TransitionKind.OffCpu: counts.Out++; break;
            case TransitionKind.Ready: counts.Ready++; break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }

        Transition row = new(thread, time, cpu, kind);
        (long Time, long Sequence) priority = (time.Nanoseconds, observedTransitions++);
        if (timeline.Count < MaximumTimelineRows)
        {
            timeline.Enqueue(row, priority);
        }
        else
        {
            _ = timeline.EnqueueDequeue(row, priority);
        }
    }

    internal void ObserveRunning(Thread thread, Instant? start, Instant? stop, bool matched = true) =>
        ObserveInterval(thread, start, stop, matched, ready: false);

    internal void ObserveReady(Thread thread, Instant? start, Instant? stop, bool matched = true) =>
        ObserveInterval(thread, start, stop, matched, ready: true);

    private void ObserveInterval(Thread thread, Instant? start, Instant? stop, bool matched, bool ready)
    {
        if (!window.Intersects(start?.UtcTicks, stop?.UtcTicks))
        {
            return;
        }

        if (!matched || start is not { } begin || stop is not { } end ||
            !window.Contains(begin.UtcTicks) || !window.Contains(end.UtcTicks) ||
            !thread.Contains(begin.UtcTicks) || !thread.Contains(end.UtcTicks) ||
            begin.UtcTicks > end.UtcTicks ||
            !SchedulerInterval.TryDuration(begin.Nanoseconds, end.Nanoseconds, out long duration))
        {
            ForThread(thread).Reject(ready);
            return;
        }

        ForThread(thread).AddInterval(duration, ready);
    }

    internal Result Complete(bool hasSwitches, bool hasReadyEvents, bool targetThreadsResolved = true)
    {
        List<ThreadRow> rows = [];
        Counts totals = new();
        foreach ((Thread thread, Counts counts) in threads.OrderBy(pair => pair.Key.Id)
                     .ThenBy(pair => pair.Key.Started).ThenBy(pair => pair.Key.Finished))
        {
            if (rows.Count < MaximumThreadRows)
            {
                rows.Add(new(thread, counts.Value));
            }

            totals.Add(counts.Value);
        }

        Transition[] projected = new Transition[timeline.Count];
        for (int i = projected.Length - 1; i >= 0; i--)
        {
            projected[i] = timeline.Dequeue();
        }

        return new(hasSwitches, hasReadyEvents, targetThreadsResolved || rows.Count > 0, unattributed, totals.Value,
            rows, threads.Count - rows.Count, projected, observedTransitions - projected.Length);
    }

    private Counts ForThread(Thread thread)
    {
        if (!threads.TryGetValue(thread, out Counts? counts))
        {
            counts = new();
            threads.Add(thread, counts);
        }

        return counts;
    }

    private sealed class Counts
    {
        internal long In;
        internal long Out;
        internal long Ready;
        private long runningIntervals, running, readyIntervals, ready, maxReady, incompleteRunning, incompleteReady;

        internal Metrics Value => new(In, Out, Ready, runningIntervals, running, readyIntervals, ready, maxReady,
            incompleteRunning, incompleteReady);

        internal void Reject(bool isReady)
        {
            if (isReady)
            {
                incompleteReady++;
            }
            else
            {
                incompleteRunning++;
            }
        }

        internal void AddInterval(long nanoseconds, bool isReady)
        {
            if (isReady)
            {
                readyIntervals++;
                ready = checked(ready + nanoseconds);
                maxReady = Math.Max(maxReady, nanoseconds);
            }
            else
            {
                runningIntervals++;
                running = checked(running + nanoseconds);
            }
        }

        internal void Add(Metrics metrics)
        {
            In += metrics.In;
            Out += metrics.Out;
            Ready += metrics.Ready;
            runningIntervals += metrics.RunningIntervals;
            running = checked(running + metrics.RunningNanoseconds);
            readyIntervals += metrics.ReadyIntervals;
            ready = checked(ready + metrics.ReadyNanoseconds);
            maxReady = Math.Max(maxReady, metrics.MaxReadyNanoseconds);
            incompleteRunning += metrics.IncompleteRunning;
            incompleteReady += metrics.IncompleteReady;
        }
    }
}