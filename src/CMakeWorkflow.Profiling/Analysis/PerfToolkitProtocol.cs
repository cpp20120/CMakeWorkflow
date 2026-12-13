namespace CMakeWorkflow.Profiling.Analysis;

internal static class PerfToolkitProtocol
{
    internal const string Command = "--perfdata-v1";
    internal const string Capability = "perfdata-v1";
    internal const string AnalysisCommand = "--perfdata-v2";
    internal const string AnalysisCapability = "perfdata-v2";
    internal const int MaximumSamples = 10_000;
    internal const int MaximumFrames = 96;
    internal const string EngineVersion = "1.3.14";
    internal const string Plugin = "Microsoft.Performance.Toolkit.Plugins.PerfDataExtension";
    internal const string PluginVersion = "0.2.0";
    private const int Magic = 0x31545043; // CPT1
    private const int ResponseBytes = (sizeof(int) * 2) + (sizeof(long) * 2);
    private const int AnalysisMagic = 0x32545043; // CPT2

    internal readonly record struct Result(int GenericEventRows, long ProcessingMilliseconds, long PeakRssBytes);

    internal enum CpuEvent : byte
    {
        Cycles = 1,
        ReferenceCycles,
        CpuClock,
        TaskClock
    }

    internal readonly record struct Sample(
        CpuEvent Event,
        uint? Pid,
        uint? Tid,
        uint? Cpu,
        ulong? Nanoseconds,
        ulong? Ip,
        ulong? Period,
        bool OfflineUnwindRequested,
        int OmittedFrames,
        ulong[] Callchain);

    internal readonly record struct ScheduleCount(bool Configured, long Decoded, long Cooked);

    internal enum ScheduleEvent : byte
    {
        Switch,
        Wakeup,
        NewWakeup
    }

    internal readonly record struct ScheduleRow(
        ScheduleEvent Event,
        ulong? Nanoseconds,
        uint? Cpu,
        uint? EmitterTid,
        uint? PreviousTid,
        uint? NextTid,
        uint? WokenTid,
        uint? TargetCpu);

    internal sealed record Analysis(
        Result Generic,
        bool ReachedEndOfFile,
        long LossRecords,
        long RejectedSamples,
        long? CpuSamples,
        long AttributedSamples,
        long SamplesWithCallchains,
        long OfflineUnwindSamples,
        ScheduleCount Switches,
        ScheduleCount Wakeups,
        ScheduleCount NewWakeups,
        Sample[] Samples,
        ScheduleRow[] Schedule);

    internal static void Write(BinaryWriter writer, Result result)
    {
        writer.Write(Magic);
        writer.Write(result.GenericEventRows);
        writer.Write(result.ProcessingMilliseconds);
        writer.Write(result.PeakRssBytes);
    }

    internal static Result Read(BinaryReader reader)
    {
        if (reader.BaseStream.Length != ResponseBytes || reader.ReadInt32() != Magic)
        {
            throw new InvalidDataException("Invalid Perf Toolkit v1 response.");
        }

        Result result = new(reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt64());
        return result.GenericEventRows >= 0 && result.ProcessingMilliseconds >= 0 && result.PeakRssBytes >= 0
            ? result
            : throw new InvalidDataException("Invalid Perf Toolkit result values.");
    }

    internal static void WriteAnalysis(BinaryWriter writer, Analysis analysis)
    {
        writer.Write(AnalysisMagic);
        writer.Write(analysis.Generic.GenericEventRows);
        writer.Write(analysis.Generic.ProcessingMilliseconds);
        writer.Write(analysis.Generic.PeakRssBytes);
        writer.Write(analysis.ReachedEndOfFile);
        writer.Write(analysis.LossRecords);
        writer.Write(analysis.RejectedSamples);
        writer.Write(analysis.CpuSamples ?? -1);
        writer.Write(analysis.AttributedSamples);
        writer.Write(analysis.SamplesWithCallchains);
        writer.Write(analysis.OfflineUnwindSamples);
        WriteSchedule(writer, analysis.Switches);
        WriteSchedule(writer, analysis.Wakeups);
        WriteSchedule(writer, analysis.NewWakeups);
        writer.Write(analysis.Samples.Length);
        foreach (Sample sample in analysis.Samples)
        {
            writer.Write((byte)sample.Event);
            WriteOptional(writer, sample.Pid);
            WriteOptional(writer, sample.Tid);
            WriteOptional(writer, sample.Cpu);
            WriteOptional(writer, sample.Nanoseconds);
            WriteOptional(writer, sample.Ip);
            WriteOptional(writer, sample.Period);
            writer.Write(sample.OfflineUnwindRequested);
            writer.Write(sample.OmittedFrames);
            writer.Write(sample.Callchain.Length);
            foreach (ulong entry in sample.Callchain)
            {
                writer.Write(entry);
            }
        }

        writer.Write(analysis.Schedule.Length);
        foreach (ScheduleRow row in analysis.Schedule)
        {
            writer.Write((byte)row.Event);
            WriteOptional(writer, row.Nanoseconds);
            WriteOptional(writer, row.Cpu);
            WriteOptional(writer, row.EmitterTid);
            WriteOptional(writer, row.PreviousTid);
            WriteOptional(writer, row.NextTid);
            WriteOptional(writer, row.WokenTid);
            WriteOptional(writer, row.TargetCpu);
        }
    }

