using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace CMakeWorkflow.DotNet.MSBuildWorker;

internal static class EventPipeWorker
{
    private const int MaximumEvents = 250_000;
    private const int MaximumStacks = 128;
    private const int MaximumFrames = 32;
    private const int MaximumCounters = 1024;
    private const int MaximumMethodLength = 256;
    private const int MaximumResponseBytes = 8 * 1024 * 1024;
    private const long MaximumTraceBytes = 256L * 1024 * 1024;
    private const string RuntimeProvider = "Microsoft-Windows-DotNETRuntime";
    private const string SampleProvider = "Microsoft-DotNETCore-SampleProfiler";

    internal static int Run(string tracePath, TextWriter output, TextWriter error)
    {
        try
        {
            using FileStream trace = File.OpenRead(tracePath);
            Span<byte> header = stackalloc byte[8];
            if (trace.Length is < 8 or > MaximumTraceBytes)
            {
                throw new InvalidDataException("Invalid EventPipe trace size.");
            }

            trace.ReadExactly(header);
            if (!header.SequenceEqual("Nettrace"u8))
            {
                throw new InvalidDataException("Invalid EventPipe trace format.");
            }

            trace.Position = 0;
            string hash = Convert.ToHexStringLower(SHA256.HashData(trace));
            TraceLogOptions options = new()
            {
                MaxEventCount = MaximumEvents,
                LocalSymbolsOnly = true,
                ShouldResolveSymbols = _ => false,
                ConversionLog = TextWriter.Null
            };
            // The input is a private snapshot with a fixed file name. Its index is deleted with the snapshot.
            using TraceLog log = new(TraceLog.CreateFromEventPipeDataFile(tracePath, tracePath + ".etlx", options));
            DotNetEventPipeInspection inspection = ReadEvidence(log, trace.Length, hash);
            byte[] response =
                JsonSerializer.SerializeToUtf8Bytes(inspection, DotNetWorkflowJson.Default.DotNetEventPipeInspection);
            if (response.Length > MaximumResponseBytes)
            {
                throw new InvalidDataException("EventPipe projection exceeds its response limit.");
            }

            output.Write(System.Text.Encoding.UTF8.GetString(response));
            return 0;
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or InvalidOperationException or
                                            ArgumentException or NotSupportedException or FormatException)
        {
            // Trace data can be authored by the application. Do not copy parser messages to Host logs.
            error.WriteLine("eventpipe-inspection-failed");
            return 1;
        }
    }

    private static DotNetEventPipeInspection ReadEvidence(TraceLog log, long bytes, string hash)
    {
        ImmutableSortedDictionary<string, long>.Builder counts =
            ImmutableSortedDictionary.CreateBuilder<string, long>(StringComparer.Ordinal);
        ImmutableArray<DotNetEventPipeSample>.Builder stacks = ImmutableArray.CreateBuilder<DotNetEventPipeSample>();
        ImmutableArray<DotNetEventPipeCounter>.Builder
            counters = ImmutableArray.CreateBuilder<DotNetEventPipeCounter>();
        DateTime? first = null;
        DateTime? last = null;
        long? allocated = null;
        int examined = 0;
        foreach (TraceEvent item in log.Events)
        {
            if (examined == MaximumEvents)
            {
                break;
            }

            examined++;
            DateTime timestamp = item.TimeStamp.ToUniversalTime();
            first = first is null || timestamp < first ? timestamp : first;
            last = last is null || timestamp > last ? timestamp : last;

            string? kind = Classify(item);
            if (kind is null)
            {
                continue;
            }

            counts[kind] = counts.GetValueOrDefault(kind) + 1;
            if (kind == "allocation-tick" &&
                (item.PayloadByName("AllocationAmount64") ?? item.PayloadByName("AllocationAmount")) is { } amount)
            {
                long? sample = amount switch
                {
                    long value => value,
                    int value => value,
                    uint value => value,
                    _ => null
                };
                if (sample is >= 0 && sample <= long.MaxValue - allocated.GetValueOrDefault())
                {
                    allocated = allocated.GetValueOrDefault() + sample.Value;
                }
            }

            if (kind == "cpu-sample" && stacks.Count < MaximumStacks)
            {
                ImmutableArray<string> frames = Stack(item);
                if (!frames.IsDefaultOrEmpty)
                {
                    stacks.Add(new(item.ProcessID, item.ThreadID, item.TimeStampRelativeMSec, frames));
                }
            }

            if (kind == "runtime-counter" && counters.Count < MaximumCounters && ReadCounter(item) is { } counter)
            {
                counters.Add(counter);
            }
        }

        return new(1, "nettrace", bytes, hash, first, last, examined, log.EventsLost, examined == MaximumEvents,
            counts.ToImmutable(), allocated, stacks.ToImmutable(), counters.ToImmutable());
    }

    private static string? Classify(TraceEvent item)
    {
        if (item.ProviderName == SampleProvider)
        {
            return "cpu-sample";
        }

        if (item.ProviderName == "System.Runtime" && item.EventName == "EventCounters")
        {
            return "runtime-counter";
        }

        if (item.ProviderName != RuntimeProvider)
        {
            return null;
        }

        string name = item.EventName;
        return name.StartsWith("GC/AllocationTick", StringComparison.Ordinal)
            ? "allocation-tick"
            : name.StartsWith("GC/Start", StringComparison.Ordinal)
                ? "gc-start"
                : name.StartsWith("GC/Stop", StringComparison.Ordinal)
                    ? "gc-stop"
                    : name.StartsWith("GC/HeapStats", StringComparison.Ordinal)
                        ? "gc-heap-stats"
                        : name.StartsWith("ThreadPool", StringComparison.Ordinal)
                            ? "thread-pool"
                            : name.StartsWith("Contention", StringComparison.Ordinal)
                                ? "contention"
                                : null;
    }

    private static ImmutableArray<string> Stack(TraceEvent item)
    {
        ImmutableArray<string>.Builder frames = ImmutableArray.CreateBuilder<string>();
        int traversed = 0;
        for (TraceCallStack? frame = item.CallStack();
             frame is not null && traversed < MaximumFrames;
             frame = frame.Caller, traversed++)
        {
            if (frame.CodeAddress.Method is { MethodToken: > 0 } method &&
                method.FullMethodName is { Length: > 0 } name)
            {
                frames.Add(name.Length <= MaximumMethodLength ? name : name[..MaximumMethodLength]);
            }
        }

        return frames.ToImmutable();
    }

    private static DotNetEventPipeCounter? ReadCounter(TraceEvent item)
    {
        if (item.PayloadByName("Payload") is not IDictionary<string, object> values ||
            !values.TryGetValue("Name", out object? counterName) || counterName is not string name ||
            name is not ("cpu-usage" or "working-set" or "gc-heap-size" or "gen-0-gc-count" or "gen-1-gc-count" or
                "gen-2-gc-count" or "time-in-gc" or "alloc-rate" or "threadpool-thread-count"
                or "threadpool-queue-length" or
                "threadpool-completed-items-count" or "monitor-lock-contention-count"))
        {
            return null;
        }

        string aggregation = values.ContainsKey("Mean") ? "Mean" : "Increment";
        return values.TryGetValue(aggregation, out object? measurement) && measurement is double value &&
               double.IsFinite(value)
            ? new(item.ProcessID, item.TimeStampRelativeMSec, name, aggregation, value)
            : null;
    }
}