using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Analysis;

public sealed class EtwTraceAnalyzer(IProfileProcess? process = null)
{
    private const string ClassicThreadGuid = "3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c";
    private readonly IProfileProcess process = process ?? new ProfileProcess();
    private readonly bool nativeProcess = process is null;

    public async Task<EtwAnalysisResult> AnalyzeAsync(string trace, string outputDirectory,
        string captureId, string executable, int? targetProcessId,
        DateTimeOffset? targetStartedAt, DateTimeOffset? targetFinishedAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(captureId);
        if (nativeProcess && !OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ETL conversion requires Windows tracerpt.");
        }

        string dump = Path.Combine(outputDirectory, captureId + ".events.xml");
        CommandResult conversion = await process.RunAsync("tracerpt",
            [trace, "-o", dump, "-of", "XML", "-lr", "-y"], outputDirectory,
            TimeSpan.FromMinutes(15), null, ct);
        ProfileEnvironment.RequireSuccess(conversion, "tracerpt");
        if (!File.Exists(dump))
        {
            throw new IOException("tracerpt succeeded without an XML event dump.");
        }

        string reader = TraceProcessingAnalyzer.InstalledReader;
        if (!nativeProcess || targetProcessId is not { } pid || !File.Exists(reader))
        {
            return await ParseXmlAsync(dump, outputDirectory, captureId, executable,
                targetProcessId, targetStartedAt, targetFinishedAt, ct);
        }

        DirectoryInfo staging = Directory.CreateTempSubdirectory("cmw-etw-");
        try
        {
            string sampledEvents = Path.Combine(staging.FullName, "samples.xml");
            CommandResult decoding = await process.RunAsync(reader,
                [Path.GetFullPath(trace), sampledEvents, pid.ToString(CultureInfo.InvariantCulture)], outputDirectory,
                TimeSpan.FromMinutes(15), null, ct);
            ProfileEnvironment.RequireSuccess(decoding, "TraceEvent stack reader");
            return await ParseEventsAsync(dump, sampledEvents, outputDirectory, captureId, executable,
                targetProcessId, targetStartedAt, targetFinishedAt, ct);
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    // This parser also accepts saved tracerpt XML for deterministic tests on
    // non-Windows hosts. Event records are streamed, not loaded as one DOM.
    public static Task<EtwAnalysisResult> ParseXmlAsync(string dump, string outputDirectory,
        string captureId, string executable, int? targetProcessId,
        DateTimeOffset? targetStartedAt, DateTimeOffset? targetFinishedAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(captureId);
        return ParseEventsAsync(dump, null, outputDirectory, captureId, executable,
            targetProcessId, targetStartedAt, targetFinishedAt, ct);
    }

    private static async Task<EtwAnalysisResult> ParseEventsAsync(string dump, string? sampledEvents,
        string outputDirectory,
        string captureId, string executable, int? targetProcessId,
        DateTimeOffset? targetStartedAt, DateTimeOffset? targetFinishedAt, CancellationToken ct)
    {
        string normalizedDirectory = Path.Combine(outputDirectory, "traces", "normalized");
        _ = Directory.CreateDirectory(normalizedDirectory);
        string summaryPath = Path.Combine(normalizedDirectory, captureId + ".etw.json");
        string samplesPath = Path.Combine(normalizedDirectory, captureId + ".etw-samples.jsonl");
        string timelinePath = Path.Combine(normalizedDirectory, captureId + ".timeline.jsonl");
        string stackPath = Path.Combine(normalizedDirectory, captureId + ".stacks.json");
        StackEvidence stacks = new();
        int timelineCount = 0;
        int timelineDropped = 0;
        Dictionary<int, int> threadProcess = [];
        Dictionary<int, ThreadCounts> threads = [];
        Dictionary<int, DateTimeOffset> readyAt = [];
        Dictionary<int, DateTimeOffset> runningAt = [];
        int totalEvents = 0;
        int cpuSamples = 0;
        int switchesIn = 0;
        int switchesOut = 0;
        int readyEvents = 0;
        int rawStacks = 0;
        string? imageName = null;
        await using (StreamWriter sampleWriter = OpenOutput(samplesPath))
        await using (StreamWriter timelineWriter = OpenOutput(timelinePath))
        {
            async Task TimelineAsync(DateTimeOffset? time, int tid, string state, int? processor)
            {
                if (time is null)
                {
                    return;
                }

                if (timelineCount >= 10000)
                {
                    timelineDropped++;
                    return;
                }

                timelineCount++;
                await timelineWriter.WriteLineAsync(new JsonObject
                {
                    ["timestamp"] = time.Value.ToString("O"),
                    ["threadId"] = tid,
                    ["state"] = state,
                    ["cpu"] = processor
                }.ToJsonString().AsMemory(), ct);
            }

            await foreach ((XElement record, bool fromTraceEvent) in ReadEventsAsync(dump, sampledEvents, ct))
            {
                if (!fromTraceEvent)
                {
                    totalEvents++;
                }

                XElement? system = Child(record, "System");
                XElement? execution = Child(system, "Execution");
                int? headerPid = ParseInt(Attr(execution, "ProcessID"));
                int? headerTid = ParseInt(Attr(execution, "ThreadID"));
                int? cpu = ParseInt(Attr(execution, "ProcessorID"));
                string? timestampText = Attr(Child(system, "TimeCreated"), "SystemTime");
                DateTimeOffset? timestamp = DateTimeOffset.TryParse(timestampText,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
                    ? parsed
                    : null;
                Dictionary<string, string> data = Child(record, "EventData")?.Elements()
                                                      .Where(x => x.Name.LocalName == "Data")
                                                      .GroupBy(x => Attr(x, "Name") ?? "",
                                                          StringComparer.OrdinalIgnoreCase)
                                                      .ToDictionary(x => x.Key, x => x.First().Value.Trim(),
                                                          StringComparer.OrdinalIgnoreCase)
                                                  ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                XElement? rendering = Child(record, "RenderingInfo");
                string eventName = Child(rendering, "EventName")?.Value.Trim() ?? "";
                string opcode = Child(rendering, "Opcode")?.Value.Trim()
                                ?? Child(system, "Opcode")?.Value.Trim() ?? "";
                string normalizedName = new([.. eventName.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
                string? systemOpcode = Child(system, "Opcode")?.Value.Trim();

                bool isCpuSample = normalizedName is "sampledprofile" or "sampleprofile" ||
                                   (normalizedName == "perfinfo" && (systemOpcode == "46" ||
                                                                     opcode.Equals("SampleProf",
                                                                         StringComparison.OrdinalIgnoreCase)));
                bool isReadyThread = normalizedName is "readythread" or "threadready" || (normalizedName == "thread" &&
                    (systemOpcode == "50" || opcode.Equals("ReadyThread", StringComparison.OrdinalIgnoreCase)));
                // tracerpt can export classic kernel CSwitch v5 as BinaryEventData
                // with neither RenderingInfo nor EventData. Opcode alone is ambiguous.
                string? eventGuid = Child(Child(record, "ExtendedTracingInfo"), "EventGuid")?.Value.Trim()
                    .Trim('{', '}');
                bool isClassicContextSwitch = systemOpcode == "36"
                                              && string.Equals(eventGuid, ClassicThreadGuid,
                                                  StringComparison.OrdinalIgnoreCase);
                bool isContextSwitch = normalizedName is "cswitch" or "contextswitch"
                                       || (normalizedName == "thread" && (systemOpcode == "36" ||
                                                                          opcode.Equals("CSwitch",
                                                                              StringComparison.OrdinalIgnoreCase)))
                                       || isClassicContextSwitch;

                int? payloadPid = Value(data, "ProcessId", "ProcessID", "PID");
                int? payloadTid = Value(data, "TThreadId", "ThreadId", "ThreadID", "TID");
                int? targetPid = targetProcessId;

                if (normalizedName == "process" && (opcode.Equals("Start", StringComparison.OrdinalIgnoreCase)
                                                    || opcode == "1") && payloadPid == targetPid)
                {
                    imageName = data.GetValueOrDefault("ImageFileName");
                }

                if (normalizedName == "thread" && !isReadyThread && !isContextSwitch)
                {
                    if (payloadTid is { } tid && payloadPid is { } pid)
                    {
                        if (opcode.Equals("Start", StringComparison.OrdinalIgnoreCase)
                            || opcode.Equals("DCStart", StringComparison.OrdinalIgnoreCase)
                            || opcode is "1" or "3")
                        {
                            threadProcess[tid] = pid;
                        }
                        else if (opcode.Equals("End", StringComparison.OrdinalIgnoreCase)
                                 || opcode.Equals("DCEnd", StringComparison.OrdinalIgnoreCase)
                                 || opcode is "2" or "4")
                        {
                            _ = threadProcess.Remove(tid);
                            _ = readyAt.Remove(tid);
                            _ = runningAt.Remove(tid);
                        }
                    }

                    continue;
                }

                if (targetPid is null || !WithinWindow(timestamp, targetStartedAt, targetFinishedAt))
                {
                    continue;
                }

                int? eventPid = payloadPid ?? headerPid;
                bool belongsToTarget = eventPid == targetPid
                                       || (headerTid is { } knownTid &&
                                           threadProcess.GetValueOrDefault(knownTid) == targetPid)
                                       || (payloadTid is { } payloadThread &&
                                           threadProcess.GetValueOrDefault(payloadThread) == targetPid);
                if (isCpuSample)
                {
                    if (!belongsToTarget || (!fromTraceEvent && sampledEvents is not null))
                    {
                        continue;
                    }

                    cpuSamples++;
                    int? thread = payloadTid ?? headerTid;
                    if (thread is { } sampleTid)
                    {
                        Counts(threads, sampleTid).Samples++;
                    }

                    string? stack = record.Descendants().FirstOrDefault(x =>
                                        x.Name.LocalName is "StackTrace" or "Stack")?.Value.Trim()
                                    ?? data.GetValueOrDefault("StackTrace")
                                    ?? data.GetValueOrDefault("Stack");
                    if (!string.IsNullOrEmpty(stack))
                    {
                        rawStacks++;
                        // StackEvidence preserves distinct chains and treats raw addresses as unresolved.
                        string[] frames =
                        [
                            .. stack.Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries
                                                        | StringSplitOptions.TrimEntries)
                                .SelectMany(x => x.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                                    ? x.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                    : [x])
                        ];
                        stacks.Add(frames);
                    }
                    else
                    {
                        stacks.Add([]);
                    }

                    JsonObject sample = new()
                    {
                        ["timestamp"] = timestamp?.ToString("O"),
                        ["processId"] = targetPid,
                        ["threadId"] = thread,
                        ["cpu"] = cpu,
                        ["event"] = eventName,
                        ["instructionPointer"] = data.GetValueOrDefault("InstructionPointer"),
                        ["rawStack"] = stack
                    };
                    await sampleWriter.WriteLineAsync(sample.ToJsonString().AsMemory(), ct);
                }
                else if (isContextSwitch)
                {
                    (int? binaryNext, int? binaryPrevious) = isClassicContextSwitch
                        ? DecodeClassicCswitchV5(record)
                        : (null, null);
                    int? next = Value(data, "NewThreadId", "NewThreadID") ?? binaryNext;
                    int? previous = Value(data, "OldThreadId", "OldThreadID") ?? binaryPrevious;
                    if (next is { } nextTid && threadProcess.GetValueOrDefault(nextTid) == targetPid)
                    {
                        switchesIn++;
                        ThreadCounts counts = Counts(threads, nextTid);
                        counts.SwitchesIn++;
                        if (timestamp is { } switchTime)
                        {
                            if (readyAt.Remove(nextTid, out DateTimeOffset readyTime) && switchTime >= readyTime)
                            {
                                counts.AddReadyLatency((switchTime - readyTime).TotalMilliseconds);
                            }

                            runningAt[nextTid] = switchTime;
                            await TimelineAsync(timestamp, nextTid, "running", cpu);
                        }
                    }

                    if (previous is { } previousTid && threadProcess.GetValueOrDefault(previousTid) == targetPid)
                    {
                        switchesOut++;
                        ThreadCounts counts = Counts(threads, previousTid);
                        counts.SwitchesOut++;
                        await TimelineAsync(timestamp, previousTid, "offcpu", cpu);
                        if (timestamp is { } switchTime
                            && runningAt.Remove(previousTid, out DateTimeOffset runningTime)
                            && switchTime >= runningTime)
                        {
                            counts.RunningMilliseconds += (switchTime - runningTime).TotalMilliseconds;
                        }
                    }
                }
                else if (isReadyThread)
                {
                    int? ready = Value(data, "TThreadId", "ThreadId", "ThreadID", "TID");
                    if (ready is { } readyTid && threadProcess.GetValueOrDefault(readyTid) == targetPid)
                    {
                        readyEvents++;
                        Counts(threads, readyTid).ReadyEvents++;
                        await TimelineAsync(timestamp, readyTid, "ready", cpu);
                        if (timestamp is { } readyTime)
                        {
                            _ = readyAt.TryAdd(readyTid, readyTime);
                        }
                    }
                }
            }
        }

        JsonArray threadRows = [];
        int readyLatencyCount = 0;
        double readyLatencyMilliseconds = 0.0;
        double runningMilliseconds = 0.0;
        foreach ((int tid, ThreadCounts? counts) in threads.OrderBy(x => x.Key))
        {
            readyLatencyCount += counts.ReadyLatencyCount;
            readyLatencyMilliseconds += counts.ReadyLatencyMilliseconds;
            runningMilliseconds += counts.RunningMilliseconds;
            threadRows.Add((JsonNode?)new JsonObject
            {
                ["threadId"] = tid,
                ["cpuSamples"] = counts.Samples,
                ["contextSwitchesIn"] = counts.SwitchesIn,
                ["contextSwitchesOut"] = counts.SwitchesOut,
                ["readyEvents"] = counts.ReadyEvents,
                ["readyLatencySamples"] = counts.ReadyLatencyCount,
                ["readyLatencySumMilliseconds"] = JsonValue.Create(
                    counts.ReadyLatencyMilliseconds, ProfileJson.Default.Double),
                ["readyLatencyMaxMilliseconds"] = JsonValue.Create(
                    counts.ReadyLatencyMaxMilliseconds, ProfileJson.Default.Double),
                ["scheduledRunningMilliseconds"] = JsonValue.Create(
                    counts.RunningMilliseconds, ProfileJson.Default.Double)
            });
        }

        JsonObject summary = new()
        {
            ["schemaVersion"] = 1,
            ["backend"] = "etw",
            ["source"] = "tracerpt XML export",
            ["cpuSampleSource"] = sampledEvents is null ? "tracerpt XML export" : "TraceEvent ETL",
            ["targetProcessId"] = targetProcessId,
            ["targetExecutable"] = executable,
            ["observedImageName"] = imageName,
            ["targetStartedAt"] = targetStartedAt?.ToString("O"),
            ["targetFinishedAt"] = targetFinishedAt?.ToString("O"),
            ["attribution"] = targetProcessId is null ? "unresolved" : "target PID and time window",
            ["totalTraceEvents"] = totalEvents,
            ["targetCpuSamples"] = cpuSamples,
            ["targetContextSwitchesIn"] = switchesIn,
            ["targetContextSwitchesOut"] = switchesOut,
            ["targetReadyEvents"] = readyEvents,
            ["readyLatencySamples"] = readyLatencyCount,
            ["readyLatencySumMilliseconds"] = JsonValue.Create(
                readyLatencyMilliseconds, ProfileJson.Default.Double),
            ["scheduledRunningMilliseconds"] = JsonValue.Create(
                runningMilliseconds, ProfileJson.Default.Double),
            ["samplesWithRawStacks"] = rawStacks,
            ["samplesFile"] = Path.GetRelativePath(outputDirectory, samplesPath),
            ["threads"] = threadRows,
            ["measurementSemantics"] =
                "ETW event counts and observed scheduling intervals; CPU samples are statistical observations, not PMU cycles or elapsed time."
        };
        summary["timelineEventsRecorded"] = timelineCount;
        summary["timelineEventsDropped"] = timelineDropped;
        summary["timelineSemantics"] =
            "Ready/running/offcpu transitions for known target threads; offcpu is not necessarily sleeping. Truncated timelines omit later events.";
        await File.WriteAllTextAsync(stackPath, stacks.ToJson("etw", captureId).ToJsonString() + "\n", ct);
        await File.WriteAllTextAsync(summaryPath,
            summary.ToJsonString(new JsonSerializerOptions
            { WriteIndented = true, TypeInfoResolver = ProfileJson.Default }) + "\n", ct);
        string variant = captureId.StartsWith("scheduler_", StringComparison.Ordinal)
            ? captureId["scheduler_".Length..] + ".scheduler"
            : captureId.StartsWith("capture_", StringComparison.Ordinal)
                ? captureId["capture_".Length..] + ".cpu"
                : captureId;
        string method = "ETW tracerpt target PID/time window " +
                        (targetProcessId is null ? "unresolved" : "target PID and time window");
        List<WorkflowProfileMeasurement> measurements =
        [
            new("targetCpuSamples", "samples", cpuSamples, variant, method),
            new("targetContextSwitchesIn", "events", switchesIn, variant, method),
            new("targetContextSwitchesOut", "events", switchesOut, variant, method),
            new("targetReadyEvents", "events", readyEvents, variant, method),
            new("readyLatencySamples", "intervals", readyLatencyCount, variant, method),
            new("readyLatencySumMilliseconds", "ms", readyLatencyMilliseconds, variant, method),
            new("scheduledRunningMilliseconds", "ms", runningMilliseconds, variant, method)
        ];
        if (readyLatencyCount > 0)
        {
            measurements.Add(new("readyLatencyMeanMilliseconds", "ms", readyLatencyMilliseconds / readyLatencyCount,
                variant, "ETW derived ready-to-running latency; target PID/time window"));
        }

        return new EtwAnalysisResult(dump, summaryPath, samplesPath, cpuSamples, switchesIn, readyEvents)
        {
            Analysis = new("complete", measurements)
        };
    }

    private sealed class ThreadCounts
    {
        public int Samples;
        public int SwitchesIn;
        public int SwitchesOut;
        public int ReadyEvents;
        public int ReadyLatencyCount;
        public double ReadyLatencyMilliseconds;
        public double ReadyLatencyMaxMilliseconds;
        public double RunningMilliseconds;

        public void AddReadyLatency(double milliseconds)
        {
            ReadyLatencyCount++;
            ReadyLatencyMilliseconds += milliseconds;
            ReadyLatencyMaxMilliseconds = Math.Max(ReadyLatencyMaxMilliseconds, milliseconds);
        }
    }

    private static async IAsyncEnumerable<(XElement Record, bool FromTraceEvent)> ReadEventsAsync(
        string dump, string? sampledEvents, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach ((string? path, bool fromTraceEvent) in new[] { (dump, false), (sampledEvents, true) })
        {
            if (path is null)
            {
                continue;
            }

            await using FileStream input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using XmlReader reader = XmlReader.Create(input, new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true
            });
            while (!reader.EOF)
            {
                ct.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Event")
                {
                    yield return ((XElement)await XNode.ReadFromAsync(reader, ct), fromTraceEvent);
                }
                else if (!await reader.ReadAsync())
                {
                    break;
                }
            }
        }
    }

    private static StreamWriter OpenOutput(string path) =>
        new(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous), new UTF8Encoding(false));

    private static ThreadCounts Counts(Dictionary<int, ThreadCounts> counts, int tid)
    {
        if (!counts.TryGetValue(tid, out ThreadCounts? value))
        {
            counts[tid] = value = new ThreadCounts();
        }

        return value;
    }

    private static (int? Next, int? Previous) DecodeClassicCswitchV5(XElement record)
    {
        // The observed Windows 11 v5 payload is 28 bytes. The first two
        // little-endian UInt32 values are NewThreadId and OldThreadId.
        // Unknown versions/layouts are deliberately not decoded.
        if (Child(Child(record, "System"), "Version")?.Value.Trim() != "5")
        {
            return (null, null);
        }

        string? hex = Child(record, "BinaryEventData")?.Value.Trim();
        if (hex is null || hex.Length != 56)
        {
            return (null, null);
        }

        try
        {
            byte[] bytes = Convert.FromHexString(hex);
            int next = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            int previous = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
            return next >= 0 && previous >= 0 ? (next, previous) : (null, null);
        }
        catch (FormatException)
        {
            return (null, null);
        }
    }

    private static XElement? Child(XElement? parent, string name) =>
        parent?.Elements().FirstOrDefault(x => x.Name.LocalName == name);

    private static string? Attr(XElement? parent, string name) =>
        parent?.Attributes().FirstOrDefault(x => x.Name.LocalName == name)?.Value;

    private static int? Value(Dictionary<string, string> data, params string[] names)
    {
        foreach (string name in names)
        {
            if (data.TryGetValue(name, out string? value) && ParseInt(value) is { } result)
            {
                return result;
            }
        }

        return null;
    }

    private static int? ParseInt(string? value)
    {
        if (value is null)
        {
            return null;
        }

        value = value.Trim();
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
               && int.TryParse(value[2..], NumberStyles.HexNumber,
                   CultureInfo.InvariantCulture, out int hex)
            ? hex
            : int.TryParse(value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int decimalValue)
                ? decimalValue
                : null;
    }

    private static bool WithinWindow(DateTimeOffset? timestamp,
        DateTimeOffset? start, DateTimeOffset? end) =>
        timestamp is null || ((start is null || timestamp >= start.Value.AddMilliseconds(-50))
                              && (end is null || timestamp <= end.Value.AddMilliseconds(50)));
}