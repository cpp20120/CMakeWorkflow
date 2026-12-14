using System.Diagnostics;
using CMakeWorkflow.History.Models;
using CMakeWorkflow.History.Storage;

internal static class EtwSchedulerHistoryTests
{
    internal static async Task RunAsync(string root)
    {
        const string method =
            "Microsoft TraceProcessing ETW correlated scheduling within the target lifetime and capture window";
        string run = Directory.CreateDirectory(Path.Combine(root, "etw-scheduler-history")).FullName;
        string normalized = Directory.CreateDirectory(Path.Combine(run, "traces", "normalized")).FullName;
        await File.WriteAllTextAsync(Path.Combine(run, "scheduler_probe.results.json"), /*lang=json,strict*/ """
            {"captureId":"scheduler_probe","backend":"etw","mode":"scheduler","status":"complete",
             "startedAt":"2026-01-01T00:00:00Z","finishedAt":"2026-01-01T00:00:01Z",
             "rawTrace":"traces/raw/probe.etl","rawTraceSha256":"abc","eventSource":"ETW CPU scheduler"}
            """);
        await File.WriteAllTextAsync(Path.Combine(normalized, "scheduler_probe.etw.json"), $$"""
              {"schemaVersion":1,"backend":"etw","measurementMethod":"{{method}}","schedulingStatus":"partial",
               "targetContextSwitchesIn":0,"targetContextSwitchesOut":1,"targetReadyEvents":2,
               "readyLatencySamples":2,"readyLatencySumMilliseconds":2.5,"scheduledRunningMilliseconds":null,
               "readyLatencyMeanMilliseconds":1.25}
              """);

        using HistoryStore store = new(Path.Combine(root, "etw-scheduler-history.sqlite"));
        _ = await store.ImportAsync(run, false);
        string id = store.Runs(10, null, null, null, null, null).Single().Id;
        HistoryMeasurement zero = store.Metrics(id, "targetContextSwitchesIn", null, null).Single();
        HistoryMeasurement mean = store.Metrics(id, "readyLatencyMeanMilliseconds", null, null).Single();
        if (zero is not { Value: 0, Unit: "events", Variant: "probe.scheduler" } ||
            mean is not { Value: 1.25, Unit: "ms", Variant: "probe.scheduler" } ||
            zero.Method != method || mean.Method != method ||
            store.Metrics(id, "scheduledRunningMilliseconds", null, null).Count != 0)
        {
            throw new UnreachableException(
                "History changed the scheduler method, units, variant, or nullable measurement.");
        }

        Console.WriteLine("PASS SchedulerHistoryPreservesUnknownAndMeasurementMethod");
    }
}