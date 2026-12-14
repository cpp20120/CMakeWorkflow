using System.Diagnostics.CodeAnalysis;
using CMakeWorkflow.History.Models;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.History.Storage;

namespace CMakeWorkflow.History.Analysis;

public static class HistoryComparison
{
    /// <summary>Compares process durations in two SHA-256-bound reports without reading referenced artifacts.</summary>
    public static async Task<HistoryDifference> CompareWorkflowTimingAsync(string baselinePath, string baselineSha256,
        string candidatePath, string candidateSha256, CancellationToken ct)
    {
        HistoryDetail baseline = await ReadTimingAsync(baselinePath, baselineSha256, ct);
        HistoryDetail candidate = await ReadTimingAsync(candidatePath, candidateSha256, ct);
        List<HistoryDifference> rows = Compare(baseline, candidate);
        return rows.Count == 1
            ? rows[0]
            : throw new InvalidDataException("Expected one benchmark timing series in each experiment.");
    }

    private static async Task<HistoryDetail> ReadTimingAsync(string path, string sha256, CancellationToken ct)
    {
        string fullPath = Path.GetFullPath(path);
        ParsedRun? parsed = await HistoryReports.ParseWorkflowAsync(Path.GetDirectoryName(fullPath)!, fullPath,
            sha256, null, ct, includeSupplemental: false);
        return parsed?.Run.Status == "succeeded"
            ? new(parsed.Run, parsed.Nodes, parsed.Measurements, [])
            : throw new InvalidDataException("Benchmark comparison requires successful workflow reports.");
    }

    private static HistoryStats Stats(IEnumerable<double> values)
    {
        HistorySampleSummary summary = HistorySampleSummary.Calculate(values)!;
        return new(summary.Count, summary.Median, summary.Min, summary.Max, summary.Mean, summary.StandardDeviation);
    }

    [SuppressMessage("Design", "CA1002",
        Justification = "Selected comparisons return the existing owned Host comparison row payload.")]
    public static List<HistoryDifference> CompareSelected(HistoryDetail baseline, HistoryDetail candidate,
        HistoryComparisonSelection selection)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentException.ThrowIfNullOrWhiteSpace(selection.Metric);
        bool invalid = (selection.BaselineVariant is null) != (selection.CandidateVariant is null) ||
                       (selection.AllowDifferentBuildEnvironments &&
                        (string.IsNullOrWhiteSpace(selection.BaselineEnvironment) ||
                         string.IsNullOrWhiteSpace(selection.CandidateEnvironment)));
        return invalid
            ? throw new ArgumentException(
                "Select both variants when remapping, and pin both environment identities to allow a difference.",
                nameof(selection))
            : CompareCore(SelectSeries(baseline, selection.BaselineVariant),
                SelectSeries(candidate, selection.CandidateVariant), selection);

