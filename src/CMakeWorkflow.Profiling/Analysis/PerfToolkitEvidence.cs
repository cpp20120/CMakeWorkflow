using System.Text;
using System.Text.Json.Nodes;
using static CMakeWorkflow.Profiling.Analysis.PerfToolkitProtocol;

namespace CMakeWorkflow.Profiling.Analysis;

internal static class PerfToolkitEvidence
{
    internal const string SamplesSuffix = ".perf-toolkit-samples.jsonl";
    internal const string StacksSuffix = ".perf-toolkit-stacks.json";
    internal const string ScheduleSuffix = ".perf-toolkit-schedule.jsonl";

    internal static async Task AddAsync(JsonObject summary, PerfToolkitProtocol.Analysis data, string directory,
        string? captureId,
        CancellationToken ct)
    {
        bool incomplete = !data.ReachedEndOfFile || data.LossRecords > 0 || data.RejectedSamples > 0;
        long? omitted = data.CpuSamples - data.Samples.Length;
        summary["schemaVersion"] = 2;
        summary["analysisStatus"] = incomplete ? "partial" : "decoded";
        summary["reachedEndOfFile"] = data.ReachedEndOfFile;
        summary["observedLossRecords"] = data.LossRecords;
        summary["rejectedSampleRecords"] = data.RejectedSamples;
        summary["cpuSamples"] = data.CpuSamples;
        summary["cpuSampleUnit"] = "samples";
        summary["cpuSampleMethod"] = "Microsoft LinuxTracepoints binary CPU samples";
        summary["cpuSampleStatus"] = data.CpuSamples is null ? "unavailable" : incomplete ? "partial" : "complete";
        summary["cpuSampleEvents"] = new JsonArray("cycles", "ref-cycles", "cpu-clock", "task-clock");
        summary["timestampDomain"] = "recorded perf clock nanoseconds";
        summary["samplesWithProcessAndThreadIds"] = data.CpuSamples is null ? null : data.AttributedSamples;
        summary["identityStatus"] = data.CpuSamples is null or 0 || data.AttributedSamples == 0 ? "unavailable"
            : incomplete || data.AttributedSamples < data.CpuSamples ? "partial" : "recorded";
        summary["identitySemantics"] =
            "Numeric PID and TID at the sample. Process and thread lifetimes are unavailable.";
        summary["samplesWithRecordedCallchains"] = data.CpuSamples is null ? null : data.SamplesWithCallchains;
        summary["samplesWithOfflineUnwindDataRequested"] = data.CpuSamples is null ? null : data.OfflineUnwindSamples;
        summary["callchainStatus"] = data.SamplesWithCallchains == 0 ? "unavailable"
            : incomplete || data.SamplesWithCallchains < data.CpuSamples || data.OfflineUnwindSamples > 0
              || omitted > 0 || data.Samples.Any(sample => sample.OmittedFrames > 0) ? "partial" : "recorded-addresses";
        summary["sampleRowsOmitted"] = omitted;
        summary["moduleResolution"] = "unavailable";
        summary["symbolResolution"] = "unavailable";
        JsonObject scheduling = new()
        {
            ["switches"] = SchedulingCount(data.Switches, incomplete),
            ["wakeups"] = SchedulingCount(data.Wakeups, incomplete),
            ["newTaskWakeups"] = SchedulingCount(data.NewWakeups, incomplete),
            ["sampleRowsOmitted"] = data.Switches.Cooked + data.Wakeups.Cooked + data.NewWakeups.Cooked -
                                    data.Schedule.Length,
            ["timestampDomain"] = "recorded perf clock nanoseconds",
            ["runningIntervals"] = null,
            ["readyLatency"] = null
        };
        summary["scheduling"] = scheduling;
        summary["unsupportedCapabilities"] = new JsonArray("target lifetimes", "module and symbol resolution",
            "offline stack unwinding", "running intervals", "ready latency", "PMC metrics");
        if (captureId is not null && data.CpuSamples is not null)
        {
            await WriteEvidenceAsync(summary, data, directory, captureId, ct);
        }

        if (captureId is not null && data.Schedule.Length > 0)
        {
            await WriteScheduleAsync(scheduling, data.Schedule, directory, captureId, ct);
        }
    }

    private static JsonObject SchedulingCount(ScheduleCount count, bool incomplete)
    {
        bool available = count.Cooked > 0 || (count.Configured && !incomplete && count.Decoded == 0);
        return new JsonObject
        {
            ["status"] = !available && count.Decoded == 0 ? "unavailable"
                : incomplete || count.Decoded != count.Cooked ? "partial" : "complete",
            ["cookedRecords"] = available ? count.Cooked : null,
            ["decodedRecords"] = available || count.Decoded > 0 ? count.Decoded : null,
            ["unit"] = "records"
        };
    }

