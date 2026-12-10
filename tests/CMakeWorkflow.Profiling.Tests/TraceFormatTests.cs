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
        LegacyTraceProjection.AddEtw(new("complete", [new("scheduledRunningMilliseconds", "ms", 0.125, "v", "ETW worker")]),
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
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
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
                evidence.GetProperty("rawTraceSha256").GetString() == await ProfileArtifactHash.Sha256Async(input, ct) &&
                Metric(events, "lostEvents").GetProperty("value").ValueKind == JsonValueKind.Null,
                "The saved LTTng packet event counts or loss semantics differ.");
            using JsonDocument detail = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(run, events.GetProperty("artifact").GetString()!), ct));
            Require(detail.RootElement.GetProperty("eventTypes").EnumerateArray()
                .Sum(row => row.GetProperty("observedEvents").GetInt64()) == 17_246 &&
                detail.RootElement.GetProperty("rawTraceSha256").GetString() == evidence.GetProperty("rawTraceSha256").GetString(),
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
            Metric(sched, "scheduledRunningTime").GetProperty("value").GetInt64() == 15_442_609_300 &&
            Metric(sched, "wakeupLatency").GetProperty("value").ValueKind == JsonValueKind.Null,
            "Perfetto changed sample scope or used sample skips as scheduler loss.");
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

    private static async Task MalformedCtfPreservesInputWithoutPublishingMeasurementsAsync(string cli, string root,
        CancellationToken ct)
    {
        string bad = Path.Combine(root, "broken.ctf");
        await File.WriteAllBytesAsync(bad, [5, 6, 7], ct);
        string run = Path.Combine(root, "bad-run");
        _ = await RunAsync(cli, ["profile", "import", "lttng", bad, run], root, 1, ct);
        using JsonDocument analysis = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "analysis.json"), ct));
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
        File.Copy(cli, standalone);
        string sqlite = OperatingSystem.IsWindows() ? "e_sqlite3.dll" : "libe_sqlite3.so";
        File.Copy(Path.Combine(Path.GetDirectoryName(cli)!, sqlite), Path.Combine(standaloneDirectory, sqlite));
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(standalone, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        string run = Path.Combine(root, "no-decoder-run");
        _ = await RunAsync(standalone, ["profile", "import", "lttng", source, run], root, 1, ct);
        using JsonDocument result = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "analysis.json"), ct));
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
        using JsonDocument list = JsonDocument.Parse(await RunAsync(cli, ["history", "runs", "--db", db, "--json"], run, 0, ct));
        string id = list.RootElement.EnumerateArray().Single().GetProperty("id").GetString()!;
        return JsonDocument.Parse(await RunAsync(cli, ["history", "show", id, "--db", db, "--json"], run, 0, ct));
    }

    private static async Task<string> RunAsync(string cli, string[] arguments, string directory, int code, CancellationToken ct)
    {
        CommandResult command = await new ProfileProcess().RunAsync(cli, arguments, directory,
            TimeSpan.FromMinutes(1), null, ct);
        Require(!command.TimedOut && command.ExitCode == code, "Trace CLI failed: " + command.Output);
        return command.Stdout ?? command.Output;
    }
}