        HistoryDetail SelectSeries(HistoryDetail detail, string? variant) => detail with
        {
            Measurements =
            [
                .. detail.Measurements.Where(row => row.Metric == selection.Metric &&
                                                    (variant is null || row.Variant == variant) &&
                                                    (selection.Scenario is null || row.Scenario == selection.Scenario))
                    .Select(row => variant is null ? row : row with { Variant = selection.BaselineVariant })
            ]
        };
    }

    [SuppressMessage("Design", "CA1002",
        Justification =
            "Produces the owned comparison-row list consumed by HistoryCommand.Compare and the Host history/compare response; this is an implementation result, not a Client SDK signature.")]
    public static List<HistoryDifference> Compare(HistoryDetail baseline, HistoryDetail candidate)
        => CompareCore(baseline, candidate, null);

    private static List<HistoryDifference> CompareCore(HistoryDetail baseline, HistoryDetail candidate,
        HistoryComparisonSelection? selection)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        static string Key(HistoryMeasurement m) => string.Join("\u001f", m.Metric, m.Variant, m.Scenario);
        // Inventory bytes describe retained files, without a workload or a measurement environment.
        Dictionary<string, List<HistoryMeasurement>> a = baseline.Measurements
            .Where(m => m.Metric != "artifact_result_bytes").GroupBy(Key).ToDictionary(x => x.Key, x => x.ToList());
        Dictionary<string, List<HistoryMeasurement>> b = candidate.Measurements
            .Where(m => m.Metric != "artifact_result_bytes").GroupBy(Key).ToDictionary(x => x.Key, x => x.ToList());
        List<HistoryDifference> rows = [];
        if (a.Count == 0 && b.Count == 0)
        {
            return
            [
                new("*", "", null, null, "", "missing",
                    "Neither run contains indexed measurements.", null, null, null, null)
            ];
        }

        foreach (string? key in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
        {
            _ = a.TryGetValue(key, out List<HistoryMeasurement>? left);
            _ = b.TryGetValue(key, out List<HistoryMeasurement>? right);
            HistoryMeasurement representative = (left ?? right)![0];
            string unit = representative.Unit;
            string method = representative.Method;
            string status = "compatible";
            string? reason = null;
            if (left is null || right is null)
            {
                status = "missing";
                reason = left is null ? "Baseline has no measurements." : "Candidate has no measurements.";
            }
            else if (left.Select(x => (x.Unit, x.Method, x.Workload, x.Environment, x.Direction)).Distinct().Count() !=
                     1
                     || right.Select(x => (x.Unit, x.Method, x.Workload, x.Environment, x.Direction)).Distinct()
                         .Count() != 1
                     || left[0].Unit != right[0].Unit || left[0].Method != right[0].Method
                     || left[0].Direction != right[0].Direction)
            {
                status = "incompatible";
                reason = "Units, measurement methods or declared directions differ.";
            }
            else if (left[0].Workload != right[0].Workload)
            {
                status = "incompatible";
                reason = "Recorded workload arguments differ.";
            }
            else if (baseline.Run.HostId is null || candidate.Run.HostId is null)
            {
                status = "unverified";
                reason = "Stable local host identity is not recorded.";
            }
            else if (baseline.Run.HostId != candidate.Run.HostId)
            {
                status = "incompatible";
                reason = "Runs were recorded on different local hosts.";
            }
            else if (baseline.Run.EnvironmentFingerprint is null || candidate.Run.EnvironmentFingerprint is null)
            {
                status = "unverified";
                reason = "Host environment characteristics are missing or changed during a run.";
            }
            else if (baseline.Run.Environment is not
            {
                CpuModel: not null, Architecture: not null,
                LogicalProcessors: > 0, OperatingSystem: not null, KernelVersion: not null
            }
                     || candidate.Run.Environment is not
                     {
                         CpuModel: not null, Architecture: not null,
                         LogicalProcessors: > 0, OperatingSystem: not null, KernelVersion: not null
                     })
            {
                status = "unverified";
                reason = "Essential host characteristics are missing.";
            }
            else if (baseline.Run.EnvironmentFingerprint != candidate.Run.EnvironmentFingerprint)
            {
                status = "incompatible";
                reason = "Recorded host environment characteristics differ.";
            }
            else if (baseline.Run.Environment with { HostId = null, Fingerprint = null }
                     != candidate.Run.Environment with { HostId = null, Fingerprint = null })
            {
                status = "incompatible";
                reason = "Recorded host environment characteristics differ despite matching fingerprints.";
            }
            else if (left[0].Environment is null || right[0].Environment is null)
            {
                status = "unverified";
                reason = "Build configuration or toolchain identity is not recorded.";
            }
            else if ((selection?.BaselineEnvironment is { } expectedBaseline &&
                      left[0].Environment != expectedBaseline) ||
                     (selection?.CandidateEnvironment is { } expectedCandidate &&
                      right[0].Environment != expectedCandidate))
            {
                status = "incompatible";
                reason = "A recorded build environment differs from its expected identity.";
            }
            else if (left[0].Environment != right[0].Environment)
            {
                status = selection?.AllowDifferentBuildEnvironments == true ? "intentional" : "incompatible";
                reason = status == "intentional"
                    ? "Explicitly allowed build environments differ. Descriptive comparison only."
                    : "Recorded build or environment characteristics differ.";
            }

            if (status is "compatible" or "unverified")
            {
                if (baseline.Run.ManifestHash is not null && candidate.Run.ManifestHash is not null)
                {
                    if (baseline.Run.ManifestHash != candidate.Run.ManifestHash)
                    {
                        status = "unverified";
                        reason = "Workflow manifest hashes differ; comparability is unverified.";
                    }
                }
                else if (baseline.Run.Workflow != candidate.Run.Workflow)
                {
                    status = "unverified";
                    reason = "Workflow contents cannot be matched from recorded metadata.";
                }
            }

            HistoryStats? ls = left is null ? null : Stats(left.Select(x => x.Value));
            HistoryStats? rs = right is null ? null : Stats(right.Select(x => x.Value));
            if (status == "compatible")
            {
                reason =
                    "Recorded characteristics match; frequencies and background load are not attested. Descriptive comparison only.";
            }

            double? change = status is "compatible" or "intentional" ? rs!.Median - ls!.Median : null;
            rows.Add(new(representative.Metric, unit, representative.Variant,
                representative.Scenario, method, status, reason, ls, rs, change,
                change is not null && ls!.Median != 0 ? change / ls.Median * 100 : null)
            {
                BaselineRunId = baseline.Run.Id,
                CandidateRunId = candidate.Run.Id,
                BaselineVariant = selection?.BaselineVariant ?? representative.Variant,
                CandidateVariant = selection?.CandidateVariant ?? representative.Variant,
                BaselineEnvironment = left?[0].Environment,
                CandidateEnvironment = right?[0].Environment,
                RunsSucceeded = baseline.Run.Status == "succeeded" && candidate.Run.Status == "succeeded"
            });
        }

        return rows;
    }
}