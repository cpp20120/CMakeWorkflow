using CMakeWorkflow.Profiling.Analysis;
using CtfPlayback.FieldValues;
using LTTngCds.CookerData;
using static CMakeWorkflow.Profiling.Analysis.LinuxSchedulerReconstruction;

namespace CMakeWorkflow.PerfToolkitReader;

internal sealed class LttngSchedulerEvents(int? targetPid)
{
    private readonly LinuxSchedulerReconstruction replay = new(targetPid);
    private (string Host, Guid Clock, string Name)? singleClock;

    internal void Observe(LTTngEvent data, LTTngContext context)
    {
        if (context.Domain != "kernel")
        {
            return;
        }

        string name = data.Name;
        bool scheduler = name is "sched_switch" or "sched_wakeup" or "sched_wakeup_new";
        long time = data.Timestamp.ToNanoseconds;
        CtfStructValue? fields = data.Payload;
        CtfStructValue? identity = data.StreamDefinedEventContext;
        bool haveIdentity = TryId(identity, "tid", out int tid) && TryId(identity, "pid", out _);
        if (scheduler || haveIdentity || name is "lttng_statedump_process_state" or "sched_process_fork"
                or "sched_process_exit" or "sched_process_exec")
        {
            ObserveClock(data, context);
        }

        if (name == "sched_process_exec")
        {
            if (haveIdentity && TryId(identity, "pid", out int pid) && pid > 0 && tid > 0
                && TryId(fields, "old_tid", out int oldTid))
            {
                if (oldTid != tid)
                {
                    replay.ExitThread(oldTid, time);
                }

                replay.Start(pid, tid, time, exec: true);
            }
            else
            {
                // An unidentifiable exec may invalidate an otherwise matched TID lifetime.
                replay.ObserveRejected();
            }

            return;
        }

        if (haveIdentity && TryId(identity, "pid", out int emitterPid))
        {
            replay.ObserveIdentity(emitterPid, tid, time);
        }

        switch (name)
        {
            case "lttng_statedump_process_state":
                if (TryId(fields, "pid", out int snapshotPid) && TryId(fields, "tid", out int snapshotTid))
                {
                    replay.ObserveIdentity(snapshotPid, snapshotTid, time);
                }
                break;
            case "sched_process_fork":
                if (TryId(fields, "child_pid", out int childPid) && TryId(fields, "child_tid", out int childTid))
                {
                    replay.Start(childPid, childTid, time, exec: false);
                }
                else
                {
                    replay.ObserveRejected();
                }
                break;
            case "sched_process_exit":
                if (TryId(fields, "tid", out int exitTid))
                {
                    replay.ExitThread(exitTid, time);
                }
                else
                {
                    replay.ObserveRejected();
                }
                break;
            case "sched_switch":
                replay.Providers(@switch: true, wake: false);
                if (context.CurrentCpu <= int.MaxValue && TryId(fields, "prev_tid", out int previous) &&
                    TryId(fields, "next_tid", out int next) && TryInteger(fields, "prev_state", out long state))
                {
                    replay.Switch((int)context.CurrentCpu, previous, next, Disposition(state), time);
                }
                else
                {
                    replay.ObserveRejected();
                }
                break;
            case "sched_wakeup":
            case "sched_wakeup_new":
                replay.Providers(@switch: false, wake: true);
                if (TryInteger(fields, "success", out long success) && success == 0)
                {
                    break;
                }

                if (TryId(fields, "tid", out int wakeTid) && wakeTid > 0)
                {
                    replay.Wake(wakeTid, context.CurrentCpu <= int.MaxValue ? (int)context.CurrentCpu : null, time);
                }
                else
                {
                    replay.ObserveRejected();
                }
                break;
            default:
                break;
        }
    }

    internal Result Complete(bool discardObserved) =>
        replay.Complete(discardObserved) with { LossRecords = discardObserved ? 1 : 0 };

    private void ObserveClock(LTTngEvent data, LTTngContext context)
    {
        CtfTimestamp timestamp = data.CtfTimestamp;
        (string Host, Guid Uuid, string ClockName) clock = (context.HostName, timestamp.ClockDescriptor.Uuid, timestamp.ClockName);
        singleClock ??= clock;
        if (singleClock != clock)
        {
            replay.MarkUnsafeClock();
        }
        else if (clock.Uuid != Guid.Empty && clock.ClockName == "monotonic")
        {
            replay.UseCommonClock();
        }
    }

    private static SwitchOut Disposition(long state) => state switch
    {
        0 => SwitchOut.Runnable,
        1 or 2 => SwitchOut.Sleeping,
        _ => SwitchOut.Unknown
    };

    private static bool TryId(CtfStructValue? fields, string name, out int id)
    {
        bool valid = TryInteger(fields, name, out long value) && value is >= 0 and <= int.MaxValue;
        id = valid ? (int)value : 0;
        return valid;
    }

    private static bool TryInteger(CtfStructValue? fields, string name, out long value)
    {
        value = 0;
        CtfFieldValue? field = null;
        bool present = fields is not null && (fields.FieldsByName.TryGetValue(name, out field) ||
                                               fields.FieldsByName.TryGetValue("_" + name, out field));
        return present && (field switch
        {
            CtfIntegerValue number => number.Value.TryGetInt64(out value),
            CtfEnumValue number => number.IntegerValue.TryGetInt64(out value),
            _ => false
        });
    }
}
