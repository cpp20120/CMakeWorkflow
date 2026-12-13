using static CMakeWorkflow.Profiling.Analysis.LinuxSchedulerReconstruction;

namespace CMakeWorkflow.Profiling.Analysis;

internal static class LttngSchedulingProtocol
{
    internal const string Command = "--ctf-scheduler-v1";
    internal const string Capability = "ctf-scheduler-v1";
    private const int Magic = 0x3153434c;
    private const int MaximumRows = 10_000;

    internal static void Write(BinaryWriter writer, Result value)
    {
        writer.Write(Magic);
        writer.Write(value.Switches);
        writer.Write(value.Wakeups);
        writer.Write(value.LossRecords);
        writer.Write(value.RejectedRecords);
        writer.Write(value.Unattributed);
        writer.Write(value.Incomplete);
        writer.Write(value.Unsafe);
        writer.Write(value.SwitchSource);
        writer.Write(value.WakeSource);
        writer.Write(value.OmittedIntervals);
        writer.Write(value.OmittedLifetimes);
        writer.Write(value.TargetGenerations);
        WriteRows(writer, value.Totals, WriteTotals);
        WriteRows(writer, value.TargetTotals, WriteTotals);
        WriteRows(writer, value.Intervals, static (w, i) =>
        {
            w.Write(i.Pid);
            w.Write(i.Tid);
            w.Write(i.Generation);
            w.Write((byte)i.Kind);
            w.Write(i.Start);
            w.Write(i.End);
        });
        WriteRows(writer, value.Tasks, static (w, i) =>
        {
            w.Write(i.Pid);
            w.Write(i.Tid);
            w.Write(i.Generation);
            w.Write(i.ProcessGeneration ?? 0);
            w.Write(i.Start ?? -1);
            w.Write(i.Exit ?? -1);
            w.Write(i.Superseded ?? -1);
            w.Write(i.ExecBoundary);
        });
        WriteRows(writer, value.Processes, static (w, i) =>
        {
            w.Write(i.Pid);
            w.Write(i.Generation);
            w.Write(i.Start ?? -1);
            w.Write(i.LeaderExit ?? -1);
            w.Write(i.Superseded ?? -1);
        });
    }

    internal static Result Read(BinaryReader reader)
    {
        if (reader.BaseStream.Length > 2 * 1024 * 1024 || reader.ReadInt32() != Magic)
        {
            throw new InvalidDataException("Invalid LTTng scheduling response.");
        }

        long switches = Count(reader),
            wakeups = Count(reader),
            lost = Count(reader),
            rejected = Count(reader),
            unattributed = Count(reader),
            incomplete = Count(reader);
        bool unsafeIntervals = reader.ReadBoolean(),
            haveSwitches = reader.ReadBoolean(),
            haveWakeups = reader.ReadBoolean();
        long omittedIntervals = Count(reader), omittedLifetimes = Count(reader), targetGenerations = Count(reader);
        Totals[] totals = ReadRows(reader, ReadTotals, 4);
        Totals[] target = ReadRows(reader, ReadTotals, 4);
        Interval[] intervals = ReadRows(reader, ReadInterval);
        TaskRow[] tasks = ReadRows(reader, static r => new TaskRow(Positive(r), Positive(r), Positive(r),
            OptionalGeneration(r), Timestamp(r), Timestamp(r), Timestamp(r), r.ReadBoolean()));
        ProcessRow[] processes = ReadRows(reader, static r => new ProcessRow(Positive(r), Positive(r),
            Timestamp(r), Timestamp(r), Timestamp(r)));
        bool valid = reader.BaseStream.Position == reader.BaseStream.Length && totals.Length == 4 && target.Length == 4
                     && (!unsafeIntervals || (intervals.Length == 0 && totals.All(row => row.Count == 0)))
                     && totals.Sum(row => row.Count) == intervals.LongLength + omittedIntervals
                     && !target
                         .Where((row, i) => row.Count > totals[i].Count || row.Nanoseconds > totals[i].Nanoseconds)
                         .Any();
        return valid
            ? new(switches, wakeups, lost, rejected, unattributed, incomplete, unsafeIntervals, haveSwitches,
                haveWakeups, totals, intervals, tasks, processes, omittedIntervals, omittedLifetimes, targetGenerations,
                target)
            : throw new InvalidDataException("Inconsistent LTTng scheduling response.");
    }

    private static void WriteRows<T>(BinaryWriter writer, T[] rows, Action<BinaryWriter, T> write)
    {
        writer.Write(rows.Length);
        foreach (T row in rows)
        {
            write(writer, row);
        }
    }

    private static T[] ReadRows<T>(BinaryReader reader, Func<BinaryReader, T> read, int limit = MaximumRows)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > limit)
        {
            throw new InvalidDataException("Invalid LTTng projection length.");
        }

        T[] result = new T[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = read(reader);
        }

        return result;
    }

    private static void WriteTotals(BinaryWriter writer, Totals value)
    {
        writer.Write(value.Count);
        writer.Write(value.Nanoseconds);
        writer.Write(value.Maximum);
    }

    private static Totals ReadTotals(BinaryReader reader)
    {
        long count = Count(reader), sum = Count(reader), maximum = Count(reader);
        return maximum <= sum && (count != 0 || sum == 0)
            ? new(count, sum, maximum)
            : throw new InvalidDataException("Invalid LTTng scheduler totals.");
    }

    private static Interval ReadInterval(BinaryReader reader)
    {
        int pid = Positive(reader), tid = Positive(reader), generation = Positive(reader);
        Kind kind = (Kind)reader.ReadByte();
        long start = Count(reader), end = Count(reader);
        return kind <= Kind.WakeupLatency && SchedulerInterval.TryDuration(start, end, out _)
            ? new(pid, tid, generation, kind, start, end)
            : throw new InvalidDataException("Invalid LTTng interval.");
    }

    private static long Count(BinaryReader reader) => reader.ReadInt64() is >= 0 and var value
        ? value
        : throw new InvalidDataException("Invalid LTTng scheduler count.");

    private static int Positive(BinaryReader reader) => reader.ReadInt32() is > 0 and var value
        ? value
        : throw new InvalidDataException("Invalid LTTng identity.");

    private static int? OptionalGeneration(BinaryReader reader) => reader.ReadInt32() switch
    {
        0 => null,
        > 0 and var value => value,
        _ => throw new InvalidDataException("Invalid LTTng generation.")
    };

    private static long? Timestamp(BinaryReader reader) => reader.ReadInt64() switch
    {
        -1 => null,
        >= 0 and var value => value,
        _ => throw new InvalidDataException("Invalid LTTng timestamp.")
    };
}