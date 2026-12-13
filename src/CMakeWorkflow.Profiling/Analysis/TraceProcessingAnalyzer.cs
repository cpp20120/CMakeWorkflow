using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Analysis;

internal sealed class TraceProcessingAnalyzer(IProfileProcess process, string reader)
{
    internal sealed record Target(
        string CaptureId,
        string Executable,
        int ProcessId,
        DateTimeOffset Started,
        DateTimeOffset Finished,
        bool Scheduler = false);

    internal static string InstalledReader => Path.Combine(AppContext.BaseDirectory, "etw-stack-reader",
        "CMakeWorkflow.EtwStackReader.exe");

    internal async Task<EtwAnalysisResult?> TryAnalyzeAsync(string trace, string directory, string digest,
        Target target, CancellationToken ct)
    {
        if (!File.Exists(reader))
        {
            return null;
        }

        string workerDirectory = Path.GetDirectoryName(reader)!;
        CommandResult capabilities = await process.RunAsync(reader, ["--capabilities"], workerDirectory,
            TimeSpan.FromSeconds(15), null, ct);
        if (!capabilities.TimedOut && capabilities.ExitCode == 2)
        {
            // Deployments built before capability discovery reported unknown arguments with exit code 2.
            return null;
        }

        RequireSuccess(capabilities, "capability discovery");
        string capability = target.Scheduler
            ? TraceProcessingScheduleProtocol.Capability
            : TraceProcessingProtocol.Capability;
        if (!(capabilities.Stdout ?? capabilities.Output).Split('\n', StringSplitOptions.TrimEntries)
            .Contains(capability, StringComparer.Ordinal))
        {
            return null;
        }

        // On Windows this sharing mode prevents changes or replacement while the worker opens the ETL.
        await using FileStream input = File.OpenRead(trace);
        string actualDigest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
        if (!string.Equals(digest, actualDigest, StringComparison.Ordinal))
        {
            throw new InvalidDataException("ETL SHA-256 differs from the capture evidence.");
        }

        DirectoryInfo staging = Directory.CreateTempSubdirectory("cmw-traceprocessing-");
        try
        {
            string response = Path.Combine(staging.FullName, "response.bin");
            CommandResult result = await process.RunAsync(reader,
                [
                    target.Scheduler ? TraceProcessingScheduleProtocol.Command : TraceProcessingProtocol.Command,
                    Path.GetFullPath(trace), response,
                    target.ProcessId.ToString(CultureInfo.InvariantCulture),
                    target.Started.UtcTicks.ToString(CultureInfo.InvariantCulture),
                    target.Finished.UtcTicks.ToString(CultureInfo.InvariantCulture)
                ],
                workerDirectory, TimeSpan.FromMinutes(15), null, ct);
            RequireSuccess(result, "ETL processing");
            return await ProjectAsync(response, directory, trace, actualDigest, target, ct);
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    private static void RequireSuccess(CommandResult result, string operation)
    {
        if (result.TimedOut)
        {
            throw new InvalidOperationException($"TraceProcessing worker timed out during {operation}.");
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"TraceProcessing worker failed during {operation} (exit {result.ExitCode}): {result.Output.Trim()}");
        }
    }

    private static async Task<EtwAnalysisResult> ProjectAsync(string response, string directory, string trace,
        string digest, Target target, CancellationToken ct)
    {
        using BinaryReader reader = new(File.OpenRead(response));
        TraceProcessingProtocol.Header header = TraceProcessingProtocol.ReadHeader(reader,
            target.Scheduler ? TraceProcessingScheduleProtocol.MaximumSectionBytes : 0);
        int total = reader.ReadInt32();
        int recorded = reader.ReadInt32();
        if (recorded < 0 || total < recorded || recorded > TraceProcessingProtocol.MaximumSamples ||
            (header.Status != TraceProcessingProtocol.Availability.Available && total != 0))
        {
            throw new InvalidDataException("Invalid TraceProcessing sample counts.");
        }

        string normalized = Path.Combine(directory, "traces", "normalized");
        _ = Directory.CreateDirectory(normalized);
        string samplesPath = Path.Combine(normalized, target.CaptureId + ".etw-samples.jsonl");
        string summaryPath = Path.Combine(normalized, target.CaptureId + ".etw.json");
        string temporary = samplesPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        StackEvidence stacks = new();
        TraceProcessingSchedule.Result? scheduling;
        try
        {
            await using (StreamWriter samples = new(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write)))
            {
                await WriteSamplesAsync(reader, samples, stacks, target, recorded, ct);
            }

            scheduling = target.Scheduler
                ? TraceProcessingScheduleProtocol.Read(reader, new(target.Started.UtcTicks, target.Finished.UtcTicks))
                : null;
            if (reader.BaseStream.Position != reader.BaseStream.Length)
            {
                throw new InvalidDataException("Unexpected trailing data in TraceProcessing response.");
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, samplesPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        return await WriteSummaryAsync(directory, trace, digest, target, header, total, recorded,
            summaryPath, samplesPath, stacks, scheduling, ct);
    }

    private static async Task WriteSamplesAsync(BinaryReader reader, StreamWriter samples, StackEvidence stacks,
        Target target, int recorded, CancellationToken ct)
    {
        int truncated = 0;
        for (int i = 0; i < recorded; i++)
        {
            ct.ThrowIfCancellationRequested();
            TraceProcessingProtocol.Sample sample = TraceProcessingProtocol.ReadSample(reader);
            if (sample.UtcTicks < target.Started.UtcTicks || sample.UtcTicks > target.Finished.UtcTicks)
            {
                throw new InvalidDataException("TraceProcessing sample outside the target capture window.");
            }

            string[] frames = [.. sample.Frames.Select(frame => FormatAddress(frame.Address))];
            JsonArray modules = [];
            foreach (TraceProcessingProtocol.Frame frame in sample.Frames)
            {
                modules.Add((JsonNode?)OptionalText(frame.Module));
            }

            truncated += sample.TruncatedFrames;
            stacks.Add(frames);
            JsonObject row = new()
            {
                ["timestamp"] = FormatUtc(sample.UtcTicks),
                ["traceNanoseconds"] = sample.TraceNanoseconds,
                ["processId"] = target.ProcessId,
                ["threadId"] = sample.ThreadId < 0 ? (int?)null : sample.ThreadId,
                ["threadStartedAt"] = FormatUtc(sample.ThreadStartUtcTicks),
                ["threadFinishedAt"] = FormatUtc(sample.ThreadEndUtcTicks),
                ["cpu"] = sample.Cpu,
                ["event"] = "SampledProfile",
                ["instructionPointer"] = FormatAddress(sample.InstructionPointer),
                ["module"] = OptionalText(sample.Module),
                ["rawStack"] = frames.Length == 0 ? null : string.Join(';', frames),
                ["stackModules"] = modules,
                ["stackTruncated"] = sample.TruncatedFrames > 0
            };
            await samples.WriteLineAsync(row.ToJsonString().AsMemory(), ct);
        }

        stacks.RecordParseQuality(recorded > 0, rejected: 0, truncated);
    }

    private static async Task<EtwAnalysisResult> WriteSummaryAsync(string directory, string trace, string digest,
        Target target, TraceProcessingProtocol.Header header, int total, int recorded, string summaryPath,
        string samplesPath, StackEvidence stacks, TraceProcessingSchedule.Result? scheduling, CancellationToken ct)
    {
        string method = scheduling is null
            ? "Microsoft TraceProcessing ETW CPU samples within the target lifetime and capture window"
            : TraceProcessingScheduleEvidence.Method;
        bool available = header.Status == TraceProcessingProtocol.Availability.Available;
        bool incomplete = (header.LostEvents > 0) || (header.LostBuffers > 0) || (header.SampleGaps > 0) ||
                          (header.TraceStartUtcTicks > target.Started.UtcTicks) ||
                          (header.TraceEndUtcTicks < target.Finished.UtcTicks);
        string status = !available ? "unavailable" : incomplete ? "partial" : "complete";
        JsonObject stackReport = stacks.ToJson("etw", target.CaptureId);
        stackReport["projectedFromTargetSamples"] = available ? total : (int?)null;
        stackReport["sampleRowsOmitted"] = total - recorded;
        string stackPath = Path.Combine(Path.GetDirectoryName(summaryPath)!, target.CaptureId + ".stacks.json");
        await ProfileArtifactWriter.WriteTextAsync(stackPath, stackReport.ToJsonString() + "\n", ct);

        JsonObject summary = new()
        {
            ["schemaVersion"] = 1,
            ["backend"] = "etw",
            ["source"] = "Microsoft TraceProcessing",
            ["cpuSampleSource"] = "Microsoft TraceProcessing",
            ["engineVersion"] = TraceProcessingProtocol.EngineVersion,
            ["workerCapability"] = scheduling is null
                ? TraceProcessingProtocol.Capability
                : TraceProcessingScheduleProtocol.Capability,
            ["rawTrace"] = Path.GetRelativePath(directory, trace),
            ["rawTraceSha256"] = digest,
            ["analysisStatus"] = status,
            ["cpuSampleAvailability"] = header.Status.ToString(),
            ["targetProcessId"] = target.ProcessId,
            ["targetExecutable"] = target.Executable,
            ["observedImageName"] = OptionalText(header.ImageName),
            ["targetStartedAt"] = target.Started.ToString("O", CultureInfo.InvariantCulture),
            ["targetFinishedAt"] = target.Finished.ToString("O", CultureInfo.InvariantCulture),
            ["observedProcessStartedAt"] = FormatUtc(header.ProcessStartUtcTicks),
            ["observedProcessFinishedAt"] = FormatUtc(header.ProcessEndUtcTicks),
            ["attribution"] = "target PID, observed process lifetime and capture window",
            ["traceStartedAt"] = FormatUtc(header.TraceStartUtcTicks),
            ["traceFinishedAt"] = FormatUtc(header.TraceEndUtcTicks),
            ["timestampDomain"] = "TraceProcessing relative nanoseconds and ETL clock converted to UTC",
            ["lostEvents"] = header.LostEvents,
            ["lostBuffers"] = header.LostBuffers,
            ["cpuSampleGaps"] = header.SampleGaps,
            ["targetCpuSamples"] = available ? total : (int?)null,
            ["sampleRowsRecorded"] = recorded,
            ["sampleRowsOmitted"] = total - recorded,
            ["samplesFile"] = Path.GetRelativePath(directory, samplesPath),
            ["symbolResolution"] = "trace module identities and virtual addresses with PDB resolution disabled",
            ["unsupportedCapabilities"] = new JsonArray("scheduling", "ready-thread latency", "PMC"),
            ["measurementMethod"] = method,
            ["measurementSemantics"] = "Unweighted sampling observations, in samples."
        };
        string variant = target.CaptureId.StartsWith("scheduler_", StringComparison.Ordinal)
            ? target.CaptureId["scheduler_".Length..] + ".scheduler"
            : target.CaptureId.StartsWith("capture_", StringComparison.Ordinal)
                ? target.CaptureId["capture_".Length..] + ".cpu"
                : target.CaptureId;
        List<WorkflowProfileMeasurement> measurements =
            available ? [new("targetCpuSamples", "samples", total, variant, method)] : [];
        string? timeline = null;
        if (scheduling is not null)
        {
            TraceProcessingScheduleEvidence evidence = new(header, scheduling, target);
            evidence.AddSummary(summary, measurements, variant);
            status = measurements.Count == 0
                ? "unavailable"
                : status == "complete" && evidence.Status == "complete"
                    ? "complete"
                    : "partial";
            summary["analysisStatus"] = status;
            timeline = Path.Combine(Path.GetDirectoryName(summaryPath)!, target.CaptureId + ".timeline.jsonl");
            await evidence.WriteTimelineAsync(timeline, ct);
        }

        await ProfileArtifactWriter.WriteTextAsync(summaryPath, summary.ToJsonString() + "\n", ct);
        return new EtwAnalysisResult("", summaryPath, samplesPath, total,
            checked((int)(scheduling?.Totals.In ?? 0)), checked((int)(scheduling?.Totals.Ready ?? 0)))
        {
            Analysis = new(status, measurements),
            Timeline = timeline
        };
    }

    private static string? FormatUtc(long ticks) => ticks == -1
        ? null
        : new DateTimeOffset(ticks, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);

    private static string FormatAddress(long address) => FormattableString.Invariant($"0x{address:x}");

    private static string? OptionalText(string? value) => string.IsNullOrEmpty(value) ? null : value;
}