using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Serialization;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Analysis;

public static class ProfileAnalyzer
{
    internal static (int? ExactCount, bool HasSamples) ReadPerfReportSampleCount(string output)
    {
        // A single, unscaled header is the only exact total in the text report.
        MatchCollection headers = Regex.Matches(output, @"(?m)^#[ \t]*Samples:[ \t]*([0-9]+)([KMGTPE]?)(?=\s|$)");
        int? exactCount = headers.Count == 1 && headers[0].Groups[2].Length == 0 &&
                          int.TryParse(headers[0].Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                              out int count)
            ? count
            : null;
        return (exactCount, headers.Any(header => header.Groups[1].ValueSpan.ContainsAnyExcept('0')));
    }

    internal static async Task<WorkflowProfileAnalysis> CaptureMeasurementsAsync(WorkflowProfileEvidence evidence,
        string directory, CancellationToken ct)
    {
        if (evidence.Status is not ("complete" or "succeeded"))
        {
            return new("capture_failed", []);
        }

        string trace = Path.Combine(directory, evidence.RawTrace);
        string id = evidence.CaptureId;
        if (ImportedTraceInput.Supports(evidence.Backend))
        {
            string digest = await ImportedTraceInput.HashAsync(evidence.Backend, trace, ct);
            if (digest != evidence.RawTraceSha256)
            {
                throw new InvalidDataException("Profile trace changed after capture.");
            }

            NormalizedTraceEvidence normalized = new(evidence.Backend, id, evidence.RawTrace, digest);
            string status = evidence.Backend == "lttng"
                ? await LttngTraceAnalyzer.AnalyzeAsync(trace, directory, id, digest, normalized,
                    evidence.TargetProcessId, ct)
                : await PerfettoTraceAnalyzer.AnalyzeAsync(trace, directory, id, digest, normalized,
                    evidence.TargetProcessId, ct);
            return new(status, normalized.Measurements);
        }

        if (evidence is { Backend: "perf", Mode: "counters" })
        {
            Dictionary<string, Counter> counters = await ReadPerfCountersAsync(trace, null, ct);
            bool comparison = id.StartsWith("counters_", StringComparison.Ordinal);
            string? variant = comparison ? id["counters_".Length..]
                : id.StartsWith("capture_", StringComparison.Ordinal) ? id["capture_".Length..] : null;
            List<WorkflowProfileMeasurement> measurements =
            [
                .. counters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair =>
                        new WorkflowProfileMeasurement(pair.Key, pair.Value.Unit, pair.Value.Value, variant,
                            "perf stat"))
            ];
            if (comparison)
            {
                foreach ((string name, Counter counter) in DeriveCounters(counters))
                {
                    measurements.Add(new(name, counter.Unit, counter.Value, variant,
                        "perf stat derived " + counter.Domain));
                }
            }

            return new("complete", measurements);
        }

        if (evidence is
            {
                Backend: "etw",
                Mode: "counters",
                TargetProcessId: { } pid,
                TargetStartedAt: { } start,
                TargetFinishedAt: { } finish,
                CounterConfiguration: { } config
            })
        {
            string configuration = Path.Combine(directory, config);
            if (evidence.CounterConfigurationSha256 != await ProfileArtifactHash.Sha256Async(configuration, ct))
            {
                throw new InvalidDataException("PMC configuration changed after capture.");
            }

            List<WorkflowProfileMeasurement> measurements = [];
            _ = await EtwPmcAnalyzer.AnalyzeAsync(trace, directory, id, configuration, pid, start, finish, ct,
                measurements.Add);
            return new("complete", measurements);
        }

        if (evidence is { Backend: "etw", Mode: "cpu" or "scheduler" })
        {
            EtwAnalysisResult result = await AnalyzeEtwAsync(trace, directory, evidence.RawTraceSha256, evidence.Mode,
                id, evidence.Executable, evidence.TargetProcessId, evidence.TargetStartedAt, evidence.TargetFinishedAt,
                ct);
            return result.Analysis ?? throw new InvalidDataException("ETW analysis has no typed evidence.");
        }

