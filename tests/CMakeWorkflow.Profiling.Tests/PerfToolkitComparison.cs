using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Analysis;
using CMakeWorkflow.Profiling.Capture;
using static CMakeWorkflow.Profiling.Tests.PerfToolkitBinaryTests;

namespace CMakeWorkflow.Profiling.Tests;

internal static class PerfToolkitComparison
{
    private static readonly string[] SwitchFields = ["-F", "trace:comm,pid,tid,cpu,time,event,trace"];

    internal static async Task RunAsync(string worker, string input, bool scheduling)
    {
        string trace = Path.GetFullPath(input);
        string executable = Path.GetFullPath(worker);
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-perf-comparison-");
        try
        {
            long rawBytes = new FileInfo(trace).Length;
            string hash = await ProfileArtifactHash.Sha256Async(trace, CancellationToken.None);
            Console.WriteLine(new JsonObject { ["rawBytes"] = rawBytes, ["rawSha256"] = hash }.ToJsonString());
            for (int round = 0; round < 4; round++)
            {
                string directory = Directory.CreateDirectory(Path.Combine(temp.FullName,
                    round.ToString(CultureInfo.InvariantCulture))).FullName;
                (JsonObject Evidence, string Projection) current;
                (JsonObject Evidence, string Projection) legacy;
                if (round % 2 == 0)
                {
                    current = await MeasureWorkerAsync(executable, trace, directory, scheduling);
                    legacy = await MeasureLegacyAsync(trace, directory, scheduling);
                }
                else
                {
                    legacy = await MeasureLegacyAsync(trace, directory, scheduling);
                    current = await MeasureWorkerAsync(executable, trace, directory, scheduling);
                }

                Require(current.Projection == legacy.Projection, "The equivalent projections differ.");
                Console.WriteLine(new JsonObject
                {
                    ["round"] = round + 1,
                    ["worker"] = current.Evidence,
                    ["perf"] = legacy.Evidence,
                    ["equivalentArtifactBytes"] = Encoding.UTF8.GetByteCount(current.Projection),
                    ["projectionSha256"] = Convert.ToHexStringLower(
                        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(current.Projection)))
                }.ToJsonString());
            }

            Require(await ProfileArtifactHash.Sha256Async(trace, CancellationToken.None) == hash,
                "The trace changed during comparison.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    internal static async Task CheckSwitchParityAsync(string trace, string directory, string[] rows)
    {
        string script = await RunAsync("perf", ["script", "--ns", "-i", trace, .. SwitchFields], directory);
        string[] fromPerf = PerfSwitches(script);
        List<string> fromWorker = [];
        foreach (string text in rows)
        {
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement row = document.RootElement;
            fromWorker.Add(SwitchKey(row.GetProperty("cpu").GetUInt32(), row.GetProperty("perfNanoseconds").GetUInt64(),
                row.GetProperty("previousThreadId").GetUInt32(), row.GetProperty("nextThreadId").GetUInt32()));
        }

        Require(fromPerf.Length == 285 && fromWorker.Order(StringComparer.Ordinal).SequenceEqual(fromPerf),
            "The scheduler CPU, timestamp, or switched thread IDs differ from perf script.");
        Console.WriteLine("PASS PerfToolkitCookedSwitchesMatchPerfScript");
    }

    private static string SwitchKey(uint cpu, ulong time, uint previous, uint next) =>
        FormattableString.Invariant($"{cpu}/{time}/{previous}/{next}");

    private static string[] PerfSwitches(string script)
    {
        MatchCollection switches = Regex.Matches(script,
            @"(?m)^.*\[(\d+)\]\s+(\d+\.\d+):[ \t]+sched:sched_switch:.*?prev_pid=(\d+).*?next_pid=(\d+)");
        return [.. switches.Select(match =>
            SwitchKey(uint.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture),
                (ulong)(decimal.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture) * 1_000_000_000),
                uint.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture),
                uint.Parse(match.Groups[4].ValueSpan, CultureInfo.InvariantCulture))).Order(StringComparer.Ordinal)];
    }

    private static async Task<(JsonObject Evidence, string Projection)> MeasureWorkerAsync(
        string worker, string trace, string directory, bool scheduling)
    {
        string response = Path.Combine(directory, "worker.bin");
        Stopwatch timer = Stopwatch.StartNew();
        (_, long rss) = await TimedAsync(worker, [PerfToolkitProtocol.AnalysisCommand, trace, response], "worker", directory);
        using BinaryReader reader = new(File.OpenRead(response));
        PerfToolkitProtocol.Analysis data = PerfToolkitProtocol.ReadAnalysis(reader, CancellationToken.None);
        Require(data.ReachedEndOfFile && data.LossRecords == 0 && data.RejectedSamples == 0,
            "Worker records must be complete for the paired comparison.");
        string projection;
        if (scheduling)
        {
            PerfToolkitProtocol.ScheduleRow[] switches =
                [.. data.Schedule.Where(row => row.Event == PerfToolkitProtocol.ScheduleEvent.Switch)];
            Require(switches.Length > 0 && switches.LongLength == data.Switches.Cooked &&
                    data.Switches.Decoded == data.Switches.Cooked,
                "The worker must retain every switch row for the paired comparison.");
            projection = string.Join('\n', switches.Select(row => SwitchKey(row.Cpu!.Value, row.Nanoseconds!.Value,
                row.PreviousTid!.Value, row.NextTid!.Value)).Order(StringComparer.Ordinal)) + "\n";
        }
        else
        {
            Require(data.CpuSamples is > 0 && data.CpuSamples == data.Samples.Length,
                "Worker CPU records must fit the row limit for the paired comparison.");
            string[] samples = [.. data.Samples.Select(row =>
                CpuKey(row.Pid!.Value, row.Tid!.Value, row.Nanoseconds!.Value, row.Period!.Value))];
            projection = CpuProjection(data.CpuSamples!.Value, samples);
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "worker.projection"), projection);
        return (new JsonObject
        {
            ["elapsedMilliseconds"] = timer.Elapsed.TotalMilliseconds,
            ["peakChildRssBytes"] = rss,
            ["intermediateBytes"] = reader.BaseStream.Length,
            ["recordedCallchainSamples"] = data.SamplesWithCallchains
        }, projection);
    }

    private static async Task<(JsonObject Evidence, string Projection)> MeasureLegacyAsync(string trace, string directory,
        bool scheduling)
    {
        if (!scheduling)
        {
            return await MeasurePerfAsync(trace, directory);
        }

        Stopwatch timer = Stopwatch.StartNew();
        (string script, long rss) = await TimedAsync("perf", ["script", "--ns", "-i", trace, .. SwitchFields],
            "switches", directory);
        string[] switches = PerfSwitches(script);
        Require(switches.Length > 0, "perf script did not expose scheduler switch records.");
        string projection = string.Join('\n', switches) + "\n";
        await File.WriteAllTextAsync(Path.Combine(directory, "perf.projection"), projection);
        return (new JsonObject
        {
            ["elapsedMilliseconds"] = timer.Elapsed.TotalMilliseconds,
            ["peakChildRssBytes"] = rss,
            ["intermediateBytes"] = Encoding.UTF8.GetByteCount(script),
            ["switches"] = switches.Length
        }, projection);
    }

    private static async Task<(JsonObject Evidence, string Projection)> MeasurePerfAsync(string trace, string directory)
    {
        Stopwatch timer = Stopwatch.StartNew();
        (string report, long reportRss) = await TimedAsync("perf",
            ["report", "-i", trace, "--stdio", "--no-children", "--sort", "symbol,dso"], "report", directory);
        (string script, long scriptRss) = await TimedAsync("perf",
            ["script", "--ns", "-i", trace, "-F", "comm,pid,tid,time,period,event,ip,sym,dso"], "script", directory);
        (int? count, _) = ProfileAnalyzer.ReadPerfReportSampleCount(report);
        using StringReader text = new(script);
        StackEvidence stacks = await PerfStackAnalyzer.ParseAsync(text, CancellationToken.None);
        MatchCollection identities = Regex.Matches(script, @"(?m)^.*?[ \t]+(\d+)/(\d+)[ \t]+(\d+\.\d+):[ \t]+(\d+)[ \t]+\S+:");
        Require(count is > 0 && count == stacks.Samples && identities.Count == stacks.Samples,
            "perf report and perf script disagree or the sample projection is incomplete.");
        string[] samples = [.. identities.Select(row =>
            CpuKey(uint.Parse(row.Groups[1].ValueSpan, CultureInfo.InvariantCulture),
                uint.Parse(row.Groups[2].ValueSpan, CultureInfo.InvariantCulture), Nanoseconds(row.Groups[3].ValueSpan),
                ulong.Parse(row.Groups[4].ValueSpan, CultureInfo.InvariantCulture)))];
        string projection = CpuProjection(count!.Value, samples);
        await File.WriteAllTextAsync(Path.Combine(directory, "perf.projection"), projection);
        JsonObject stackSummary = stacks.ToJson("perf", "comparison");
        return (new JsonObject
        {
            ["elapsedMilliseconds"] = timer.Elapsed.TotalMilliseconds,
            ["peakChildRssBytes"] = Math.Max(reportRss, scriptRss),
            ["intermediateBytes"] = Encoding.UTF8.GetByteCount(report) + Encoding.UTF8.GetByteCount(script),
            ["parsedStackSamples"] = stacks.Samples,
            ["resolvedLeafSamples"] = stackSummary["parsedSamples"]!.GetValue<int>() -
                stackSummary["unknownLeafFrames"]!.GetValue<int>()
        }, projection);
    }

    private static string CpuProjection(long count, string[] samples) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} samples\n")
        + string.Join('\n', samples.Order(StringComparer.Ordinal)) + "\n";

    private static string CpuKey(uint pid, uint tid, ulong nanoseconds, ulong period) =>
        FormattableString.Invariant($"{pid}/{tid}/{nanoseconds}/{period}");

    private static ulong Nanoseconds(ReadOnlySpan<char> seconds) =>
        (ulong)(decimal.Parse(seconds, CultureInfo.InvariantCulture) * 1_000_000_000);

    private static async Task<(string Output, long Rss)> TimedAsync(string executable, string[] arguments,
        string name, string directory)
    {
        string rssFile = Path.Combine(directory, name + ".rss");
        string output = await RunAsync("/usr/bin/time", ["-f", "%M", "-o", rssFile, executable, .. arguments], directory);
        long rss = long.Parse(await File.ReadAllTextAsync(rssFile), CultureInfo.InvariantCulture);
        return (output, rss * 1024);
    }

    private static async Task<string> RunAsync(string executable, string[] arguments, string directory)
    {
        CommandResult command = await new ProfileProcess().RunAsync(executable, arguments, directory,
            TimeSpan.FromMinutes(1), new Dictionary<string, string?> { ["LC_ALL"] = "C" }, CancellationToken.None);
        ProfileEnvironment.RequireSuccess(command, executable);
        return command.Stdout ?? command.Output;
    }
}
