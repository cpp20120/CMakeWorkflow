using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Analysis;
using CMakeWorkflow.Profiling.Capture;
using static CMakeWorkflow.Profiling.Tests.LinuxPerfAnalysisTests;

namespace CMakeWorkflow.Profiling.Tests;

internal static class TraceFormatTests
{
    internal static void SharedContractPreservesSourceAndUnavailable()
    {
        JsonObject item = new()
        {
            ["toolkitAnalysis"] = new JsonObject
            {
                ["cpuSampleMethod"] = "decoder",
                ["cpuSampleStatus"] = "complete",
                ["cpuSamples"] = 0
            },
            ["schedulerAnalysis"] = new JsonObject
            {
                ["status"] = "partial",
                ["running"] = new JsonObject { ["sumNanoseconds"] = 50L },
                ["wakeupLatency"] = null
            }
        };
        NormalizedTraceEvidence perf = new("perf", "target", "raw", "digest");
        LegacyTraceProjection.AddPerf(item, perf);
        using JsonDocument projected = JsonDocument.Parse(perf.ToJson().ToJsonString());
        JsonElement[] analyses = [.. projected.RootElement.GetProperty("analyses").EnumerateArray()];
        Require(analyses[0].GetProperty("method").GetString() == "decoder" &&
                Metric(analyses[0], "cpuSamples").GetProperty("value").GetInt64() == 0 &&
                Metric(analyses[1], "wakeupLatencySum").GetProperty("status").GetString() == "unavailable" &&
                Metric(analyses[1], "wakeupLatencySum").GetProperty("value").ValueKind == JsonValueKind.Null &&
                Metric(analyses[1], "scheduledRunningTime").GetProperty("value").GetInt64() == 50,
            "The normalized contract replaced zero, unavailable data or source-specific duration semantics.");
        NormalizedTraceEvidence etw = new("etw", "target", "etl", "digest");
        LegacyTraceProjection.AddEtw(
            new("complete", [new("scheduledRunningMilliseconds", "ms", 0.125, "v", "ETW worker")]),
            new JsonObject { ["report"] = "analysis.etw.json" }, etw);
        using JsonDocument windows = JsonDocument.Parse(etw.ToJson().ToJsonString());
        JsonElement etwRunning = Metric(windows.RootElement.GetProperty("analyses")[0], "scheduledRunningTime");
        Require(etwRunning.GetProperty("unit").GetString() == "ms" &&
                etwRunning.GetProperty("value").GetDecimal() == 0.125m &&
                !windows.RootElement.GetProperty("crossPlatformMetricEquivalence").GetBoolean(),
            "ETW units or metric comparability changed during projection.");
        Console.WriteLine("PASS " + nameof(SharedContractPreservesSourceAndUnavailable));
    }

    internal static async Task RunAsync(string cli, string fixtures)
    {
        SharedContractPreservesSourceAndUnavailable();
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(5));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-trace-format-tests-");
        try
        {
            cli = Path.GetFullPath(cli);
            fixtures = Path.GetFullPath(fixtures);
            string archive = Path.Combine(fixtures, "lttng-kernel-packet.ctf");
            string unpacked = Path.Combine(temp.FullName, "unpacked");
            await ZipFile.ExtractToDirectoryAsync(archive, unpacked, ct);
            await CtfArchiveAndDirectoryImportSameEventsAsync(cli, temp.FullName, archive, unpacked, ct);
            await CtfLossWithholdsSchedulerDurationsAsync(cli, temp.FullName, fixtures, ct);
            await PerfettoSeparatesSkippedSamplesAndTraceLossAsync(cli, temp.FullName, fixtures, ct);
            await MalformedCtfPreservesInputWithoutPublishingMeasurementsAsync(cli, temp.FullName, ct);
            await MissingDecoderKeepsVerifiedInputAsync(cli, temp.FullName, archive, ct);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task CtfArchiveAndDirectoryImportSameEventsAsync(string cli, string root, string archive,
        string unpacked, CancellationToken ct)
    {
        foreach (string input in new[] { archive, unpacked })
        {
            string run = Path.Combine(root, Directory.Exists(input) ? "dir-run" : "ctf-run");
            using JsonDocument report = await ImportAsync(cli, "lttng", input, run, ct);
            JsonElement evidence = report.RootElement[0].GetProperty("traceEvidence");
            JsonElement events = evidence.GetProperty("analyses")[0];
            Require(Metric(events, "decodedEvents").GetProperty("value").GetInt64() == 17_246 &&
                    Metric(events, "decodedEventTypes").GetProperty("value").GetInt32() == 178 &&
                    evidence.GetProperty("rawTraceSha256").GetString() ==
                    await ProfileArtifactHash.Sha256Async(input, ct) &&
                    Metric(events, "lostEvents").GetProperty("value").ValueKind == JsonValueKind.Null,
                "The saved LTTng packet event counts or loss semantics differ.");
            using JsonDocument detail = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(run, events.GetProperty("artifact").GetString()!), ct));
            Require(detail.RootElement.GetProperty("eventTypes").EnumerateArray()
                        .Sum(row => row.GetProperty("observedEvents").GetInt64()) == 17_246 &&
                    detail.RootElement.GetProperty("rawTraceSha256").GetString() ==
                    evidence.GetProperty("rawTraceSha256").GetString(),
                "CTF event type evidence does not reconcile with decoded events.");
            using JsonDocument history = await ImportHistoryAsync(cli, run, ct);
            Require(history.RootElement.GetProperty("artifacts").EnumerateArray()
                        .Any(artifact => artifact.GetProperty("type").GetString() == "ctf-events") &&
                    history.RootElement.GetProperty("measurements").EnumerateArray().Any(metric =>
                        metric.GetProperty("metric").GetString() == "lttng.decodedEvents" &&
                        metric.GetProperty("value").GetDouble() == 17_246),
                "Native History did not import the normalized LTTng evidence.");
        }

