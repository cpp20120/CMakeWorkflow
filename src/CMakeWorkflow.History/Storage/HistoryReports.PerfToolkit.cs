using System.Text.Json;

namespace CMakeWorkflow.History.Storage;

internal static partial class HistoryReports
{
    private static async Task ImportPerfSidecarAsync(ParsedRun run, string id, string sidecar,
        (string Trace, string Digest, string Mode) saved, string directory, Func<string, Task<string>> hashAsync,
        CancellationToken ct)
    {
        string type = saved.Mode == "cpu" ? "perf-modules" : "perf-scheduler";
        string expected = Path.Combine(directory, "traces", "normalized", id + "." + type + ".json");
        string raw = Path.GetFullPath(Path.Combine(directory, saved.Trace));
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        if (Path.GetFileName(id) != id || !raw.StartsWith(root, comparison)
                                       || !expected.Equals(Path.GetFullPath(Path.Combine(directory, sidecar)),
                                           comparison))
        {
            throw new InvalidDataException("Invalid perf analysis artifact path.");
        }

        string artifactHash = await hashAsync(expected);
        using JsonDocument document = await ReadAsync(expected, ct);
        JsonElement evidence = document.RootElement;
        Version(evidence, expected, 1);
        if (Str(evidence, "captureId") != id || Str(evidence, "rawTraceSha256") != saved.Digest
                                             || Str(evidence, "rawTrace") is not { } trace
                                             || !raw.Equals(Path.GetFullPath(Path.Combine(directory, trace)),
                                                 comparison)
                                             || await hashAsync(raw) != saved.Digest)
        {
            throw new InvalidDataException("Perf analysis artifact does not match the saved trace SHA-256.");
        }

        AddArtifact(run, id, type, expected, artifactHash,
            Str(evidence, saved.Mode == "cpu" ? "mappingStatus" : "status"));
    }

    private static async Task ImportPerfToolkitAsync(ParsedRun run, string captureId, JsonElement toolkit,
        (string Trace, string Digest, string Mode) saved, string directory, Func<string, Task<string>> hashAsync,
        CancellationToken ct)
    {
        string? status = Str(toolkit, "cpuSampleStatus");
        bool hasCpu = status is "complete" or "partial";
        string? events = Obj(toolkit, "scheduling") is { } scheduling ? Str(scheduling, "events") : null;
        if (!hasCpu && events is null)
        {
            return;
        }

        string rawPath = Path.GetFullPath(Path.Combine(directory, saved.Trace));
        string comparisonRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) +
                                Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string? analyzed = Str(toolkit, "rawTrace");
        if (Str(toolkit, "workerCapability") != "perfdata-v2" || Str(toolkit, "rawTraceSha256") != saved.Digest
                                                              || !rawPath.StartsWith(comparisonRoot, comparison) ||
                                                              analyzed is null
                                                              || !rawPath.Equals(
                                                                  Path.GetFullPath(Path.Combine(directory, analyzed)),
                                                                  comparison)
                                                              || await hashAsync(rawPath) != saved.Digest)
        {
            throw new InvalidDataException("Perf Toolkit evidence does not match the saved trace SHA-256.");
        }

        if (Path.GetFileName(captureId) != captureId)
        {
            throw new InvalidDataException("Invalid Perf Toolkit capture ID.");
        }

        string normalized = Path.Combine(directory, "traces", "normalized");

        bool MatchesPath(string? recorded, string path) =>
            recorded is not null && path.Equals(Path.GetFullPath(Path.Combine(directory, recorded)), comparison);

        if (events is not null)
        {
            string schedulePath = Path.Combine(normalized, captureId + ".perf-toolkit-schedule.jsonl");
            if (!MatchesPath(events, schedulePath))
            {
                throw new InvalidDataException("Invalid Perf Toolkit scheduler artifact path.");
            }

            AddArtifact(run, captureId, "perf-toolkit-schedule", schedulePath, await hashAsync(schedulePath));
        }

        if (!hasCpu)
        {
            return;
        }

        const string method = "Microsoft LinuxTracepoints binary CPU samples";
        if (Str(toolkit, "cpuSampleMethod") != method || Str(toolkit, "cpuSampleUnit") != "samples"
                                                      || Str(toolkit, "attribution") != "entire trace" ||
                                                      !toolkit.TryGetProperty("cpuSamples", out JsonElement value)
                                                      || value.ValueKind != JsonValueKind.Number ||
                                                      !value.TryGetInt64(out long samples) || samples < 0)
        {
            throw new InvalidDataException("Invalid Perf Toolkit CPU evidence.");
        }

        string samplePath = Path.Combine(normalized, captureId + ".perf-toolkit-samples.jsonl");
        string stackPath = Path.Combine(normalized, captureId + ".perf-toolkit-stacks.json");
        if (!MatchesPath(Str(toolkit, "samples"), samplePath) || !MatchesPath(Str(toolkit, "stacks"), stackPath))
        {
            throw new InvalidDataException("Invalid Perf Toolkit artifact path.");
        }

        AddArtifact(run, captureId, "perf-toolkit-samples", samplePath, await hashAsync(samplePath), status);
        string stackHash = await hashAsync(stackPath);
        using JsonDocument document = await ReadAsync(stackPath, ct);
        Version(document.RootElement, stackPath, 2);
        if (Str(document.RootElement, "captureId") != captureId
            || Str(document.RootElement, "rawTraceSha256") != saved.Digest)
        {
            throw new InvalidDataException("Perf Toolkit stacks do not match the saved capture.");
        }

        AddArtifact(run, captureId, "perf-toolkit-stacks", stackPath, stackHash,
            Str(document.RootElement, "analysisStatus"));
        if (status == "complete" && saved.Mode == "cpu")
        {
            run.Measurements.Add(new(run.Run.Id, captureId, "perfToolkitCpuSamples", "samples", samples, captureId,
                run.ProfileInputs.GetValueOrDefault(captureId).Scenario, "analysis.json", method, 0,
                run.ProfileInputs.GetValueOrDefault(captureId).Workload, null));
        }
    }
}