    private static async Task WriteEvidenceAsync(JsonObject summary, PerfToolkitProtocol.Analysis data,
        string directory, string captureId,
        CancellationToken ct)
    {
        string normalized = Path.Combine(directory, "traces", "normalized");
        string samplesPath = Path.Combine(normalized, captureId + SamplesSuffix);
        string stacksPath = Path.Combine(normalized, captureId + StacksSuffix);
        StackEvidence stacks = new();
        StringBuilder rows = new();
        int omittedFrames = 0;
        foreach (Sample sample in data.Samples)
        {
            ct.ThrowIfCancellationRequested();
            JsonArray chain = [];
            List<string> frames = [];
            foreach (ulong entry in sample.Callchain)
            {
                string address = FormatAddress(entry);
                chain.Add((JsonNode?)JsonValue.Create(address));
                if (entry < unchecked((ulong)-4095))
                {
                    frames.Add(sample.Pid is { } pid
                        ? FormattableString.Invariant($"{address} [pid {pid}]")
                        : address);
                }
            }

            stacks.Add(frames);
            omittedFrames += sample.OmittedFrames;
            JsonObject row = new()
            {
                ["processId"] = sample.Pid,
                ["threadId"] = sample.Tid,
                ["cpu"] = sample.Cpu,
                ["perfNanoseconds"] = sample.Nanoseconds,
                ["event"] = EventName(sample.Event),
                ["instructionPointer"] = sample.Ip is { } ip ? FormatAddress(ip) : null,
                ["period"] = sample.Period,
                ["rawCallchain"] = chain,
                ["callchainEntriesOmitted"] = sample.OmittedFrames,
                ["offlineUnwindDataRequested"] = sample.OfflineUnwindRequested
            };
            _ = rows.Append(row.ToJsonString()).Append('\n');
        }

        stacks.RecordParseQuality(data.Samples.Length > 0, rejected: 0, omittedFrames);
        JsonObject stackReport = stacks.ToJson("perf", captureId);
        stackReport["analysisStatus"] = summary["callchainStatus"]!.GetValue<string>() == "recorded-addresses"
            ? stacks.AnalysisStatus
            : summary["callchainStatus"]!.GetValue<string>();
        stackReport["method"] = "Microsoft LinuxTracepoints recorded callchains";
        stackReport["rawTraceSha256"] = summary["rawTraceSha256"]!.GetValue<string>();
        stackReport["sampleRowsOmitted"] = data.CpuSamples - data.Samples.Length;
        stackReport["measurementSemantics"] =
            "Unweighted address chains grouped by numeric PID and addresses. Module identity, symbols and process lifetimes are unavailable.";
        await ProfileArtifactWriter.WriteTextAsync(samplesPath, rows.ToString(), ct);
        await ProfileArtifactWriter.WriteTextAsync(stacksPath, stackReport.ToJsonString() + "\n", ct);
        summary["samples"] = Path.GetRelativePath(directory, samplesPath);
        summary["stacks"] = Path.GetRelativePath(directory, stacksPath);
    }

    private static async Task WriteScheduleAsync(JsonObject summary, ScheduleRow[] events, string directory,
        string captureId, CancellationToken ct)
    {
        string path = Path.Combine(directory, "traces", "normalized", captureId + ScheduleSuffix);
        StringBuilder rows = new();
        foreach (ScheduleRow item in events)
        {
            ct.ThrowIfCancellationRequested();
            JsonObject row = new()
            {
                ["event"] = item.Event switch
                {
                    ScheduleEvent.Switch => "sched:sched_switch",
                    ScheduleEvent.Wakeup => "sched:sched_wakeup",
                    ScheduleEvent.NewWakeup => "sched:sched_wakeup_new",
                    _ => throw new InvalidDataException("Unknown Perf Toolkit tracepoint.")
                },
                ["perfNanoseconds"] = item.Nanoseconds,
                ["cpu"] = item.Cpu,
                ["emitterThreadId"] = item.EmitterTid,
                ["previousThreadId"] = item.PreviousTid,
                ["nextThreadId"] = item.NextTid,
                ["wokenThreadId"] = item.WokenTid,
                ["targetCpu"] = item.TargetCpu
            };
            _ = rows.Append(row.ToJsonString()).Append('\n');
        }

        await ProfileArtifactWriter.WriteTextAsync(path, rows.ToString(), ct);
        summary["events"] = Path.GetRelativePath(directory, path);
    }

    private static string FormatAddress(ulong value) => FormattableString.Invariant($"0x{value:x}");

    private static string EventName(CpuEvent kind) => kind switch
    {
        CpuEvent.Cycles => "cycles",
        CpuEvent.ReferenceCycles => "ref-cycles",
        CpuEvent.CpuClock => "cpu-clock",
        CpuEvent.TaskClock => "task-clock",
        _ => throw new InvalidDataException("Unknown Perf Toolkit CPU event.")
    };
}