        Console.WriteLine("PASS " + nameof(CtfArchiveAndDirectoryImportSameEventsAsync));
    }

    private static async Task CtfLossWithholdsSchedulerDurationsAsync(string cli, string root, string fixtures,
        CancellationToken ct)
    {
        string run = Path.Combine(root, "ctf-loss-run");
        using JsonDocument report = await ImportAsync(cli, "lttng",
            Path.Combine(fixtures, "lttng-kernel-loss-packet.ctf"), run, ct);
        JsonElement analyses = report.RootElement[0].GetProperty("traceEvidence").GetProperty("analyses");
        JsonElement events = analyses.EnumerateArray().Single(row => row.GetProperty("domain").GetString() == "events");
        JsonElement scheduler = analyses.EnumerateArray()
            .Single(row => row.GetProperty("domain").GetString() == "scheduling");
        Require(events.GetProperty("status").GetString() == "partial" &&
                Metric(events, "lostEvents").GetProperty("value").ValueKind == JsonValueKind.Null &&
                Metric(scheduler, "scheduledRunningTime").GetProperty("value").ValueKind == JsonValueKind.Null &&
                Metric(scheduler, "readyStateTime").GetProperty("value").ValueKind == JsonValueKind.Null &&
                Metric(scheduler, "blockedStateTime").GetProperty("value").ValueKind == JsonValueKind.Null &&
                Metric(scheduler, "wakeupLatency").GetProperty("value").ValueKind == JsonValueKind.Null,
            "CTF discard indication became an exact count or trusted duration.");
        using JsonDocument detail = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(run, scheduler.GetProperty("artifact").GetString()!), ct));
        Require(detail.RootElement.GetProperty("durationsWithheld").GetBoolean(),
            "CTF loss did not invalidate interval reconstruction.");
        using JsonDocument history = await ImportHistoryAsync(cli, run, ct);
        Require(history.RootElement.GetProperty("measurements").EnumerateArray().All(row =>
            row.GetProperty("metric").GetString() is not ("lttng.scheduledRunningTime" or "lttng.readyStateTime"
                or "lttng.blockedStateTime" or "lttng.wakeupLatency")), "History accepted lost CTF durations.");
        Console.WriteLine("PASS " + nameof(CtfLossWithholdsSchedulerDurationsAsync));
    }

    private static async Task PerfettoSeparatesSkippedSamplesAndTraceLossAsync(string cli, string root, string fixtures,
        CancellationToken ct)
    {
        string sampling = await DecompressAsync(Path.Combine(fixtures, "perfetto-sampling.pftrace.gz"), root, ct);
        string sampledRun = Path.Combine(root, "sample-run");
        using JsonDocument report = await ImportAsync(cli, "perfetto", sampling, sampledRun, ct);
        JsonElement analyses = report.RootElement[0].GetProperty("traceEvidence").GetProperty("analyses");
        JsonElement samples = analyses[1];
        JsonElement sched = analyses[3];
        Require(samples.GetProperty("status").GetString() == "partial" &&
                Metric(samples, "cpuSamples").GetProperty("value").GetInt32() == 742 &&
                Metric(samples, "samplesWithCallsite").GetProperty("value").GetInt32() == 684 &&
                Metric(samples, "skippedSamples").GetProperty("value").GetInt32() == 58 &&
                Metric(sched, "scheduledRunningTime").GetProperty("value").GetInt64() == 15_442_609_300,
            "Perfetto changed sample scope or used sample skips as scheduler loss.");
        JsonElement wakeups = Metric(sched, "matchedWakeups").GetProperty("value");
        JsonElement latency = Metric(sched, "wakeupLatency").GetProperty("value");
        Require(wakeups.ValueKind == JsonValueKind.Number && wakeups.GetInt64() > 0
            ? latency.ValueKind == JsonValueKind.Number && latency.GetInt64() >= 0
            : latency.ValueKind == JsonValueKind.Null, "Perfetto published latency without matched wakeups.");
        JsonElement stacks = analyses[2];
        using JsonDocument stackDetail = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(sampledRun, stacks.GetProperty("artifact").GetString()!), ct));
        JsonElement symbols = stackDetail.RootElement.GetProperty("symbols");
        Require(symbols.GetArrayLength() + stackDetail.RootElement.GetProperty("omittedSymbols").GetInt64() ==
                Metric(stacks, "traceSymbolRows").GetProperty("value").GetInt64() &&
                Metric(stacks, "framesWithTraceSymbols").GetProperty("value").GetInt64() <=
                Metric(stacks, "framesWithSymbolSets").GetProperty("value").GetInt64(),
            "Perfetto symbol evidence does not reconcile with the trace tables.");
        await PerfettoTargetMatchesReferenceAsync(cli, root, sampling, ct);
        using JsonDocument history = await ImportHistoryAsync(cli, sampledRun, ct);
        JsonElement[] metrics = [.. history.RootElement.GetProperty("measurements").EnumerateArray()];
        Require(metrics.Any(metric => metric.GetProperty("metric").GetString() == "perfetto.observedThreads") &&
                metrics.All(metric => metric.GetProperty("metric").GetString() != "perfetto.cpuSamples"),
            "History promoted partial Perfetto samples or dropped observed thread metrics.");

        string loss = await DecompressAsync(Path.Combine(fixtures, "perfetto-loss.pftrace.gz"), root, ct);
        using JsonDocument lossy = await ImportAsync(cli, "perfetto", loss, Path.Combine(root, "loss-run"), ct);
        JsonElement lossyAnalyses = lossy.RootElement[0].GetProperty("traceEvidence").GetProperty("analyses");
        Require(Metric(lossyAnalyses[0], "positiveDataLossIndicators").GetProperty("value").GetInt32() == 1 &&
                Metric(lossyAnalyses[3], "schedulerSlices").GetProperty("value").GetInt32() == 9615 &&
                Metric(lossyAnalyses[3], "scheduledRunningTime").GetProperty("value").ValueKind == JsonValueKind.Null &&
                Metric(lossyAnalyses[1], "cpuSamples").GetProperty("value").ValueKind == JsonValueKind.Null,
            "Trace loss or missing CPU samples were represented as trustworthy durations or zeros.");
        Console.WriteLine("PASS " + nameof(PerfettoSeparatesSkippedSamplesAndTraceLossAsync));
    }

    private static async Task PerfettoTargetMatchesReferenceAsync(string cli, string root, string trace,
        CancellationToken ct)
    {
        string processor = Path.Combine(Path.GetDirectoryName(cli)!, "perfetto", "trace_processor_shell");
        const string referenceSql = """
                                    WITH chosen AS (
                                      SELECT p.upid,p.pid,count(*) AS samples FROM perf_sample s
                                      JOIN thread t ON t.utid=s.utid JOIN process p ON p.upid=t.upid
                                      WHERE p.pid>0 AND t.tid>0 AND (SELECT count(*) FROM process q WHERE q.pid=p.pid)=1
                                      GROUP BY p.upid,p.pid ORDER BY samples DESC,p.upid LIMIT 1
                                    )
                                    SELECT pid,upid,samples,
                                      coalesce((SELECT sum(dur) FROM thread_state WHERE utid IN
                                        (SELECT utid FROM thread WHERE upid=chosen.upid AND tid>0)
                                        AND state IN ('R','R+') AND dur>=0),-1) AS ready_ns,
                                      coalesce((SELECT sum(dur) FROM thread_state WHERE utid IN
                                        (SELECT utid FROM thread WHERE upid=chosen.upid AND tid>0)
                                        AND state IN ('S','D') AND dur>=0),-1) AS sleep_ns
                                    FROM chosen;
                                    """;
        string reference = await RunAsync(processor, ["-Q", referenceSql, trace], root, 0, ct);
        string[] lines = reference.Trim().Split('\n', StringSplitOptions.TrimEntries);
        Require(lines.Length == 2, "Reference query did not identify a unique sampled process.");
        long[] values =
        [
            .. lines[1].Split(',').Select(cell => long.Parse(cell,
                System.Globalization.CultureInfo.InvariantCulture))
        ];
        Require(values.Length == 5 && values[0] > 0 && values[2] > 0, "Invalid reference target.");
        string run = Path.Combine(root, "perfetto-target-run");
        _ = await RunAsync(cli, [
            "profile", "import", "perfetto", trace, run, "--target-pid",
            values[0].ToString(System.Globalization.CultureInfo.InvariantCulture)
        ], root, 0, ct);
        using JsonDocument report =
            JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "analysis.json"), ct));
        JsonElement analyses = report.RootElement[0].GetProperty("traceEvidence").GetProperty("analyses");
        JsonElement identity = Domain(analyses, "target-identity");
        Require(Metric(identity, "targetProcessGenerations").GetProperty("value").GetInt64() == 1 &&
                Metric(identity, "targetUniqueProcessId").GetProperty("value").GetInt64() == values[1] &&
                Metric(Domain(analyses, "target-cpu-samples"), "targetCpuSamples").GetProperty("value").GetInt64() ==
                values[2],
            "Perfetto target attribution differs from the reference UPID query.");
        JsonElement scheduler = Domain(analyses, "target-scheduling");
        CheckDuration("targetReadyStateTime", values[3]);
        CheckDuration("targetSleepStateTime", values[4]);

        string absent = Path.Combine(root, "perfetto-absent-target-run");
        _ = await RunAsync(cli, ["profile", "import", "perfetto", trace, absent, "--target-pid", "2147483647"], root, 0,
            ct);
        using JsonDocument missing =
            JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(absent, "analysis.json"), ct));
        JsonElement missingAnalyses = missing.RootElement[0].GetProperty("traceEvidence").GetProperty("analyses");
        Require(Domain(missingAnalyses, "target-cpu-samples").GetProperty("status").GetString() == "unavailable" &&
                Domain(missingAnalyses, "target-scheduling").GetProperty("status").GetString() == "unavailable",
            "A missing target acquired CPU or scheduler evidence.");
        Console.WriteLine("PASS " + nameof(PerfettoTargetMatchesReferenceAsync));

        void CheckDuration(string name, long expected)
        {
            JsonElement value = Metric(scheduler, name).GetProperty("value");
            Require(expected < 0 ? value.ValueKind == JsonValueKind.Null : value.GetInt64() == expected,
                "Perfetto target duration differs from reference: " + name);
        }

        static JsonElement Domain(JsonElement rows, string name) => rows.EnumerateArray().Single(row =>
            row.GetProperty("domain").GetString() == name);
    }

    private static async Task MalformedCtfPreservesInputWithoutPublishingMeasurementsAsync(string cli, string root,
        CancellationToken ct)
    {
        string bad = Path.Combine(root, "broken.ctf");
        await File.WriteAllBytesAsync(bad, [5, 6, 7], ct);
        string run = Path.Combine(root, "bad-run");
        _ = await RunAsync(cli, ["profile", "import", "lttng", bad, run], root, 1, ct);
        using JsonDocument analysis =
            JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "analysis.json"), ct));
        JsonElement evidence = analysis.RootElement[0].GetProperty("traceEvidence");
        string saved = Path.Combine(run, evidence.GetProperty("rawTrace").GetString()!);
        Require((await File.ReadAllBytesAsync(saved, ct)).AsSpan().SequenceEqual(new byte[] { 5, 6, 7 }) &&
                evidence.GetProperty("analyses")[0].GetProperty("status").GetString() == "failed" &&
                evidence.GetProperty("analyses")[0].GetProperty("measurements").GetArrayLength() == 0,
            "Malformed CTF input was discarded or became measurement evidence.");
        Console.WriteLine("PASS " + nameof(MalformedCtfPreservesInputWithoutPublishingMeasurementsAsync));
    }

    private static JsonElement Metric(JsonElement analysis, string name) =>
        analysis.GetProperty("measurements").EnumerateArray().Single(metric =>
            metric.GetProperty("name").GetString() == name);

    private static async Task MissingDecoderKeepsVerifiedInputAsync(string cli, string root, string source,
        CancellationToken ct)
    {
        string standaloneDirectory = Directory.CreateDirectory(Path.Combine(root, "no-decoder")).FullName;
        string standalone = Path.Combine(standaloneDirectory, Path.GetFileName(cli));
        string bundle = Path.GetDirectoryName(cli)!;
        const string decoderDirectory = "perf-toolkit-reader";
        Require(Directory.Exists(Path.Combine(bundle, decoderDirectory)), "Original bundle has no CTF decoder directory.");
        // Preserve the entire runnable publish layout (including CoreCLR, R2R
        // assemblies and native dependencies); remove only the optional decoder.
        foreach (string file in Directory.EnumerateFiles(bundle, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(bundle, file);
            if (relative.StartsWith(decoderDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            string destination = Path.Combine(standaloneDirectory, relative);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        Require(!Directory.Exists(Path.Combine(standaloneDirectory, decoderDirectory)),
            "No-decoder isolation retained the decoder.");
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(standalone, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        string run = Path.Combine(root, "no-decoder-run");
        _ = await RunAsync(standalone, ["profile", "import", "lttng", source, run], root, 1, ct);
        using JsonDocument result =
            JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "analysis.json"), ct));
        JsonElement row = result.RootElement[0];
        JsonElement evidence = row.GetProperty("traceEvidence");
        string saved = Path.Combine(run, evidence.GetProperty("rawTrace").GetString()!);
        Require(row.GetProperty("analysisStatus").GetString() == "unavailable" &&
                evidence.GetProperty("analyses")[0].GetProperty("measurements").GetArrayLength() == 0 &&
                await ProfileArtifactHash.Sha256Async(source, ct) == await ProfileArtifactHash.Sha256Async(saved, ct),
            "Missing CTF support invalidated the import or produced measurements.");
        Console.WriteLine("PASS " + nameof(MissingDecoderKeepsVerifiedInputAsync));
    }

    private static async Task<string> DecompressAsync(string path, string directory, CancellationToken ct)
    {
        string target = Path.Combine(directory, Path.GetFileNameWithoutExtension(path));
        await using FileStream source = File.OpenRead(path);
        await using GZipStream gzip = new(source, CompressionMode.Decompress);
        await using FileStream output = File.Create(target);
        await gzip.CopyToAsync(output, ct);
        return target;
    }

    private static async Task<JsonDocument> ImportAsync(string cli, string format, string input, string run,
        CancellationToken ct)
    {
        _ = await RunAsync(cli, ["profile", "import", format, input, run], Path.GetDirectoryName(run)!, 0, ct);
        return JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "analysis.json"), ct));
    }

    private static async Task<JsonDocument> ImportHistoryAsync(string cli, string run, CancellationToken ct)
    {
        string db = Path.Combine(run, "history.sqlite");
        _ = await RunAsync(cli, ["history", "import", run, "--db", db, "--json"], run, 0, ct);
        using JsonDocument list =
            JsonDocument.Parse(await RunAsync(cli, ["history", "runs", "--db", db, "--json"], run, 0, ct));
        string id = list.RootElement.EnumerateArray().Single().GetProperty("id").GetString()!;
        return JsonDocument.Parse(await RunAsync(cli, ["history", "show", id, "--db", db, "--json"], run, 0, ct));
    }

    private static async Task<string> RunAsync(string cli, string[] arguments, string directory, int code,
        CancellationToken ct)
    {
        CommandResult command = await new ProfileProcess().RunAsync(cli, arguments, directory,
            TimeSpan.FromMinutes(1), null, ct);
        Require(!command.TimedOut && command.ExitCode == code, "Trace CLI failed: " + command.Output);
        return command.Stdout ?? command.Output;
    }
}