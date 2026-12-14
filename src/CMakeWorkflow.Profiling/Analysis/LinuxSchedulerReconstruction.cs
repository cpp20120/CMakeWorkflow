namespace CMakeWorkflow.Profiling.Analysis;

internal sealed class LinuxSchedulerReconstruction(int? targetPid = null)
{
    private const int ProjectionLimit = 10_000;

    internal enum Kind
    {
        Running,
        Ready,
        Blocked,
        WakeupLatency
    }

    internal enum SwitchOut
    {
        Unknown,
        Runnable,
        Sleeping
    }

    internal readonly record struct Interval(int Pid, int Tid, int Generation, Kind Kind, long Start, long End);

    internal readonly record struct Totals(long Count, long Nanoseconds, long Maximum);

    internal sealed record Result(
        long Switches,
        long Wakeups,
        long LossRecords,
        long RejectedRecords,
        long Unattributed,
        long Incomplete,
        bool Unsafe,
        bool SwitchSource,
        bool WakeSource,
        Totals[] Totals,
        Interval[] Intervals,
        TaskRow[] Tasks,
        ProcessRow[] Processes,
        long OmittedIntervals,
        long OmittedLifetimes,
        long TargetGenerations,
        Totals[] TargetTotals);

    internal readonly record struct TaskRow(
        int Pid,
        int Tid,
        int Generation,
        int? ProcessGeneration,
        long? Start,
        long? Exit,
        long? Superseded,
        bool ExecBoundary);

    internal readonly record struct ProcessRow(
        int Pid,
        int Generation,
        long? Start,
        long? LeaderExit,
        long? Superseded);

    private readonly Dictionary<int, TaskState> live = [];
    private readonly Dictionary<int, ProcessState> process = [];
    private readonly Dictionary<int, TaskState> cpuRunning = [];
    private readonly List<TaskState> tasks = [];
    private readonly List<ProcessState> processes = [];
    private readonly List<Interval> intervals = [];
    private readonly Totals[] totals = new Totals[4];
    private readonly Totals[] targetTotals = new Totals[4];
    private int sequence;
    private long observedIntervals, omittedLifetimes, switches, wakeups, missing, incomplete, loss, rejected, lastTime;
    private bool unsafeClock, commonClock, capped, hasSwitch, hasWake;
    private long targetGenerations;

    internal void Providers(bool @switch, bool wake)
    {
        hasSwitch |= @switch;
        hasWake |= wake;
    }

    internal void MarkUnsafeClock() => unsafeClock = true;
    internal void UseCommonClock() => commonClock = true;
    internal void ObserveLost() => loss++;
    internal void ObserveRejected() => rejected++;

    internal void ObserveIdentity(int pid, int tid, long time)
    {
        if (pid > 0 && tid > 0 && (!live.TryGetValue(tid, out TaskState? current) || current.Pid != pid))
        {
            Start(pid, tid, time, exec: false, snapshot: true);
        }
    }

    internal void ExitThread(int tid, long time)
    {
        if (live.TryGetValue(tid, out TaskState? task))
        {
            Exit(task.Pid, tid, time);
        }
    }

    internal void Start(int pid, int tid, long time, bool exec, bool snapshot = false)
    {
        Ordered(time);
        if (pid <= 0 || tid <= 0)
        {
            ObserveRejected();
            return;
        }

        if (live.TryGetValue(tid, out TaskState? current))
        {
            if (current.Pid == pid && current.ObservedStart == time && current.ExecBoundary == exec)
            {
                return;
            }

            Retire(current, time, exited: false);
        }

        bool newProcess = snapshot
            ? !process.TryGetValue(pid, out ProcessState? existing) || (pid == tid && existing.LeaderExit is not null)
            : pid == tid;
        if (!exec && newProcess)
        {
            if (process.Count >= 100_000 && !process.ContainsKey(pid))
            {
                capped = true;
                return;
            }

            if (process.TryGetValue(pid, out ProcessState? previous))
            {
                previous.Superseded = time;
                foreach (TaskState task in previous.Members.ToArray())
                {
                    Retire(task, time, exited: false);
                }
            }

            ProcessState created = new(pid, ++sequence, time == 0 || snapshot ? null : time);
            process[pid] = created;
            Retain(processes, created);
            if (pid == targetPid)
            {
                targetGenerations++;
            }
        }

        if (live.Count >= 100_000)
        {
            capped = true;
            return;
        }

        ProcessState? owner = process.GetValueOrDefault(pid);
        if (owner is { LeaderExit: not null, Members.Count: 0 })
        {
            owner = null;
        }

        TaskState state = new(pid, tid, ++sequence, time, exec, owner, snapshot);
        live[tid] = state;
        _ = state.Process?.Members.Add(state);
        Retain(tasks, state);
    }

