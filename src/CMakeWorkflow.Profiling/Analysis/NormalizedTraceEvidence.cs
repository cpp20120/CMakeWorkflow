using System.Text.Json.Nodes;
using CMakeWorkflow.Core;

namespace CMakeWorkflow.Profiling.Analysis;

internal sealed class NormalizedTraceEvidence(string backend, string captureId, string rawPath, string digest)
{
    private readonly JsonArray analyses = [];
    private readonly List<WorkflowProfileMeasurement> measurements = [];
    internal bool HasAnalyses => analyses.Count > 0;
    internal IReadOnlyList<WorkflowProfileMeasurement> Measurements => measurements;

    internal readonly record struct Metric(string Name, string Unit, decimal? Value, string Status);

    internal static Metric Measure(string name, string unit, decimal? value, string quality = "observed")
    {
        string status = Status(quality);
        return value is null || status is "unavailable" or "failed"
            ? new(name, unit, null, status == "failed" ? "failed" : "unavailable")
            : new(name, unit, value, status);
    }

    internal void Add(string domain, string method, string scope, string? clock, string status,
        IReadOnlyList<Metric> metrics, string? artifact = null, string? artifactDigest = null)
    {
        JsonArray values = [];
        foreach (Metric metric in metrics)
        {
            values.Add((JsonNode)new JsonObject
            {
                ["name"] = metric.Name,
                ["value"] = metric.Value,
                ["unit"] = metric.Unit,
                ["status"] = metric.Status
            });
            if (status is "observed" or "complete" && metric.Status is "observed" or "complete"
                                                   && metric.Value is decimal value)
            {
                measurements.Add(new(backend + "." + metric.Name, metric.Unit, (double)value, captureId, method));
            }
        }

        analyses.Add((JsonNode)new JsonObject
        {
            ["domain"] = domain,
            ["method"] = method,
            ["scope"] = scope,
            ["clock"] = clock,
            ["status"] = Status(status),
            ["measurements"] = values,
            ["artifact"] = artifact,
            ["artifactSha256"] = artifactDigest
        });
    }

    internal JsonObject ToJson() => new()
    {
        ["schemaVersion"] = 1,
        ["backend"] = backend,
        ["captureId"] = captureId,
        ["rawTrace"] = rawPath,
        ["rawTraceSha256"] = digest,
        ["crossPlatformMetricEquivalence"] = false,
        ["analyses"] = analyses
    };

    private static string Status(string status) => status switch
    {
        "complete" or "observed" or "partial" or "unavailable" or "failed" => status,
        "decoded" or "recorded" => "observed",
        "unsupported_format" => "failed",
        _ => "unavailable"
    };
}