        return new("complete", []);
    }

    private static async Task<EtwAnalysisResult> AnalyzeEtwAsync(string trace, string directory, string? digest,
        string mode, string captureId, string executable, int? pid, DateTimeOffset? started, DateTimeOffset? finished,
        CancellationToken ct)
    {
        bool scheduler = mode == "scheduler" &&
                         Environment.GetEnvironmentVariable(TraceProcessingScheduleProtocol.EnvironmentVariable) ==
                         TraceProcessingScheduleProtocol.OptIn;
        if (OperatingSystem.IsWindows() && (mode == "cpu" || scheduler) && digest is { Length: 64 } &&
            pid is > 0 && started is { } start && finished is { } end && end >= start)
        {
            TraceProcessingAnalyzer worker = new(new ProfileProcess(), TraceProcessingAnalyzer.InstalledReader);
            EtwAnalysisResult? result = await worker.TryAnalyzeAsync(trace, directory, digest,
                new(captureId, executable, pid.Value, start, end, scheduler), ct);
            if (result is not null)
            {
                return result;
            }
        }

        return scheduler
            ? throw new InvalidOperationException(
                "TraceProcessing scheduling requires a scheduler-capable Windows helper and verified capture attribution.")
            : await new EtwTraceAnalyzer().AnalyzeAsync(trace, directory, captureId, executable, pid, started, finished,
                ct);
    }

    public static Task<int> AnalyzeAsync(string directory, CancellationToken ct, bool emitResultPath = true) =>
        AnalyzeAsync(directory, symbolRoot: null, ct, emitResultPath);

    internal static async Task<int> AnalyzeAsync(string directory, string? symbolRoot, CancellationToken ct,
        bool emitResultPath = true)
    {
        directory = Path.GetFullPath(directory);
        using PerfOfflineSymbols? symbols = symbolRoot is null ? null : new(symbolRoot);
        string[] captures = [.. Directory.GetFiles(directory, "*.results.json").Order(StringComparer.Ordinal)];
        if (captures.Length == 0 && Directory.GetFiles(directory, "*.manifest.json").Length == 0)
        {
            throw new FileNotFoundException("No profile capture results or manifests found.", directory);
        }

        JsonArray items = [];
        bool analysisFailed = false;
        foreach (string? capture in captures)
        {
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(capture, ct));
            JsonElement root = document.RootElement;
            string backend = root.GetProperty("backend").GetString()!;
            string mode = root.GetProperty("mode").GetString()!;
            string? recordedStatus = root.TryGetProperty("status", out JsonElement statusElement)
                ? statusElement.GetString()
                : null;
            if (recordedStatus is not null and not ("complete" or "succeeded"))
            {
                items.Add((JsonNode)new JsonObject
                {
                    ["captureId"] = root.GetProperty("captureId").GetString(),
                    ["backend"] = backend,
                    ["mode"] = mode,
                    ["captureStatus"] = recordedStatus,
                    ["analysisStatus"] = "capture_failed"
                });
                analysisFailed = true;
                continue;
            }

            string raw = Path.GetFullPath(Path.Combine(directory, root.GetProperty("rawTrace").GetString()!));
            if (!raw.StartsWith(directory + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new IOException($"Profile trace path escapes the run directory: {raw}");
            }

            if (!File.Exists(raw) && !Directory.Exists(raw))
            {
                throw new FileNotFoundException("Profile trace is missing.", raw);
            }

            bool importedFormat = ImportedTraceInput.Supports(backend);
            bool hasExpectedHash = root.TryGetProperty("rawTraceSha256", out JsonElement expectedHash);
            string? digest = expectedHash.ValueKind == JsonValueKind.String ? expectedHash.GetString() : null;
            if (hasExpectedHash && (digest is null || (importedFormat
                    ? await ImportedTraceInput.HashAsync(backend, raw, ct)
                    : await ProfileArtifactHash.Sha256Async(raw, ct)) != digest))
            {
                throw new IOException($"Profile trace changed after capture: {raw}");
            }

            JsonObject item = new()
            {
                ["captureId"] = root.GetProperty("captureId").GetString(),
                ["backend"] = backend,
                ["mode"] = mode,
                ["rawTrace"] = Path.GetRelativePath(directory, raw),
                ["eventSource"] = root.GetProperty("eventSource").GetString(),
                ["captureStatus"] = root.TryGetProperty("status", out JsonElement captureStatus)
                    ? captureStatus.GetString()
                    : "unknown",
                ["crossPlatformMetricEquivalence"] = false
            };
            NormalizedTraceEvidence? traceEvidence = digest is null
                ? null
                : new(backend,
                    item["captureId"]!.GetValue<string>(), Path.GetRelativePath(directory, raw), digest);
            if (importedFormat)
            {
                string id = item["captureId"]!.GetValue<string>();
                if (digest is null || traceEvidence is null || mode is not ("trace" or "scheduler") || id.Length == 0 ||
                    Path.GetFileName(id) != id)
                {
                    throw new InvalidDataException(
                        "Imported trace analysis requires a stable capture ID and trace digest.");
                }

                try
                {
                    int? target = root.TryGetProperty("targetProcessId", out JsonElement processId)
                                  && processId.ValueKind == JsonValueKind.Number &&
                                  processId.TryGetInt32(out int pid) && pid > 0
                        ? pid
                        : null;
                    string status = backend == "lttng"
                        ? await LttngTraceAnalyzer.AnalyzeAsync(raw, directory, id, digest, traceEvidence, target, ct)
                        : await PerfettoTraceAnalyzer.AnalyzeAsync(raw, directory, id, digest, traceEvidence, target,
                            ct);
                    item["analysisStatus"] = status;
                    if (status == "unavailable")
                    {
                        item["analysisError"] = "The compatible trace decoder is absent or unavailable.";
                        analysisFailed = true;
                    }
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException
                                                  or System.ComponentModel.Win32Exception or JsonException
                                                  or FormatException)
                {
                    traceEvidence.Add("trace",
                        backend == "lttng" ? LttngTraceAnalyzer.Method : PerfettoTraceAnalyzer.Method,
                        "whole capture", null, "failed", []);
                    item["analysisStatus"] = "failed";
                    item["analysisError"] = error.Message;
                    analysisFailed = true;
                }
            }
            else if (backend == "perf" && mode == "counters")
            {
                item["report"] = Path.GetRelativePath(directory, raw);
                JsonObject counters = [];
                List<string> counterWarnings = [];
                Dictionary<string, Counter> rawCounters = await ReadPerfCountersAsync(raw, counterWarnings, ct);
                foreach ((string? eventName, Counter? counter) in rawCounters)
                {
                    counters[eventName] = new JsonObject
                    {
                        ["value"] = JsonValue.Create(counter.Value, ProfileJson.Default.Double),
                        ["unit"] = counter.Unit,
                        ["domain"] = counter.Domain,
                        ["runningPercent"] = counter.RunningPercent is { } percent
                            ? JsonValue.Create(percent, ProfileJson.Default.Double)
                            : null
                    };
                }

                item["counters"] = counters;
                JsonObject derived = [];
                foreach ((string? metric, Counter? signal) in DeriveCounters(rawCounters))
                {
                    derived[metric] = new JsonObject
                    {
                        ["value"] = JsonValue.Create(signal.Value, ProfileJson.Default.Double),
                        ["unit"] = signal.Unit,
                        ["domain"] = signal.Domain,
                        ["quality"] = signal.RunningPercent is null ? "running-fraction-unknown"
                            : signal.RunningPercent < 100 ? "perf-scaled-multiplexed" : "reported-counts"
                    };
                }

                item["derivedCounters"] = derived;
                if (rawCounters.Count > 0 && derived.Count == 0)
                {
                    counterWarnings.Add(
                        "No compatible instructions/cycles event pair; derived PMU metrics unavailable.");
                }

                item["analysisStatus"] = counters.Count == 0 ? "no_supported_counters"
                    : counterWarnings.Count > 0 ? "partial" : "complete";
                if (counterWarnings.Count > 0)
                {
                    JsonArray warnings = [];
                    foreach (string warning in counterWarnings)
                    {
                        warnings.Add((JsonNode?)JsonValue.Create(warning));
                    }

                    item["analysisWarnings"] = warnings;
                }
            }
            else if (backend == "perf")
            {
                if (OperatingSystem.IsLinux() && expectedHash.ValueKind == JsonValueKind.String)
                {
                    try
                    {
                        PerfToolkitAnalyzer worker = new(new ProfileProcess(), PerfToolkitAnalyzer.InstalledReader);
                        JsonObject? toolkit = await worker.TryAnalyzeAsync(raw, directory, expectedHash.GetString()!,
                            item["captureId"]!.GetValue<string>(), ct);
                        if (toolkit is not null)
                        {
                            item["toolkitAnalysis"] = toolkit;
                        }
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException
                                                      or InvalidOperationException
                                                      or System.ComponentModel.Win32Exception)
                    {
                        item["toolkitAnalysis"] = new JsonObject
                        {
                            ["analysisStatus"] = "failed",
                            ["analysisError"] = error.Message
                        };
                    }
                }

                string report = Path.Combine(directory, item["captureId"]!.GetValue<string>() + ".perf-report.txt");
                try
                {
                    string[] reportArgs = ["report", "-i", raw, "--stdio", "--no-children", "--sort", "symbol,dso"];
                    CommandResult result = await CommandExecution.RunAsync("perf",
                        symbols?.Arguments(reportArgs) ?? reportArgs,
                        directory, TimeSpan.FromMinutes(5), symbols?.Environment, ct);
                    ProfileEnvironment.RequireSuccess(result, "perf report");
                    await ProfileArtifactWriter.WriteTextAsync(report, result.Output, ct);
                    item["report"] = Path.GetRelativePath(directory, report);
                    if (mode == "cpu")
                    {
                        string id = item["captureId"]!.GetValue<string>();
                        (string stacks, string? modules) = await PerfStackAnalyzer.AnalyzeWithModulesAsync(raw,
                            directory,
                            id, expectedHash.ValueKind == JsonValueKind.String && Path.GetFileName(id) == id
                                ? expectedHash.GetString()
                                : null, symbols, ct);
                        item["stacks"] = Path.GetRelativePath(directory, stacks);
                        if (modules is not null)
                        {
                            item["modules"] = Path.GetRelativePath(directory, modules);
                        }

                        if (symbols is not null)
                        {
                            item["symbolSource"] = "offline perf symbol root";
                        }

                        JsonObject normalized = JsonNode.Parse(await File.ReadAllTextAsync(stacks, ct))!.AsObject();
                        int normalizedCount = normalized["samples"]!.GetValue<int>();
                        int parsedCount = normalized["parsedSamples"]!.GetValue<int>();
                        string status = normalized["analysisStatus"]!.GetValue<string>();
                        (int? exactCount, bool hasSamples) = ReadPerfReportSampleCount(result.Output);
                        if (hasSamples && (normalizedCount == 0 || parsedCount == 0))
                        {
                            throw new InvalidDataException(
                                "perf report indicates a nonempty capture, but perf script decoded " +
                                $"{normalizedCount} sample headers and {parsedCount} nonempty stacks.");
                        }

                        if (exactCount is int reported)
                        {
                            item["reportedSamples"] = reported;
                            item["sampleCountMatchesReport"] = reported == normalizedCount;
                            if (reported != normalizedCount)
                            {
                                // The two perf interfaces can expose different subsets. Do not
                                // silently claim complete analysis when the counts disagree.
                                status = "partial";
                                item["analysisWarnings"] = new JsonArray(
                                    JsonValue.Create($"perf report counts {reported} samples, " +
                                                     $"but perf script parsed {normalizedCount}; verify event/field selection."));
                            }
                        }

                        if (status == "partial")
                        {
                            JsonArray warnings = item["analysisWarnings"] as JsonArray ?? [];
                            foreach ((string? field, string? description) in new[]
                                     {
                                         ("rejectedRecords", "unrecognized perf script lines"),
                                         ("truncatedFrames", "discarded stack frames"),
                                         ("emptyStackSamples", "samples with no stack frames"),
                                         ("droppedStackSamples", "samples dropped by distinct-stack limit")
                                     })
                            {
                                int count = normalized[field]?.GetValue<int>() ?? 0;
                                if (count > 0)
                                {
                                    warnings.Add(
                                        (JsonNode?)JsonValue.Create(
                                            $"{count} {description}; check normalized stack quality."));
                                }
                            }

                            if (warnings.Count > 0)
                            {
                                item["analysisWarnings"] = warnings;
                            }
                        }

                        item["analysisStatus"] = status;
                        JsonArray hotFunctions = [];
                        foreach (JsonNode? function in normalized["hotFunctions"]!.AsArray().Take(5))
                        {
                            hotFunctions.Add(function?.DeepClone());
                        }

                        item["summary"] = new JsonObject
                        {
                            ["samples"] = normalized["samples"]!.DeepClone(),
                            ["parsedSamples"] = normalized["parsedSamples"]!.DeepClone(),
                            ["symbolizedSamples"] = normalized["symbolizedSamples"]!.DeepClone(),
                            ["fullyResolvedSamples"] = normalized["fullyResolvedSamples"]!.DeepClone(),
                            ["resolvedFrames"] = normalized["resolvedFrames"]!.DeepClone(),
                            ["unresolvedFrames"] = normalized["unresolvedFrames"]!.DeepClone(),
                            ["hotFunctions"] = hotFunctions
                        };
                    }
                    else if (mode == "scheduler")
                    {
                        string id = item["captureId"]!.GetValue<string>();
                        string timeline;
                        if (expectedHash.ValueKind == JsonValueKind.String && Path.GetFileName(id) == id)
                        {
                            bool incomplete = item["toolkitAnalysis"]?["analysisStatus"]?.GetValue<string>() ==
                                              "partial"
                                              || Regex.IsMatch(result.Output,
                                                  @"(?m)^#[ \t]*Total Lost Samples:[ \t]*[1-9]");
                            try
                            {
                                (string file, JsonObject scheduler) = await PerfSchedulerAnalyzer.AnalyzeEvidenceAsync(
                                    raw, directory, id, expectedHash.GetString()!, incomplete, ct);
                                timeline = file;
                                item["schedulerAnalysis"] = scheduler;
                            }
                            catch (IOException error)
                            {
                                timeline = await PerfSchedulerAnalyzer.AnalyzeAsync(raw, directory, id, ct);
                                item["schedulerAnalysis"] = new JsonObject
                                {
                                    ["status"] = "unavailable",
                                    ["reason"] = error.Message
                                };
                            }
                        }
                        else
                        {
                            timeline = await PerfSchedulerAnalyzer.AnalyzeAsync(raw, directory, id, ct);
                        }

                        item["timeline"] = Path.GetRelativePath(directory, timeline);
                        item["analysisStatus"] = "complete";
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // Preserve raw perf.data when stack/scheduler decoding is
                    // unsupported by the perf version or event permissions.
                    item["analysisStatus"] = "failed";
                    item["analysisError"] = error.Message;
                    analysisFailed = true;
                }
            }
            else if (backend == "instruments")
            {
                string report = Path.Combine(directory, item["captureId"]!.GetValue<string>() + ".toc.xml");
                CommandResult result = await CommandExecution.RunAsync("xcrun",
                    ["xctrace", "export", raw, "--toc", "--output", report],
                    directory, TimeSpan.FromMinutes(5), null, ct);
                ProfileEnvironment.RequireSuccess(result, "xctrace export");
                item["report"] = Path.GetRelativePath(directory, report);
            }
            else if (backend == "etw" && mode == "counters" && OperatingSystem.IsWindows())
            {
                string captureId = item["captureId"]!.GetValue<string>();
                string configuration = Path.GetFullPath(Path.Combine(directory,
                    root.GetProperty("counterConfiguration").GetString()!));
                string prefix = directory + Path.DirectorySeparatorChar;
                if (!configuration.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || await ProfileArtifactHash.Sha256Async(configuration, ct)
                    != root.GetProperty("counterConfigurationSha256").GetString())
                {
                    throw new InvalidDataException("PMC configuration is outside the capture or its digest changed.");
                }

                string report = await EtwPmcAnalyzer.AnalyzeAsync(raw, directory, captureId, configuration,
                    root.GetProperty("targetProcessId").GetInt32(),
                    root.GetProperty("targetStartedAt").GetDateTimeOffset(),
                    root.GetProperty("targetFinishedAt").GetDateTimeOffset(), ct);
                item["report"] = Path.GetRelativePath(directory, report);
                using JsonDocument pmc = JsonDocument.Parse(await File.ReadAllTextAsync(report, ct));
                bool complete = pmc.RootElement.GetProperty("counters").EnumerateArray()
                    .All(c => c.GetProperty("status").GetString() == "complete");
                item["analysisStatus"] = complete ? "complete" : "partial";
                item["method"] = "etw-pmc-overflow";
            }
            else if (backend == "etw" && OperatingSystem.IsWindows())
            {
                string captureId = item["captureId"]!.GetValue<string>();
                string captureManifest = Path.Combine(directory, captureId + ".manifest.json");
                using JsonDocument manifest = JsonDocument.Parse(await File.ReadAllTextAsync(captureManifest, ct));
                string executable = manifest.RootElement.GetProperty("executable").GetString()!;
                int? pid = root.TryGetProperty("targetProcessId", out JsonElement pidElement)
                           && pidElement.ValueKind == JsonValueKind.Number
                    ? pidElement.GetInt32()
                    : null;

                static DateTimeOffset? Timestamp(JsonElement record, string key) =>
                    record.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
                                                                      && DateTimeOffset.TryParse(value.GetString(),
                                                                          out DateTimeOffset time)
                        ? time
                        : null;

                EtwAnalysisResult analyzed = await AnalyzeEtwAsync(raw, directory,
                    expectedHash.ValueKind == JsonValueKind.String ? expectedHash.GetString() : null,
                    mode, captureId, executable, pid,
                    Timestamp(root, "targetStartedAt"), Timestamp(root, "targetFinishedAt"), ct);
                item["report"] = Path.GetRelativePath(directory, analyzed.Summary);
                bool hasEventDump = analyzed.EventDump.Length > 0;
                item["eventDump"] = hasEventDump ? Path.GetRelativePath(directory, analyzed.EventDump) : null;
                item["samples"] = Path.GetRelativePath(directory, analyzed.Samples);
                item["stacks"] = Path.Combine("traces", "normalized", captureId + ".stacks.json");
                item["timeline"] = analyzed.Timeline is { } timeline ? Path.GetRelativePath(directory, timeline)
                    : hasEventDump ? Path.Combine("traces", "normalized", captureId + ".timeline.jsonl") : null;
                if (!hasEventDump)
                {
                    item["analysisStatus"] = analyzed.Analysis?.Status;
                    if (analyzed.Analysis?.Status == "unavailable")
                    {
                        item["analysisError"] = "TraceProcessing evidence is unavailable. See the ETW summary.";
                        analysisFailed = true;
                    }
                }

                item["targetProcessId"] = pid;
                if (traceEvidence is not null)
                {
                    LegacyTraceProjection.AddEtw(analyzed.Analysis, item, traceEvidence);
                }

                string normalizedPath = Path.Combine(directory, "traces", "normalized", captureId + ".json");
                JsonObject normalized = File.Exists(normalizedPath)
                    ? JsonNode.Parse(await File.ReadAllTextAsync(normalizedPath, ct))!.AsObject()
                    : [];
                normalized["normalization"] = "target ETW event summary";
                normalized["summary"] = Path.GetRelativePath(directory, analyzed.Summary);
                normalized["samplesFile"] = Path.GetRelativePath(directory, analyzed.Samples);
                await File.WriteAllTextAsync(normalizedPath,
                    normalized.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", ct);
            }
            else if (backend == "etw")
            {
                item["report"] = null;
                item["analysisStatus"] = "ETL conversion requires Windows";
            }
            else
            {
                item["report"] = null;
            }

            if (traceEvidence is not null && backend == "perf")
            {
                LegacyTraceProjection.AddPerf(item, traceEvidence);
            }

            if (traceEvidence is { HasAnalyses: true })
            {
                item["traceEvidence"] = traceEvidence.ToJson();
            }

            items.Add((JsonNode?)item);
        }

        // A failed or interrupted capture has a manifest and a runs.jsonl
        // record, but intentionally has no *.results.json. Iterating only
        // successful captures would falsely describe such a run as complete.
        Dictionary<string, (string? Status, string? Error)> captureJournal =
            await ReadCaptureJournalAsync(directory, ct);
        foreach (string? manifestPath in Directory.GetFiles(directory, "*.manifest.json")
                     .Order(StringComparer.Ordinal))
        {
            using JsonDocument manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
            JsonElement manifestRoot = manifest.RootElement;
            // Use the observed basename for all local paths; never let an
            // untrusted JSON field construct a relative result path.
            const string suffix = ".manifest.json";
            string fileName = Path.GetFileName(manifestPath);
            string captureId = fileName[..^suffix.Length];
            if (!manifestRoot.TryGetProperty("captureId", out JsonElement captureIdElement))
            {
                continue;
            }

            if (captureIdElement.ValueKind != JsonValueKind.String
                || captureIdElement.GetString() != captureId)
            {
                items.Add((JsonNode?)new JsonObject
                {
                    ["captureId"] = captureId,
                    ["analysisStatus"] = "capture_incomplete",
                    ["analysisError"] = "Capture manifest identity does not match its filename."
                });
                analysisFailed = true;
                continue;
            }

            if (File.Exists(Path.Combine(directory, captureId + ".results.json")))
            {
                continue;
            }

            _ = captureJournal.TryGetValue(captureId, out (string? Status, string? Error) failure);
            items.Add((JsonNode?)new JsonObject
            {
                ["captureId"] = captureId,
                ["backend"] = manifestRoot.TryGetProperty("backend", out JsonElement backendValue)
                    ? backendValue.GetString()
                    : null,
                ["mode"] = manifestRoot.TryGetProperty("mode", out JsonElement modeValue)
                    ? modeValue.GetString()
                    : null,
                ["captureStatus"] = failure.Status ?? "missing_result",
                ["analysisStatus"] = "capture_incomplete",
                ["analysisError"] = failure.Error ?? "Capture has a manifest but no committed result."
            });
            analysisFailed = true;
        }

        string resultFile = Path.Combine(directory, "analysis.json");
        await WriteTimingComparisonAsync(directory, ct);
        await WriteCounterComparisonAsync(directory, items, ct);
        await ProfileArtifactWriter.WriteTextAsync(resultFile,
            items.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", ct);
        if (emitResultPath)
        {
            Console.WriteLine($"Profile analysis: {resultFile}");
        }

        return analysisFailed ? 1 : 0;
    }

    private static async Task<Dictionary<string, (string? Status, string? Error)>> ReadCaptureJournalAsync(
        string directory, CancellationToken ct)
    {
        Dictionary<string, (string? Status, string? Error)> journal = new(StringComparer.Ordinal);
        string path = Path.Combine(directory, "runs.jsonl");
        if (!File.Exists(path))
        {
            return journal;
        }

        await foreach (string line in File.ReadLinesAsync(path, ct))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using JsonDocument record = JsonDocument.Parse(line);
                JsonElement root = record.RootElement;
                if (!root.TryGetProperty("captureId", out JsonElement id)
                    || id.ValueKind != JsonValueKind.String
                    || !root.TryGetProperty("status", out JsonElement status)
                    || status.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string? error = root.TryGetProperty("error", out JsonElement message)
                                && message.ValueKind == JsonValueKind.String
                    ? message.GetString()
                    : null;
                journal[id.GetString()!] = (status.GetString(), error);
            }
            catch (JsonException)
            {
                // A torn journal line cannot authorize a successful capture.
                // Manifest-without-result detection below still fails closed.
            }
        }

        return journal;
    }

    private static async Task WriteTimingComparisonAsync(string directory, CancellationToken ct)
    {
        string journal = Path.Combine(directory, "run.json");
        if (!StandaloneWorkflowEvidence.Exists(directory) && !File.Exists(journal))
        {
            return;
        }

        JsonElement report = await ReadWorkflowProjectionAsync(directory, journal, ct);
        Dictionary<string, List<double>> groups = new(StringComparer.Ordinal);
        foreach (JsonElement node in report.GetProperty("nodes").EnumerateArray())
        {
            if (node.GetProperty("kind").GetString() != "run"
                || node.GetProperty("status").GetString() != "succeeded"
                || !node.GetProperty("id").GetString()!.StartsWith("timing_", StringComparison.Ordinal)
                || !node.TryGetProperty("processDurationSeconds", out JsonElement duration)
                || duration.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            string id = node.GetProperty("id").GetString()!;
            int lastUnderscore = id.LastIndexOf('_');
            if (lastUnderscore <= "timing_".Length)
            {
                continue;
            }

            string name = id["timing_".Length..lastUnderscore];
            if (!groups.TryGetValue(name, out List<double>? values))
            {
                groups[name] = values = [];
            }

            values.Add(duration.GetDouble());
        }

        if (groups.Count == 0)
        {
            return;
        }

        KeyValuePair<string, List<double>> baseline = groups.First();

        static double Median(IReadOnlyList<double> values)
        {
            double[] sorted = [.. values.Order()];
            return sorted.Length % 2 == 0
                ? (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2
                : sorted[sorted.Length / 2];
        }

        JsonArray variants = [];
        foreach (KeyValuePair<string, List<double>> group in groups)
        {
            JsonArray seconds = [];
            foreach (double value in group.Value)
            {
                seconds.Add((JsonNode?)JsonValue.Create(value, ProfileJson.Default.Double));
            }

            variants.Add((JsonNode?)new JsonObject
            {
                ["name"] = group.Key,
                ["count"] = group.Value.Count,
                ["seconds"] = seconds,
                ["medianSeconds"] = JsonValue.Create(Median(group.Value), ProfileJson.Default.Double),
                ["ratioToBaseline"] = Median(baseline.Value) > 0
                    ? JsonValue.Create(Median(group.Value) / Median(baseline.Value), ProfileJson.Default.Double)
                    : null
            });
        }

        JsonObject summary = new()
        {
            ["schemaVersion"] = 1,
            ["measurement"] = "uninstrumented process wall time in seconds",
            ["baseline"] = baseline.Key,
            ["variants"] = variants
        };
        string output = Path.Combine(directory, "comparison.json");
        await ProfileArtifactWriter.WriteTextAsync(output, summary.ToJsonString(
            new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = ProfileJson.Default }) + "\n", ct);
    }

    private sealed record Counter(
        double Value,
        string Unit,
        string Domain,
        double? RunningPercent);

    private static string EventDomain(string name) => name.EndsWith(":u", StringComparison.Ordinal)
        ? "user"
        : name.EndsWith(":k", StringComparison.Ordinal)
            ? "kernel"
            : name.Contains(':', StringComparison.Ordinal)
                ? "other"
                : "unspecified";

    private static async Task<Dictionary<string, Counter>> ReadPerfCountersAsync(string path,
        List<string>? warnings, CancellationToken ct)
    {
        Dictionary<string, Counter> counters = new(StringComparer.Ordinal);
        int lineNumber = 0;
        await foreach (string line in File.ReadLinesAsync(path, ct))
        {
            lineNumber++;
            if (line.StartsWith('#') || string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string[] fields = line.Split(',');
            if (fields.Length < 3 || !double.TryParse(fields[0].Trim(),
                                      NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                                  || !double.IsFinite(value) || value < 0)
            {
                if (warnings is { Count: < 32 })
                {
                    warnings.Add($"Line {lineNumber}: unsupported or invalid perf stat measurement.");
                }

                continue;
            }

            string eventName = fields[2].Trim();
            if (eventName.Length == 0)
            {
                if (warnings is { Count: < 32 })
                {
                    warnings.Add($"Line {lineNumber}: missing event name.");
                }

                continue;
            }

            double? runningPercent = fields.Length > 4 && double.TryParse(fields[4].Trim(),
                                                           NumberStyles.Float, CultureInfo.InvariantCulture,
                                                           out double percent)
                                                       && double.IsFinite(percent) && percent is >= 0 and <= 100
                ? percent
                : null;
            counters[eventName] = new Counter(value, fields[1].Trim(),
                EventDomain(eventName), runningPercent);
        }

        return counters;
    }

    // Normalized, dimensionless PMU signals. Missing or unsupported counters
    // remain absent; zero is never substituted for missing PMU data.
    private static Dictionary<string, Counter> DeriveCounters(Dictionary<string, Counter> raw)
    {
        Dictionary<string, Counter> result = new(StringComparer.Ordinal);

        static double? MinimumRunning(Counter a, Counter b) =>
            a.RunningPercent is { } x && b.RunningPercent is { } y ? Math.Min(x, y) : null;

        // A ratio may use only counters captured in the same event domain.
        // perf stat prints already scaled values for multiplexed events; retain
        // that qualification in the result rather than treating a missing
        // or unsupported event as zero.
        (string Suffix, string Name)[] domains =
        [
            (Suffix: "", Name: "unspecified"),
            (Suffix: ":u", Name: "user"), (Suffix: ":k", Name: "kernel")
        ];
        (string Suffix, string Name)[] matching =
        [
            .. domains.Where(d => raw.ContainsKey("instructions" + d.Suffix)
                                  && raw.ContainsKey("cycles" + d.Suffix))
        ];
        if (matching.Length != 1)
        {
            return result;
        }

        (string? Suffix, string? Name) = matching[0];
        Counter instructions = raw["instructions" + Suffix];
        Counter cycles = raw["cycles" + Suffix];
        if (cycles.Value > 0 && instructions.Value > 0)
        {
            result["ipc"] = new Counter(instructions.Value / cycles.Value,
                "instructions/cycle", Name, MinimumRunning(instructions, cycles));
        }

        if (instructions.Value <= 0)
        {
            return result;
        }

        if (raw.TryGetValue("cache-misses" + Suffix, out Counter? misses))
        {
            result["cache_mpki"] = new Counter(1000.0 * misses.Value / instructions.Value,
                "misses/kinstructions", Name, MinimumRunning(instructions, misses));
        }

        if (raw.TryGetValue("branch-misses" + Suffix, out Counter? branchMisses))
        {
            result["branch_mpki"] = new Counter(1000.0 * branchMisses.Value / instructions.Value,
                "misses/kinstructions", Name, MinimumRunning(instructions, branchMisses));
        }

        return result;
    }

    private static async Task WriteCounterComparisonAsync(string directory, JsonArray items, CancellationToken ct)
    {
        Dictionary<string, Dictionary<string, Counter>> variants = new(StringComparer.Ordinal);
        foreach (JsonObject item in items.OfType<JsonObject>())
        {
            if (item["mode"]?.GetValue<string>() != "counters"
                || item["backend"]?.GetValue<string>() != "perf")
            {
                continue;
            }

            string id = item["captureId"]!.GetValue<string>();
            if (!id.StartsWith("counters_", StringComparison.Ordinal))
            {
                continue;
            }

            string name = id["counters_".Length..];
            string raw = Path.Combine(directory, item["rawTrace"]!.GetValue<string>());
            variants[name] = await ReadPerfCountersAsync(raw, null, ct);
        }

        if (variants.Count == 0)
        {
            return;
        }

        List<string> orderedNames = await ReadBuildVariantOrderAsync(directory, ct);
        string baselineName = orderedNames.FirstOrDefault(variants.ContainsKey)
                              ?? (variants.ContainsKey("before")
                                  ? "before"
                                  : variants.Keys.Order(StringComparer.Ordinal).First());
        KeyValuePair<string, Dictionary<string, Counter>> baseline = new(
            baselineName, variants[baselineName]);
        JsonArray rows = [];
        IEnumerable<string> displayOrder = orderedNames.Where(variants.ContainsKey)
            .Concat(variants.Keys.Except(orderedNames, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal));
        Dictionary<string, Counter> baselineDerived = DeriveCounters(baseline.Value);
        foreach (string? name in displayOrder)
        {
            Dictionary<string, Counter> counters = variants[name];
            JsonObject events = [];
            foreach ((string? eventName, Counter? counter) in counters.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                bool compatible = baseline.Value.TryGetValue(eventName, out Counter? reference)
                                  && reference.Unit == counter.Unit && reference.Value > 0
                                  && reference.RunningPercent == 100 && counter.RunningPercent == 100;
                events[eventName] = new JsonObject
                {
                    ["value"] = JsonValue.Create(counter.Value, ProfileJson.Default.Double),
                    ["unit"] = counter.Unit,
                    ["domain"] = counter.Domain,
                    ["runningPercent"] = counter.RunningPercent is { } percent
                        ? JsonValue.Create(percent, ProfileJson.Default.Double)
                        : null,
                    ["ratioToBaseline"] = compatible
                        ? JsonValue.Create(counter.Value / reference!.Value, ProfileJson.Default.Double)
                        : null
                };
            }

            JsonObject derived = [];
            foreach ((string? metric, Counter? signal) in DeriveCounters(counters))
            {
                Counter? reference = baselineDerived.GetValueOrDefault(metric);
                double? ratio = reference is not null && reference.Value > 0
                                                      && reference.Unit == signal.Unit &&
                                                      reference.Domain == signal.Domain
                                                      && reference.RunningPercent == 100 && signal.RunningPercent == 100
                    ? signal.Value / reference.Value
                    : null;
                derived[metric] = new JsonObject
                {
                    ["value"] = JsonValue.Create(signal.Value, ProfileJson.Default.Double),
                    ["unit"] = signal.Unit,
                    ["domain"] = signal.Domain,
                    ["quality"] = signal.RunningPercent is null ? "running-fraction-unknown"
                        : signal.RunningPercent < 100 ? "perf-scaled-multiplexed" : "reported-counts",
                    ["ratioToBaseline"] = ratio is null
                        ? null
                        : JsonValue.Create(ratio.Value, ProfileJson.Default.Double)
                };
            }

            rows.Add((JsonNode?)new JsonObject
            {
                ["name"] = name,
                ["events"] = events,
                ["derived"] = derived
            });
        }

        JsonObject report = new()
        {
            ["schemaVersion"] = 2,
            ["backend"] = "perf stat",
            ["baseline"] = baseline.Key,
            ["comparability"] =
                "Derived metrics require one common event domain. Cross-run ratios require matching domain and non-multiplexed counters; no cross-backend equivalence.",
            ["variants"] = rows
        };
        await ProfileArtifactWriter.WriteTextAsync(Path.Combine(directory, "counter-comparison.json"),
            report.ToJsonString(new JsonSerializerOptions
            { WriteIndented = true, TypeInfoResolver = ProfileJson.Default }) + "\n", ct);
    }

    private static async Task<List<string>> ReadBuildVariantOrderAsync(string directory, CancellationToken ct)
    {
        string path = Path.Combine(directory, "run.json");
        if (!StandaloneWorkflowEvidence.Exists(directory) && !File.Exists(path))
        {
            return [];
        }

        JsonElement report = await ReadWorkflowProjectionAsync(directory, path, ct);
        return
        [
            .. report.GetProperty("nodes").EnumerateArray()
                .Where(x => x.GetProperty("kind").GetString() == "build")
                .Select(x => x.GetProperty("id").GetString()!)
                .Where(x => x.StartsWith("build_", StringComparison.Ordinal))
                .Select(x => x["build_".Length..])
        ];
    }

    private static async Task<JsonElement> ReadWorkflowProjectionAsync(string directory, string path,
        CancellationToken ct)
    {
        if (StandaloneWorkflowEvidence.Exists(directory))
        {
            WorkflowReportSnapshot saved = await WorkflowQueries.ReportAsync(directory, ct);
            return JsonSerializer.SerializeToElement(saved.Report, WorkflowJson.Default.WorkflowReport);
        }

        using JsonDocument document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
        return document.RootElement.Clone();
    }
}