    internal void Exit(int pid, int tid, long time)
    {
        Ordered(time);
        if (live.TryGetValue(tid, out TaskState? task) && task.Pid == pid)
        {
            if (pid == tid && task.Process is { } group)
            {
                group.LeaderExit = time;
            }

            Retire(task, time, exited: true);
        }
    }

    internal void Switch(int cpu, int previous, int next, SwitchOut disposition, long time)
    {
        Ordered(time);
        hasSwitch = true;
        switches++;
        TaskState? outgoing = Find(previous);
        if (cpuRunning.Remove(cpu, out TaskState? running))
        {
            if (ReferenceEquals(running, outgoing) && running.RunStart is long start)
            {
                Record(running, Kind.Running, start, time);
                running.RunStart = null;
            }
            else
            {
                Invalidate(running);
                incomplete++;
            }
        }
        else if (outgoing is not null)
        {
            incomplete++;
        }

        if (outgoing is not null)
        {
            if (outgoing.RunStart is not null)
            {
                Invalidate(outgoing);
            }

            if (outgoing.Wait is not null)
            {
                incomplete++;
            }

            outgoing.Wait = disposition switch
            {
                SwitchOut.Runnable => new(Kind.Ready, time, cpu, false),
                SwitchOut.Sleeping => new(Kind.Blocked, time, cpu, false),
                SwitchOut.Unknown => null,
                _ => throw new ArgumentOutOfRangeException(nameof(disposition))
            };
        }

        TaskState? incoming = Find(next);
        if (incoming is null)
        {
            return;
        }

        if (incoming.RunStart is not null)
        {
            Invalidate(incoming);
            incomplete++;
        }

        if (incoming.Wait is { } wait)
        {
            if (wait.Kind == Kind.Ready && (commonClock || wait.Cpu == cpu))
            {
                Record(incoming, Kind.Ready, wait.Start, time);
                if (wait.Wakeup)
                {
                    Record(incoming, Kind.WakeupLatency, wait.Start, time);
                }
            }
            else
            {
                incomplete++;
            }
        }

        incoming.Wait = null;
        incoming.RunStart = time;
        incoming.Cpu = cpu;
        cpuRunning[cpu] = incoming;
    }

    internal void Wake(int tid, int? cpu, long time)
    {
        Ordered(time);
        hasWake = true;
        wakeups++;
        TaskState? task = Find(tid);
        if (task is null)
        {
            return;
        }

        if (task.RunStart is not null || task.Wait is { Kind: Kind.Ready })
        {
            incomplete++;
            task.Wait = null;
            return;
        }

        if (task.Wait is { Kind: Kind.Blocked } blocked)
        {
            if (commonClock || blocked.Cpu == cpu)
            {
                Record(task, Kind.Blocked, blocked.Start, time);
            }
            else
            {
                incomplete++;
            }
        }

        task.Wait = new(Kind.Ready, time, cpu, true);
    }

