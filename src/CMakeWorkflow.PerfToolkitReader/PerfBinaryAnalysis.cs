using Microsoft.LinuxTracepoints.Decode;
using Microsoft.Performance.SDK.Processing;
using Microsoft.Performance.Toolkit.Plugins.PerfDataExtension;
using static CMakeWorkflow.Profiling.Analysis.PerfToolkitProtocol;

namespace CMakeWorkflow.PerfToolkitReader;

internal sealed class PerfBinaryAnalysis
{
    private readonly List<Sample> samples = [];
    private readonly List<ScheduleRow> schedule = [];
    private readonly long[] decodedSchedule = new long[3];
    private readonly long[] cookedSchedule = new long[3];
    private readonly bool[] configuredSchedule = new bool[3];
    private long cpuSamples, attributed, callchains, offlineUnwind, loss, rejected;
    private bool configuredCpu;

    internal bool ReachedEndOfFile { get; private set; }

    internal static PerfBinaryAnalysis Decode(string trace)
    {
        using PerfDataFileReader reader = new();
        if (!reader.OpenFile(trace, PerfDataFileEventOrder.File))
        {
            throw new InvalidDataException("Unable to open binary perf.data.");
        }

        PerfBinaryAnalysis result = new();
        int descriptorCount = reader.EventDescList.Count;
        PerfEventDesc? single = PerfSingleEventSample.FindDescriptor(reader.EventDescList);
        long records = 0;
        bool usedSingleDescriptor = false;
        PerfDataFileResult status;
        while ((status = reader.ReadEvent(out PerfEventBytes bytes)) == PerfDataFileResult.Ok)
        {
            records++;
            if (bytes.Header.Type is PerfEventHeaderType.Lost or PerfEventHeaderType.LostSamples)
            {
                result.loss++;
            }
            else if (bytes.Header.Type == PerfEventHeaderType.Sample)
            {
                PerfDataFileResult decoded = reader.GetSampleEventInfo(bytes, out PerfSampleEventInfo info);
                if (decoded == PerfDataFileResult.Ok)
                {
                    result.ObserveSample(reader, info);
                }
                else if (decoded == PerfDataFileResult.NoData && single is not null
                    && reader.EventDescList.Count == descriptorCount
                    && PerfSingleEventSample.TryDecode(reader, single, bytes, out info))
                {
                    usedSingleDescriptor = true;
                    result.ObserveSample(reader, info);
                }
                else
                {
                    result.rejected++;
                }
            }
        }

        if (usedSingleDescriptor && reader.EventDescList.Count != descriptorCount)
        {
            throw new InvalidDataException("A perf.data file without sample identifiers changed its descriptor set.");
        }

        if (status != PerfDataFileResult.EndOfFile && records == 0)
        {
            throw new InvalidDataException($"Binary perf.data could not be decoded: {status}.");
        }

        result.ReachedEndOfFile = status == PerfDataFileResult.EndOfFile;
        foreach (PerfEventDesc descriptor in reader.EventDescList.Concat(reader.EventDescById.Values))
        {
            result.configuredCpu |= descriptor.Attr.SamplePeriod != 0 && GetCpuEvent(descriptor) is not null;
            if (ScheduleIndex(descriptor) is { } index && !descriptor.Format.IsEmpty)
            {
                result.configuredSchedule[index] = true;
            }
        }

        return result;
    }

    internal void ReadCookedEvents(ProcessedEventData<(PerfDataEvent Event, PerfDataFileInfo File)> events)
    {
        foreach ((PerfDataEvent item, _) in events)
        {
            if (item.Header.Type == PerfEventHeaderType.Sample && ScheduleIndex(item.EventDesc) is { } index)
            {
                cookedSchedule[index]++;
                if (schedule.Count < MaximumSamples)
                {
                    ReadScheduleRow(item, (ScheduleEvent)index);
                }
            }
        }
    }

    internal Analysis ToResult(Result generic)
    {
        bool observedZero = configuredCpu && ReachedEndOfFile && loss == 0 && rejected == 0;
        return new(generic, ReachedEndOfFile, loss, rejected, cpuSamples > 0 || observedZero ? cpuSamples : null,
            attributed, callchains, offlineUnwind, GetSchedule(0), GetSchedule(1), GetSchedule(2), [.. samples], [.. schedule]);
    }

    private ScheduleCount GetSchedule(int index) =>
        new(configuredSchedule[index], decodedSchedule[index], cookedSchedule[index]);

