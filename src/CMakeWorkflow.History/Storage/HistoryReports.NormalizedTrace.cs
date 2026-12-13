using System.Text.Json;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.History.Storage;

internal static partial class HistoryReports
{
    private static async Task ImportNormalizedTraceAsync(ParsedRun run, string id, JsonElement evidence,
        (string Backend, string Trace, string Digest) imported, string directory, Action<string>? guard,
        CancellationToken ct)
    {
        Version(evidence, "traceEvidence", 1);
        string raw = Path.GetFullPath(Path.Combine(directory, imported.Trace));
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (Str(evidence, "captureId") != id || Path.GetFileName(id) != id ||
            Str(evidence, "backend") != imported.Backend
            || Str(evidence, "rawTraceSha256") != imported.Digest
            || !raw.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, comparison)
            || Str(evidence, "rawTrace") is not { } link
            || !raw.Equals(Path.GetFullPath(Path.Combine(directory, link)), comparison)
            || await TraceInputFiles.HashAsync(raw, guard, ct) != imported.Digest)
        {
            throw new InvalidDataException("Normalized trace evidence does not match the saved SHA-256.");
        }

        JsonElement analyses = evidence.GetProperty("analyses");
        if (analyses.ValueKind != JsonValueKind.Array || analyses.GetArrayLength() > 16)
        {
            throw new InvalidDataException("Invalid normalized trace analyses.");
        }

        HashSet<(string Domain, string Metric)> names = [];
        foreach (JsonElement analysis in analyses.EnumerateArray())
        {
            string method = Str(analysis, "method") ?? throw new InvalidDataException("Missing trace analysis method.");
            string domain = Str(analysis, "domain") ?? throw new InvalidDataException("Missing trace analysis domain.");
            if (Str(analysis, "artifact") is { } artifact)
            {
                string? type = (imported.Backend, domain) switch
                {
                    ("lttng", "events") => "ctf-events",
                    ("lttng", "scheduling") => "ctf-scheduler",
                    ("perfetto", "stack-mappings") => "perfetto-evidence",
                    _ => null
                };
                string path = Path.Combine(directory, "traces", "normalized", id + "." + type + ".json");
                if (type is null
                    || !path.Equals(Path.GetFullPath(Path.Combine(directory, artifact)), comparison))
                {
                    throw new InvalidDataException("Invalid normalized trace artifact path.");
                }

                guard?.Invoke(path);
                string digest = await HashFileAsync(path, ct);
                if (Str(analysis, "artifactSha256") is { } recorded && recorded != digest)
                {
                    throw new InvalidDataException("Normalized trace artifact digest differs from its evidence.");
                }

                using JsonDocument document = await ReadAsync(path, ct);
                Version(document.RootElement, path, 1);
                if (Str(document.RootElement, "rawTraceSha256") != imported.Digest ||
                    Str(document.RootElement, "captureId") != id)
                {
                    throw new InvalidDataException("Normalized event types do not match the saved trace.");
                }

                AddArtifact(run, id, type, path, digest, Str(analysis, "status"));
            }

            JsonElement metrics = analysis.GetProperty("measurements");
            if (metrics.ValueKind != JsonValueKind.Array || metrics.GetArrayLength() > 64)
            {
                throw new InvalidDataException("Invalid normalized trace measurements.");
            }

            if (Str(analysis, "status") is not ("observed" or "complete"))
            {
                continue;
            }

            foreach (JsonElement metric in metrics.EnumerateArray())
            {
                if (Str(metric, "status") is "observed" or "complete"
                    && Num(metric, "value") is double value && value >= 0
                    && Str(metric, "name") is { Length: > 0 and <= 80 } name
                    && Str(metric, "unit") is { Length: > 0 and <= 32 } unit && names.Add((domain, name)))
                {
                    run.Measurements.Add(new(run.Run.Id, id, imported.Backend + "." + name, unit, value, id,
                        run.ProfileInputs.GetValueOrDefault(id).Scenario, "analysis.json", method, 0,
                        run.ProfileInputs.GetValueOrDefault(id).Workload, null));
                }
            }
        }
    }
}