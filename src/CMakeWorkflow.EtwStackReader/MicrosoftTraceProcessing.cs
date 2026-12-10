using System.Globalization;
using CMakeWorkflow.Profiling.Analysis;
using Microsoft.Windows.EventTracing;
using Microsoft.Windows.EventTracing.Cpu;
using Microsoft.Windows.EventTracing.Metadata;
using Microsoft.Windows.EventTracing.Processes;
using Microsoft.Windows.EventTracing.Symbols;

namespace CMakeWorkflow.EtwStackReader;

internal static class MicrosoftTraceProcessing
{
    internal static int Run(string tracePath, string outputPath, string pid, string start, string end, bool scheduler)
    {
        if (!int.TryParse(pid, CultureInfo.InvariantCulture, out int processId) || processId <= 0 ||
            !long.TryParse(start, CultureInfo.InvariantCulture, out long started) ||
            !long.TryParse(end, CultureInfo.InvariantCulture, out long finished) ||
            started < 0 || finished < started || finished > DateTimeOffset.MaxValue.UtcTicks)
        {
            Console.Error.WriteLine("Invalid TraceProcessing target PID or UTC capture window.");
            return 2;
        }

        try
        {
            ProcessTrace(tracePath, outputPath, processId, new(started, finished), scheduler);
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"TraceProcessing: {error.GetType().Name}: {error.Message}");
            return 1;
        }
    }

    private static void ProcessTrace(string tracePath, string outputPath, int processId,
        TraceProcessingSchedule.Window window, bool scheduler)
    {
        string toolkit = Path.Combine(AppContext.BaseDirectory, "wpt");
        TraceProcessorSettings settings = new()
        {
            AllowLostEvents = true,
            SuppressFirstTimeSetupMessage = true,
            ToolkitPath = toolkit,
            CatalogPath = Path.Combine(toolkit, "Catalog")
        };
        using ITraceProcessor trace = TraceProcessor.Create(tracePath, settings);
        IPendingResult<IProcessDataSource> processes = trace.UseProcesses();
        IPendingResult<ICpuSampleDataSource> sampling = trace.UseCpuSamplingData();
        IPendingResult<ICpuSchedulingDataSource>? scheduling = scheduler ? trace.UseCpuSchedulingData() : null;
        IPendingResult<IThreadDataSource>? threads = scheduler ? trace.UseThreads() : null;
        ITraceMetadata metadata = trace.UseMetadata();
        trace.Process();

        IProcess[] candidates = [.. processes.Result.Processes.Where(process => process.Id == processId &&
            window.Intersects(UtcTicks(process.CreateTime), UtcTicks(process.ExitTime))).Take(2)];
        IProcess? target = candidates.Length == 1 ? candidates[0] : null;
        IReadOnlyList<ICpuSample> samples = sampling.Result.Samples;
        TraceProcessingProtocol.Availability status = candidates.Length switch
        {
            0 => TraceProcessingProtocol.Availability.TargetNotFound,
            2 => TraceProcessingProtocol.Availability.AmbiguousTarget,
            _ when samples.Count == 0 => TraceProcessingProtocol.Availability.MissingSamples,
            _ => TraceProcessingProtocol.Availability.Available
        };

        using FileStream output = new(outputPath, FileMode.CreateNew, FileAccess.Write);
        using BinaryWriter writer = new(output);
        TraceProcessingProtocol.WriteHeader(writer, new(status, metadata.LostEventCount,
            metadata.LostBufferCount, sampling.Result.Gaps.Count, metadata.StartTime.UtcTicks, metadata.StopTime.UtcTicks,
            UtcTicks(target?.CreateTime) ?? -1, UtcTicks(target?.ExitTime) ?? -1, target?.ImageName ?? ""));
        long countPosition = output.Position;
        writer.Write(0);
        writer.Write(0);
        int total = 0;
        int written = 0;
        if (status == TraceProcessingProtocol.Availability.Available)
        {
            foreach (ICpuSample sample in samples)
            {
                if (!SameLifetime(sample.Process, target!) || UtcTicks(sample.Timestamp) is not { } utc ||
                    !window.Contains(utc))
                {
                    continue;
                }

                total++;
                // Leave room for a maximum-sized record, including module names.
                if (written == TraceProcessingProtocol.MaximumSamples ||
                    output.Position > (TraceProcessingProtocol.MaximumBytes - (256 * 1024)))
                {
                    continue;
                }

                WriteSample(writer, sample, utc);
                written++;
            }
        }

        long end = output.Position;
        output.Position = countPosition;
        writer.Write(total);
        writer.Write(written);
        if (scheduling is not null && threads is not null)
        {
            output.Position = end;
            TraceProcessingScheduleProtocol.Write(writer,
                MicrosoftTraceScheduling.Analyze(scheduling.Result, threads.Result, target, window));
        }
    }

    internal static bool SameLifetime(IProcess? process, IProcess target) =>
        process is not null && process.Id == target.Id && process.ObjectAddress == target.ObjectAddress &&
        UtcTicks(process.CreateTime) == UtcTicks(target.CreateTime) &&
        UtcTicks(process.ExitTime) == UtcTicks(target.ExitTime);

    internal static long? UtcTicks(TraceTimestamp? timestamp) =>
        timestamp is { HasValue: true } time ? time.DateTimeOffset.UtcTicks : null;

    private static void WriteSample(BinaryWriter writer, ICpuSample sample, long utc)
    {
        IReadOnlyList<StackFrame> frames = sample.Stack?.Frames ?? [];
        // StackEvidence expects leaf-first order. Use the SDK's top frame to identify the leaf.
        IEnumerable<StackFrame> leafFirst = (frames.Count > 1) && (frames[0].Address != sample.TopStackFrame.Address) &&
                                            (frames[^1].Address == sample.TopStackFrame.Address)
            ? frames.Reverse() : frames;
        TraceProcessingProtocol.WriteSample(writer, new(utc, sample.Timestamp.RelativeTimestamp.Nanoseconds, sample.Thread?.Id ?? -1,
            UtcTicks(sample.Thread?.CreateTime) ?? -1, UtcTicks(sample.Thread?.ExitTime) ?? -1,
            sample.Processor, sample.InstructionPointer.Value, sample.Image?.Path,
            Math.Max(0, frames.Count - TraceProcessingProtocol.MaximumFrames),
            [.. leafFirst.Take(TraceProcessingProtocol.MaximumFrames)
                .Select(frame => new TraceProcessingProtocol.Frame(frame.Address.Value, frame.Image?.Path))]));
    }
}
