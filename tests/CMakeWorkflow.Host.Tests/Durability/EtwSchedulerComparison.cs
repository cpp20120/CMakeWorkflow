using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static class EtwSchedulerComparison
{
    internal const string Selector = "CMAKEWORKFLOW_ETW_SCHEDULER";
    internal const string TraceProcessing = "traceprocessing";
    private const int SamplingMilliseconds = 50;

    private static readonly (string Name, string Unit)[] Metrics =
    [
        ("targetCpuSamples", "samples"),
        ("targetContextSwitchesIn", "events"),
        ("targetContextSwitchesOut", "events"),
        ("targetReadyEvents", "events"),
        ("scheduledRunningMilliseconds", "ms"),
        ("readyLatencySamples", "intervals"),
        ("readyLatencySumMilliseconds", "ms"),
        ("readyLatencyMeanMilliseconds", "ms")
    ];

    internal static async Task CompareAsync(string cli, string captureDirectory, string captureId, string digest,
        string reportPath, CancellationToken ct)
    {
        JsonArray pairs = [];
        bool qualified = true;
        for (int pair = 0; pair < 2; pair++)
        {
            bool candidateFirst = pair % 2 == 1;
            string first = candidateFirst ? TraceProcessing : "legacy";
            string second = candidateFirst ? "legacy" : TraceProcessing;
            Observation left = await MeasureAsync(cli, captureDirectory, captureId, digest, first, ct);
            Observation right = await MeasureAsync(cli, captureDirectory, captureId, digest, second, ct);
            Observation legacy = candidateFirst ? right : left;
            Observation candidate = candidateFirst ? left : right;
            JsonArray comparisons = [];
            bool exact = true;
            foreach ((string name, string unit) in Metrics)
            {
                double? baseline = Metric(legacy.Summary, name);
                double? observed = Metric(candidate.Summary, name);
                bool present = baseline.HasValue && observed.HasValue;
                exact &= present && baseline == observed;
                comparisons.Add(new JsonObject
                {
                    ["metric"] = name,
                    ["unit"] = unit,
                    ["legacy"] = baseline,
                    ["traceProcessing"] = observed,
                    ["difference"] = present ? observed - baseline : null
                });
            }

            qualified &= BothProducedScheduling(legacy, candidate);
            pairs.Add(new JsonObject
            {
                ["order"] = new JsonArray(first, second),
                ["legacy"] = legacy.Details,
                ["traceProcessing"] = candidate.Details,
                ["metricComparison"] = comparisons,
                ["exactParity"] = exact
            });
        }

        JsonObject report = new()
        {
            ["rawTraceSha256"] = digest,
            ["captureId"] = captureId,
            ["sampleIntervalMilliseconds"] = SamplingMilliseconds,
            ["rssMetric"] = "Maximum sampled sum of live working sets for the native CLI and its descendants",
            ["latencyMetric"] = "Wall time from native CLI launch to exit, including artifact publication",
            ["artifactMetric"] = "Bytes of the generated ETW summary, samples, stacks, and timeline",
            ["qualifiedInputsAndOutputs"] = qualified,
            ["pairs"] = pairs
        };
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        await File.WriteAllTextAsync(reportPath,
            report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
        if (!qualified)
        {
            throw new InvalidDataException(
                "A WPR analysis arm did not produce observable scheduling, ready latency, or equivalent artifacts. See " +
                reportPath);
        }
    }

    private static bool BothProducedScheduling(Observation legacy, Observation candidate) =>
        Text(legacy.Summary, "source") == "tracerpt XML export" &&
        Text(candidate.Summary, "workerCapability") == "traceprocessing-scheduler-v1" &&
        HasObservedScheduling(legacy) && HasObservedScheduling(candidate);

    private static bool HasObservedScheduling(Observation run) =>
        run.ExitCode == 0 && run.Samples > 0 && run.ObservedChildren && run.HasArtifactSet &&
        Metric(run.Summary, "targetCpuSamples") is > 0 &&
        Metric(run.Summary, "targetContextSwitchesIn") is > 0 &&
        Metric(run.Summary, "targetContextSwitchesOut") is > 0 &&
        Metric(run.Summary, "targetReadyEvents") is > 0 &&
        Metric(run.Summary, "scheduledRunningMilliseconds") is > 0 &&
        Metric(run.Summary, "readyLatencySamples") is > 0 &&
        Metric(run.Summary, "timelineEventsDropped") == 0 &&
        (Metric(run.Summary, "sampleRowsOmitted") ?? 0) == 0;

    private static async Task<Observation> MeasureAsync(string cli, string captureDirectory, string captureId,
        string digest, string selector, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ETW scheduling comparison requires Windows.");
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-scheduler-arm-");
        try
        {
            string root = temp.FullName;
            string results = captureId + ".results.json";
            using JsonDocument capture =
                JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(captureDirectory, results), ct));
            string rawPath = capture.RootElement.GetProperty("rawTrace").GetString()!;
            string raw = Path.Combine(root, rawPath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
            File.Copy(Path.Combine(captureDirectory, rawPath), raw);
            File.Copy(Path.Combine(captureDirectory, results), Path.Combine(root, results));
            string manifest = captureId + ".manifest.json";
            File.Copy(Path.Combine(captureDirectory, manifest), Path.Combine(root, manifest));
            await VerifyDigestAsync(raw, digest, ct);

            ProcessStartInfo start = new(Path.GetFullPath(cli))
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "profile", "analyze", root }
            };
            start.Environment[Selector] = selector;
            Stopwatch timer = Stopwatch.StartNew();
            using Process process = Process.Start(start) ??
                                    throw new InvalidOperationException("Native profile analysis could not start.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            long peak = 0;
            int samples = 0;
            bool observedChildren = false;
            string? diagnostic;
            try
            {
                DateTime began = process.StartTime.ToUniversalTime();
                Task exit = process.WaitForExitAsync(ct);
                while (!exit.IsCompleted)
                {
                    (long rss, bool hasChildren) = WindowsProcessTreeWorkingSet.Sample(process.Id, began);
                    peak = Math.Max(peak, rss);
                    observedChildren |= hasChildren;
                    samples++;
                    _ = await Task.WhenAny(exit, Task.Delay(SamplingMilliseconds, ct));
                }

                await exit;
                timer.Stop();
                string output = (await stdout) + (await stderr);
                diagnostic = process.ExitCode == 0 ? null : output[..Math.Min(output.Length, 4096)];
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }

            await VerifyDigestAsync(raw, digest, ct);
            string normalized = Path.Combine(root, "traces", "normalized");
            string summaryPath = Path.Combine(normalized, captureId + ".etw.json");
            using JsonDocument? summary = File.Exists(summaryPath)
                ? JsonDocument.Parse(await File.ReadAllTextAsync(summaryPath, ct))
                : null;
            JsonObject artifacts = [];
            long totalBytes = 0;
            bool hasArtifactSet = true;
            foreach (string suffix in new[] { ".etw.json", ".etw-samples.jsonl", ".stacks.json", ".timeline.jsonl" })
            {
                FileInfo artifact = new(Path.Combine(normalized, captureId + suffix));
                hasArtifactSet &= artifact.Exists;
                artifacts[suffix] = artifact.Exists ? artifact.Length : (long?)null;
                totalBytes += artifact.Exists ? artifact.Length : 0;
            }

            string rawDump = Path.Combine(root, captureId + ".events.xml");
            JsonElement evidence = summary?.RootElement.Clone() ?? default;
            JsonObject details = new()
            {
                ["exitCode"] = process.ExitCode,
                ["diagnostic"] = diagnostic,
                ["elapsedMilliseconds"] = timer.Elapsed.TotalMilliseconds,
                ["sampledTreePeakRssBytes"] = samples > 0 ? peak : (long?)null,
                ["rssSamples"] = samples,
                ["observedDecoderProcess"] = observedChildren,
                ["normalizedArtifactBytes"] = artifacts,
                ["normalizedTotalBytes"] = hasArtifactSet ? totalBytes : null,
                ["intermediateEventDumpBytes"] = File.Exists(rawDump) ? new FileInfo(rawDump).Length : 0,
                ["status"] = Text(evidence, "schedulingStatus") ?? Text(evidence, "source"),
                ["lostEvents"] = Metric(evidence, "lostEvents"),
                ["lostBuffers"] = Metric(evidence, "lostBuffers"),
                ["incompleteRunningIntervals"] = Metric(evidence, "incompleteRunningIntervals"),
                ["unpairedReadyEvents"] = Metric(evidence, "unpairedReadyEvents")
            };
            return new(evidence, details, samples, observedChildren, hasArtifactSet, process.ExitCode);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyDigestAsync(string trace, string digest, CancellationToken ct)
    {
        if (await Core.CommandExecution.Sha256Async(trace, ct) != digest)
        {
            throw new InvalidDataException("The scheduler comparison input differs from the original WPR capture.");
        }
    }

    private static double? Metric(JsonElement summary, string name)
    {
        if (summary.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (name == "readyLatencyMeanMilliseconds" && !summary.TryGetProperty(name, out _))
        {
            double? count = Metric(summary, "readyLatencySamples");
            return count > 0 ? Metric(summary, "readyLatencySumMilliseconds") / count : null;
        }

        return summary.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
               value.TryGetDouble(out double number)
            ? number
            : null;
    }

    private static string? Text(JsonElement summary, string name) =>
        summary.ValueKind == JsonValueKind.Object && summary.TryGetProperty(name, out JsonElement value)
            ? value.GetString()
            : null;

    private sealed record Observation(
        JsonElement Summary,
        JsonObject Details,
        int Samples,
        bool ObservedChildren,
        bool HasArtifactSet,
        int ExitCode);
}