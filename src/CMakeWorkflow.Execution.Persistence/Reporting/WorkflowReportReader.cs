using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.CMake.Recovery;

namespace CMakeWorkflow.CMake.Reporting;

/// <summary>Reads standalone or legacy workflow reports without invoking the planner or executor.</summary>
public static class WorkflowReportReader
{
    public static async Task<WorkflowReportSnapshot> ReportAsync(string directory, CancellationToken ct,
        Action<string>? readGuard = null)
    {
        directory = Path.GetFullPath(directory);
        if (StandaloneWorkflowEvidence.Exists(directory))
        {
            ct.ThrowIfCancellationRequested();
            using StandaloneWorkflowEvidence evidence = StandaloneWorkflowEvidence.Open(directory, guard: readGuard);
            return evidence.ReadCheckpoint(evidence.ReadInput());
        }

        string path = Path.Combine(directory, "run.json");
        readGuard?.Invoke(path);
        byte[] bytes = await File.ReadAllBytesAsync(path, ct);
        return ReportFromBytes(directory, bytes);
    }

    // Allows the Host's secure, handle-relative artifact reader to use the same
    // validation as CLI reports without reopening a checked pathname.
    public static WorkflowReportSnapshot ReportFromBytes(string directory, byte[] bytes)
    {
        WorkflowReport report = JsonSerializer.Deserialize(bytes, Serialization.WorkflowJson.Default.WorkflowReport)
                                ?? throw new InvalidDataException("run.json contains an empty report.");
        return report.SchemaVersion != 1
            ? throw new InvalidDataException($"Unsupported report schemaVersion: {report.SchemaVersion}.")
            : report.Nodes is null || string.IsNullOrWhiteSpace(report.Workflow) ||
              string.IsNullOrWhiteSpace(report.Status)
              || report.Nodes.Any(n =>
                  n is null || string.IsNullOrWhiteSpace(n.Id) || string.IsNullOrWhiteSpace(n.Status))
              || report.Nodes.Select(n => n.Id).Distinct(StringComparer.Ordinal).Count() != report.Nodes.Count
                ? throw new InvalidDataException("run.json is missing workflow identity, status or valid node entries.")
                : new(1, directory, Convert.ToHexString(SHA256.HashData(bytes)), report);
    }
}