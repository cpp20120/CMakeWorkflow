namespace CMakeWorkflow.Profiling.Analysis;

// The scheduler command appends this bounded section after the v1 CPU records.
internal static class TraceProcessingScheduleProtocol
{
    internal const string Command = "--traceprocessing-scheduler-v1";
    internal const string Capability = "traceprocessing-scheduler-v1";
    internal const string EnvironmentVariable = "CMAKEWORKFLOW_ETW_SCHEDULER";
    internal const string OptIn = "traceprocessing";
    internal const long MaximumSectionBytes = 3 * 1024 * 1024;
    private const int Magic = 0x31535443; // CTS1

    internal static void Write(BinaryWriter writer, TraceProcessingSchedule.Result result)
    {
        writer.Write(Magic);
        writer.Write(result.HasSwitches);
        writer.Write(result.HasReadyEvents);
        writer.Write(result.TargetThreadsResolved);
        writer.Write(result.Unattributed);
        WriteMetrics(writer, result.Totals);
        writer.Write(result.OmittedThreads);
        writer.Write(result.Threads.Count);
        foreach (TraceProcessingSchedule.ThreadRow row in result.Threads)
        {
            WriteThread(writer, row.Thread);
            WriteMetrics(writer, row.Metrics);
        }

        writer.Write(result.OmittedTransitions);
        writer.Write(result.Timeline.Count);
        foreach (TraceProcessingSchedule.Transition transition in result.Timeline)
        {
            WriteThread(writer, transition.Thread);
            writer.Write(transition.Time.UtcTicks);
            writer.Write(transition.Time.Nanoseconds);
            writer.Write(transition.Cpu);
            writer.Write((byte)transition.Kind);
        }
    }

    internal static TraceProcessingSchedule.Result Read(BinaryReader reader, TraceProcessingSchedule.Window window)
    {
        if (reader.BaseStream.Position > TraceProcessingProtocol.MaximumBytes ||
            (reader.BaseStream.Length - reader.BaseStream.Position > MaximumSectionBytes) ||
            reader.ReadInt32() != Magic)
        {
            throw new InvalidDataException("Invalid TraceProcessing scheduler response header.");
        }

        bool hasSwitches = reader.ReadBoolean();
        bool hasReadyEvents = reader.ReadBoolean();
        bool targetThreadsResolved = reader.ReadBoolean();
        long unattributed = ReadNonnegative(reader);
        TraceProcessingSchedule.Metrics totals = ReadMetrics(reader);
        long omittedThreads = ReadNonnegative(reader);
        int threadCount = ReadCount(reader, TraceProcessingSchedule.MaximumThreadRows);
        TraceProcessingSchedule.ThreadRow[] threads = new TraceProcessingSchedule.ThreadRow[threadCount];
        for (int i = 0; i < threads.Length; i++)
        {
            threads[i] = new(ReadThread(reader), ReadMetrics(reader));
        }

        long omittedTransitions = ReadNonnegative(reader);
        int transitionCount = ReadCount(reader, TraceProcessingSchedule.MaximumTimelineRows);
        TraceProcessingSchedule.Transition[] timeline = new TraceProcessingSchedule.Transition[transitionCount];
        for (int i = 0; i < timeline.Length; i++)
        {
            TraceProcessingSchedule.Thread thread = ReadThread(reader);
            TraceProcessingSchedule.Instant time = new(ReadUtc(reader), reader.ReadInt64());
            int cpu = reader.ReadInt32();
            TraceProcessingSchedule.TransitionKind kind = (TraceProcessingSchedule.TransitionKind)reader.ReadByte();
            if (!Enum.IsDefined(kind) || !thread.Contains(time.UtcTicks) || !window.Contains(time.UtcTicks))
            {
                throw new InvalidDataException("Invalid scheduler transition.");
            }

            timeline[i] = new(thread, time, cpu, kind);
        }

        return new(hasSwitches, hasReadyEvents, targetThreadsResolved, unattributed, totals, threads, omittedThreads,
            timeline,
            omittedTransitions);
    }

    private static void WriteMetrics(BinaryWriter writer, TraceProcessingSchedule.Metrics data)
    {
        writer.Write(data.In);
        writer.Write(data.Out);
        writer.Write(data.Ready);
        writer.Write(data.RunningIntervals);
        writer.Write(data.RunningNanoseconds);
        writer.Write(data.ReadyIntervals);
        writer.Write(data.ReadyNanoseconds);
        writer.Write(data.MaxReadyNanoseconds);
        writer.Write(data.IncompleteRunning);
        writer.Write(data.IncompleteReady);
    }

    private static TraceProcessingSchedule.Metrics ReadMetrics(BinaryReader reader) => new(
        ReadNonnegative(reader), ReadNonnegative(reader), ReadNonnegative(reader), ReadNonnegative(reader),
        ReadNonnegative(reader), ReadNonnegative(reader), ReadNonnegative(reader), ReadNonnegative(reader),
        ReadNonnegative(reader), ReadNonnegative(reader));

    private static void WriteThread(BinaryWriter writer, TraceProcessingSchedule.Thread thread)
    {
        writer.Write(thread.Id);
        writer.Write(thread.Started ?? -1);
        writer.Write(thread.Finished ?? -1);
    }

    private static TraceProcessingSchedule.Thread ReadThread(BinaryReader reader)
    {
        int id = reader.ReadInt32();
        long start = ReadUtc(reader, optional: true);
        long stop = ReadUtc(reader, optional: true);
        return (id > 0) && (stop == -1 || stop >= start)
            ? new(id, start == -1 ? null : start, stop == -1 ? null : stop)
            : throw new InvalidDataException("Invalid scheduler thread lifetime.");
    }

    private static long ReadUtc(BinaryReader reader, bool optional = false)
    {
        long value = reader.ReadInt64();
        return value >= (optional ? -1 : 0) && value <= DateTimeOffset.MaxValue.UtcTicks
            ? value
            : throw new InvalidDataException("Invalid scheduler UTC timestamp.");
    }

    private static int ReadCount(BinaryReader reader, int limit)
    {
        int value = reader.ReadInt32();
        return value >= 0 && value <= limit
            ? value
            : throw new InvalidDataException("Invalid scheduler response count.");
    }

    private static long ReadNonnegative(BinaryReader reader)
    {
        long value = reader.ReadInt64();
        return value >= 0 ? value : throw new InvalidDataException("Invalid scheduler measurement.");
    }
}