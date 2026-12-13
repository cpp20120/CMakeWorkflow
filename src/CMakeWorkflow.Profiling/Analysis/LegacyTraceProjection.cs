using System.Globalization;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using static CMakeWorkflow.Profiling.Analysis.NormalizedTraceEvidence;

namespace CMakeWorkflow.Profiling.Analysis;

internal static class LegacyTraceProjection
{
    internal static void AddPerf(JsonObject item, NormalizedTraceEvidence evidence)
    {
        if (item["toolkitAnalysis"] is JsonObject toolkit)
        {
            string status = Text(toolkit, "cpuSampleStatus") ?? "unavailable";
            evidence.Add("cpu-samples", Text(toolkit, "cpuSampleMethod") ?? "Microsoft Performance Toolkit",
                "supported CPU events across the trace", "recorded perf clock", status,
                [
                    Measure("cpuSamples", "samples", Number(toolkit["cpuSamples"]), status),
                    Measure("samplesWithRecordedCallchains", "samples",
                        Number(toolkit["samplesWithRecordedCallchains"]), status)
                ],
                Text(toolkit, "samples"));
        }

        if (item["summary"] is JsonObject stacks)
        {
            string status = Text(item, "analysisStatus") ?? "unavailable";
            evidence.Add("cpu-samples", "Linux perf script", "parsed sample headers across the trace",
                "recorded perf clock",
                status, [
                    Measure("cpuSamples", "samples", Number(stacks["samples"]), status),
                    Measure("symbolizedSamples", "samples", Number(stacks["symbolizedSamples"]), status)
                ], Text(item, "stacks"));
        }

        if (item["schedulerAnalysis"] is JsonObject scheduler)
        {
            string status = Text(scheduler, "status") ?? "unavailable";
            evidence.Add("scheduling", Text(scheduler, "method") ?? "Linux perf paired scheduler events",
                "observed task generations across the recording", "recorded perf clock", status,
                [
                    Measure("schedulerSwitchRecords", "records", Number(scheduler["observedSwitchRecords"]), status),
                    Measure("scheduledRunningTime", "ns", Number(scheduler["running"]?["sumNanoseconds"]), status),
                    Measure("readyStateTime", "ns", Number(scheduler["ready"]?["sumNanoseconds"]), status),
                    Measure("blockedStateTime", "ns", Number(scheduler["blocked"]?["sumNanoseconds"]), status),
                    Measure("wakeupLatencySum", "ns", Number(scheduler["wakeupLatency"]?["sumNanoseconds"]), status)
                ],
                Text(scheduler, "artifact"));
        }

        if (Text(item, "modules") is { } modules)
        {
            evidence.Add("stack-mappings", "Linux perf MMAP/MMAP2", "recorded mapping events", "recorded perf clock",
                "observed", [], modules);
        }
    }

    internal static void AddEtw(WorkflowProfileAnalysis? etw, JsonObject item, NormalizedTraceEvidence evidence)
    {
        if (etw is null)
        {
            return;
        }

        foreach (IGrouping<(string Domain, string Method), WorkflowProfileMeasurement> group in
                 etw.Measurements.GroupBy(measurement => (
                     measurement.Name == "targetCpuSamples" ? "cpu-samples" : "scheduling", measurement.Method)))
        {
            Metric[] metrics =
            [
                .. group.Select(metric => Measure(metric.Name switch
                {
                    "targetCpuSamples" => "cpuSamples",
                    "scheduledRunningMilliseconds" => "scheduledRunningTime",
                    "readyLatencySumMilliseconds" => "readyLatencySum",
                    _ => metric.Name
                }, metric.Unit, (decimal)metric.Value, etw.Status))
            ];
            evidence.Add(group.Key.Domain, group.Key.Method, "captured target scope reported by the ETW analyzer",
                "ETW trace clock",
                etw.Status, metrics, Text(item, "report"));
        }

        if (etw.Measurements.Count == 0)
        {
            evidence.Add("trace", "ETW", "captured target", "ETW trace clock", etw.Status, [], Text(item, "report"));
        }
    }

    private static string? Text(JsonObject parent, string key) => parent[key]?.GetValue<string>();

    private static decimal? Number(JsonNode? value) => decimal.TryParse(value?.ToJsonString(),
        NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
        ? number
        : null;
}