    internal Result Complete(bool externalLoss)
    {
        long open = live.Values.Sum(task => (task.RunStart.HasValue ? 1L : 0) + (task.Wait.HasValue ? 1 : 0));
        bool unsafeIntervals = externalLoss || unsafeClock || capped || loss > 0 || rejected > 0;
        return new(switches, wakeups, loss, rejected, missing, incomplete + open, unsafeIntervals, hasSwitch, hasWake,
            unsafeIntervals ? new Totals[4] : totals, unsafeIntervals ? [] : [.. intervals],
            [
                .. tasks.Select(task => new TaskRow(task.Pid, task.Tid, task.Generation, task.Process?.Generation,
                    task.ObservedStart == 0 || task.ExecBoundary || task.Snapshot ? null : task.ObservedStart,
                    task.Exit, task.Superseded, task.ExecBoundary))
            ],
            [
                .. processes.Select(group =>
                    new ProcessRow(group.Pid, group.Generation, group.Start, group.LeaderExit, group.Superseded))
            ],
            unsafeIntervals ? 0 : observedIntervals - intervals.Count, omittedLifetimes, targetGenerations,
            unsafeIntervals || targetGenerations != 1 ? new Totals[4] : targetTotals);
    }

    private void Ordered(long time)
    {
        unsafeClock |= time < lastTime;
        lastTime = Math.Max(lastTime, time);
    }

    private TaskState? Find(int tid)
    {
        TaskState? task = live.GetValueOrDefault(tid);
        if (tid != 0 && task is null)
        {
            missing++;
        }

        return task;
    }

    private void Retire(TaskState task, long time, bool exited)
    {
        incomplete += (task.RunStart.HasValue ? 1L : 0) + (task.Wait.HasValue ? 1 : 0);
        Invalidate(task);
        _ = live.Remove(task.Tid);
        _ = task.Process?.Members.Remove(task);
        if (exited)
        {
            task.Exit = time;
        }
        else
        {
            task.Superseded = time;
        }
    }

    private void Invalidate(TaskState task)
    {
        if (task.RunStart.HasValue)
        {
            _ = cpuRunning.Remove(task.Cpu);
        }

        task.RunStart = null;
        task.Wait = null;
    }

    private void Record(TaskState task, Kind kind, long start, long end)
    {
        if (start < task.ObservedStart || !SchedulerInterval.TryDuration(start, end, out long duration))
        {
            incomplete++;
            return;
        }

        Totals current = totals[(int)kind];
        totals[(int)kind] = new(current.Count + 1, checked(current.Nanoseconds + duration),
            Math.Max(current.Maximum, duration));
        if (task.Pid == targetPid && task.Process is not null)
        {
            Totals target = targetTotals[(int)kind];
            targetTotals[(int)kind] = new(target.Count + 1, checked(target.Nanoseconds + duration),
                Math.Max(target.Maximum, duration));
        }

        observedIntervals++;
        if (intervals.Count < ProjectionLimit)
        {
            intervals.Add(new(task.Pid, task.Tid, task.Generation, kind, start, end));
        }
    }

    private void Retain<T>(List<T> rows, T item)
    {
        if (rows.Count < ProjectionLimit)
        {
            rows.Add(item);
        }
        else
        {
            omittedLifetimes++;
        }
    }

    private readonly record struct Waiting(Kind Kind, long Start, int? Cpu, bool Wakeup);

    private sealed class ProcessState(int pid, int generation, long? start)
    {
        internal int Pid { get; } = pid;
        internal int Generation { get; } = generation;
        internal long? Start { get; } = start;
        internal long? LeaderExit { get; set; }
        internal long? Superseded { get; set; }
        internal HashSet<TaskState> Members { get; } = [];
    }

    private sealed class TaskState(
        int pid,
        int tid,
        int generation,
        long observedStart,
        bool execBoundary,
        ProcessState? owner,
        bool snapshot)
    {
        internal int Pid { get; } = pid;
        internal int Tid { get; } = tid;
        internal int Generation { get; } = generation;
        internal long ObservedStart { get; } = observedStart;
        internal bool ExecBoundary { get; } = execBoundary;
        internal bool Snapshot { get; } = snapshot;
        internal ProcessState? Process { get; } = owner;
        internal int Cpu { get; set; }
        internal long? RunStart { get; set; }
        internal long? Exit { get; set; }
        internal long? Superseded { get; set; }
        internal Waiting? Wait { get; set; }
    }
}