    internal static Analysis ReadAnalysis(BinaryReader reader, CancellationToken ct)
    {
        if (reader.BaseStream.Length > 10 * 1024 * 1024 || reader.ReadInt32() != AnalysisMagic)
        {
            throw new InvalidDataException("Invalid Perf Toolkit v2 response.");
        }

        Result generic = new(reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt64());
        bool reachedEndOfFile = reader.ReadBoolean();
        long loss = reader.ReadInt64();
        long rejected = reader.ReadInt64();
        long cpu = reader.ReadInt64();
        long attributed = reader.ReadInt64();
        long callchains = reader.ReadInt64();
        long offlineUnwind = reader.ReadInt64();
        ScheduleCount switches = ReadSchedule(reader);
        ScheduleCount wakeups = ReadSchedule(reader);
        ScheduleCount newWakeups = ReadSchedule(reader);
        int rows = reader.ReadInt32();
        long observed = Math.Max(0, cpu);
        if (generic.GenericEventRows < 0 || generic.ProcessingMilliseconds < 0 || generic.PeakRssBytes < 0
            || loss < 0 || rejected < 0 || cpu < -1 || attributed < 0 || attributed > observed
            || callchains < 0 || callchains > observed || offlineUnwind < 0 || offlineUnwind > observed
            || rows != Math.Min(observed, MaximumSamples))
        {
            throw new InvalidDataException("Invalid Perf Toolkit analytical counts.");
        }

        Sample[] samples = new Sample[rows];
        for (int i = 0; i < samples.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            CpuEvent kind = (CpuEvent)reader.ReadByte();
            uint? pid = ReadIdentity(reader);
            uint? tid = ReadIdentity(reader);
            uint? processor = ReadIdentity(reader);
            ulong? stamp = ReadOptional(reader);
            ulong? ip = ReadOptional(reader);
            ulong? period = ReadOptional(reader);
            bool unwind = reader.ReadBoolean();
            int omitted = reader.ReadInt32();
            int frames = reader.ReadInt32();
            if (kind is < CpuEvent.Cycles or > CpuEvent.TaskClock || omitted is < 0 or > 8191
                                                                  || frames is < 0 or > MaximumFrames)
            {
                throw new InvalidDataException("Invalid Perf Toolkit analytical sample.");
            }

            ulong[] entries = new ulong[frames];
            for (int frame = 0; frame < entries.Length; frame++)
            {
                entries[frame] = reader.ReadUInt64();
            }

            samples[i] = new(kind, pid, tid, processor, stamp, ip, period, unwind, omitted, entries);
        }

        long scheduleTotal = switches.Cooked + wakeups.Cooked + newWakeups.Cooked;
        int scheduleRows = reader.ReadInt32();
        if (scheduleTotal < 0 || scheduleTotal > generic.GenericEventRows ||
            scheduleRows != Math.Min(scheduleTotal, MaximumSamples))
        {
            throw new InvalidDataException("Invalid Perf Toolkit scheduling row count.");
        }

        ScheduleRow[] schedule = new ScheduleRow[scheduleRows];
        for (int i = 0; i < schedule.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            ScheduleEvent kind = (ScheduleEvent)reader.ReadByte();
            if (kind is < ScheduleEvent.Switch or > ScheduleEvent.NewWakeup)
            {
                throw new InvalidDataException("Invalid Perf Toolkit scheduling event.");
            }

            schedule[i] = new(kind, ReadOptional(reader), ReadIdentity(reader), ReadIdentity(reader),
                ReadIdentity(reader), ReadIdentity(reader), ReadIdentity(reader), ReadIdentity(reader));
        }

        return reader.BaseStream.Position == reader.BaseStream.Length
            ? new(generic, reachedEndOfFile, loss, rejected, cpu < 0 ? null : cpu, attributed, callchains,
                offlineUnwind, switches, wakeups, newWakeups, samples, schedule)
            : throw new InvalidDataException("Unexpected bytes after the Perf Toolkit analytical response.");
    }

    private static void WriteSchedule(BinaryWriter writer, ScheduleCount count)
    {
        writer.Write(count.Configured);
        writer.Write(count.Decoded);
        writer.Write(count.Cooked);
    }

    private static ScheduleCount ReadSchedule(BinaryReader reader)
    {
        bool configured = reader.ReadBoolean();
        long decoded = reader.ReadInt64();
        long cooked = reader.ReadInt64();
        return decoded >= 0 && cooked >= 0
            ? new(configured, decoded, cooked)
            : throw new InvalidDataException("Invalid Perf Toolkit scheduling counts.");
    }

    private static void WriteOptional(BinaryWriter writer, ulong? value)
    {
        writer.Write(value.HasValue);
        if (value is { } number)
        {
            writer.Write(number);
        }
    }

    private static ulong? ReadOptional(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadUInt64() : null;

    private static uint? ReadIdentity(BinaryReader reader) => ReadOptional(reader) switch
    {
        null => null,
        ulong value when value <= uint.MaxValue => (uint)value,
        _ => throw new InvalidDataException("Invalid Perf Toolkit sample identity.")
    };
}