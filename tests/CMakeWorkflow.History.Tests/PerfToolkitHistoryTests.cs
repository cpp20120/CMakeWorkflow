using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CMakeWorkflow.History.Models;
using CMakeWorkflow.History.Storage;

internal static class PerfToolkitHistoryTests
{
    internal static async Task RunAsync(string root)
    {
        const string method = "Microsoft LinuxTracepoints binary CPU samples";
        string run = Directory.CreateDirectory(Path.Combine(root, "perf-toolkit-history")).FullName;
        string normalized = Directory.CreateDirectory(Path.Combine(run, "traces", "normalized")).FullName;
        JsonArray analysis = [];
        foreach (string capture in new[] { "zero", "partial" })
        {
            string raw = Path.Combine(run, capture + ".perf.data");
            byte[] data = [1, 2, 3];
            await File.WriteAllBytesAsync(raw, data);
            string digest = Convert.ToHexStringLower(SHA256.HashData(data));
            await File.WriteAllTextAsync(Path.Combine(run, capture + ".results.json"), $$"""
                  {"captureId":"{{capture}}","backend":"perf","mode":"cpu","status":"complete",
                   "startedAt":"2026-01-01T00:00:00Z","finishedAt":"2026-01-01T00:00:01Z",
                   "rawTrace":"{{capture}}.perf.data","rawTraceSha256":"{{digest}}","eventSource":"perf record"}
                  """);
            await File.WriteAllTextAsync(Path.Combine(normalized, capture + ".stacks.json"), /*lang=json,strict*/ """{"schemaVersion":2}""");
            await File.WriteAllTextAsync(Path.Combine(normalized, capture + ".perf-toolkit-stacks.json"), $$"""
                  {"schemaVersion":2,"captureId":"{{capture}}","rawTraceSha256":"{{digest}}","analysisStatus":"unavailable"}
                  """);
            await File.WriteAllTextAsync(Path.Combine(normalized, capture + ".perf-toolkit-samples.jsonl"), "");
            analysis.Add(new JsonObject
            {
                ["captureId"] = capture,
                ["backend"] = "perf",
                ["mode"] = "cpu",
                ["toolkitAnalysis"] = new JsonObject
                {
                    ["schemaVersion"] = 2,
                    ["workerCapability"] = "perfdata-v2",
                    ["cpuSampleMethod"] = method,
                    ["cpuSampleUnit"] = "samples",
                    ["cpuSampleStatus"] = capture == "zero" ? "complete" : "partial",
                    ["cpuSamples"] = capture == "zero" ? 0 : 7,
                    ["attribution"] = "entire trace",
                    ["rawTrace"] = capture + ".perf.data",
                    ["rawTraceSha256"] = digest,
                    ["samples"] = $"traces/normalized/{capture}.perf-toolkit-samples.jsonl",
                    ["stacks"] = $"traces/normalized/{capture}.perf-toolkit-stacks.json"
                }
            });
        }

        await File.WriteAllTextAsync(Path.Combine(run, "analysis.json"), analysis.ToJsonString());
        using HistoryStore store = new(Path.Combine(root, "perf-toolkit-history.sqlite"));
        _ = await store.ImportAsync(run, false);
        string id = store.Runs(10, null, null, null, null, null).Single().Id;
        HistoryDetail detail = store.Show(id);
        HistoryMeasurement count = store.Metrics(id, "perfToolkitCpuSamples", null, null).Single();
        if (count is not { Value: 0, Unit: "samples", Variant: "zero" } || count.Method != method ||
            detail.Artifacts.Count(artifact => artifact.Type == "cpu-stacks") != 2 ||
            detail.Artifacts.Count(artifact => artifact.Type == "perf-toolkit-stacks") != 2 ||
            detail.Artifacts.Count(artifact => artifact.Type == "perf-toolkit-samples") != 2)
        {
            throw new UnreachableException(
                "History lost the zero sample count, accepted the partial count, or mixed stack evidence.");
        }

        await File.WriteAllBytesAsync(Path.Combine(run, "zero.perf.data"), [4, 5, 6]);
        using HistoryStore fresh = new(Path.Combine(root, "perf-toolkit-invalid.sqlite"));
        try
        {
            _ = await fresh.ImportAsync(run, false);
            throw new UnreachableException("History accepted perf evidence for changed raw bytes.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("SHA-256", StringComparison.Ordinal))
        {
            Console.WriteLine("PASS PerfToolkitHistoryPreservesZeroAndValidatesEvidence");
        }
    }
}