    private void ReadScheduleRow(PerfDataEvent item, ScheduleEvent kind)
    {
        bool isSwitch = kind == ScheduleEvent.Switch;
        ulong? time = item.EventDesc.Attr.SampleType.HasFlag(PerfEventAttrSampleType.Time) ? item.FileRelativeTime : null;
        schedule.Add(new(kind, time, item.Cpu, item.Tid, isSwitch ? ReadField(item, "prev_pid") : null,
            isSwitch ? ReadField(item, "next_pid") : null, isSwitch ? null : ReadField(item, "pid"),
            isSwitch ? null : ReadField(item, "target_cpu")));
    }

    private static uint? ReadField(PerfDataEvent item, string name)
    {
        foreach (PerfFieldFormat field in item.Format.Fields)
        {
            if (field.Name == name)
            {
                PerfItemValue value = field.GetFieldValue(item.RawDataSpan, item.ByteReader);
                int id = value.Metadata.IsScalar && value.Metadata.TypeSize == sizeof(int)
                    && value.Bytes.Length == sizeof(int) ? value.GetI32() : -1;
                return id >= 0 ? (uint)id : null;
            }
        }

        return null;
    }

    private void ObserveSample(PerfDataFileReader reader, in PerfSampleEventInfo info)
    {
        if (ScheduleIndex(info.EventDesc) is { } schedule)
        {
            decodedSchedule[schedule]++;
        }

        if (GetCpuEvent(info.EventDesc) is not { } kind)
        {
            return;
        }

        cpuSamples++;
        PerfEventAttrSampleType fields = info.SampleType;
        bool hasIdentity = fields.HasFlag(PerfEventAttrSampleType.Tid);
        bool hasOfflineStack = fields.HasFlag(PerfEventAttrSampleType.StackUser);
        attributed += hasIdentity ? 1 : 0;
        offlineUnwind += hasOfflineStack ? 1 : 0;
        ReadOnlySpan<byte> rawChain = info.CallchainSpan;
        bool retain = samples.Count < MaximumSamples;
        List<ulong>? chain = retain ? new(Math.Min(rawChain.Length / sizeof(ulong), MaximumFrames)) : null;
        int omitted = 0;
        bool hasAddress = false;
        // The decoder returns the count word followed by addresses and PERF_CONTEXT markers.
        for (int offset = sizeof(ulong); offset < rawChain.Length; offset += sizeof(ulong))
        {
            ulong entry = reader.ByteReader.ReadU64(rawChain[offset..]);
            hasAddress |= entry < unchecked((ulong)-4095);
            if (chain is { Count: < MaximumFrames })
            {
                chain.Add(entry);
            }
            else
            {
                omitted++;
            }
        }

        callchains += hasAddress ? 1 : 0;
        if (chain is not null)
        {
            samples.Add(new(kind, hasIdentity ? info.Pid : null, hasIdentity ? info.Tid : null,
                fields.HasFlag(PerfEventAttrSampleType.Cpu) ? info.Cpu : null,
                fields.HasFlag(PerfEventAttrSampleType.Time) ? info.Time : null,
                fields.HasFlag(PerfEventAttrSampleType.IP) ? info.IP : null,
                fields.HasFlag(PerfEventAttrSampleType.Period) ? info.Period : null,
                hasOfflineStack, omitted, [.. chain]));
        }
    }

    private static CpuEvent? GetCpuEvent(PerfEventDesc descriptor) =>
        (descriptor.Attr.Type, descriptor.Attr.Config) switch
        {
            (PerfEventAttrType.Hardware, ulong config) when (config & uint.MaxValue) == 0 => CpuEvent.Cycles,
            (PerfEventAttrType.Hardware, ulong config) when (config & uint.MaxValue) == 9 => CpuEvent.ReferenceCycles,
            (PerfEventAttrType.Software, 0) => CpuEvent.CpuClock,
            (PerfEventAttrType.Software, 1) => CpuEvent.TaskClock,
            _ => null
        };

    private static int? ScheduleIndex(PerfEventDesc descriptor)
    {
        if (descriptor.Attr.Type != PerfEventAttrType.Tracepoint)
        {
            return null;
        }

        string name = descriptor.Format.IsEmpty ? descriptor.Name
            : descriptor.Format.SystemName == "sched" ? descriptor.Format.Name : "";
        return name switch
        {
            "sched_switch" or "sched:sched_switch" => 0,
            "sched_wakeup" or "sched:sched_wakeup" => 1,
            "sched_wakeup_new" or "sched:sched_wakeup_new" => 2,
            _ => null
        };
    }
}
