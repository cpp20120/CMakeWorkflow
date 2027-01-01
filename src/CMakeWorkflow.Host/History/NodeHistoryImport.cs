using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.History.Models;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.History;

internal static class NodeHistoryImport
{
    internal static async Task<HistoryImportResult> IndexAsync(WorkspaceReadPaths paths, DurableAcceptanceStore ledger,
        string operationId, string database, CancellationToken cancellationToken)
    {
        ProcessOperationReportReader.Verified source = await ProcessOperationReportReader.ReadVerifiedAsync(paths,
            operationId, cancellationToken);
        ProcessWorkflowManifest input = ledger.ReadProcessPlan(operationId);
        string directory = Path.TrimEndingDirectorySeparator(source.Directory);
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
        DateTimeOffset? started = source.Report.Nodes.Min(node => node.StartedAt);
        ParsedRun result = new()
        {
            Run = new(id, directory, "process", input.Nodes.Any(node => node.Docker is not null) ? "docker" :
                input.Nodes.Any(node => node.DotNet is not null) ? "dotnet" : "nodejs",
                source.Report.SnapshotSha256, Timestamp(started),
                Timestamp(source.Report.FinishedAt), source.Report.Status, operationId, source.Revision)
        };

        Dictionary<string, ProcessWorkflowNode> steps =
            input.Nodes.ToDictionary(step => step.Id, StringComparer.Ordinal);
        foreach (ProcessNodeReport node in source.Report.Nodes)
        {
            ProcessWorkflowNode step = steps[node.Id];
            string kind = step.CMakeBuildDirectory is not null ? "CMakeBuild" : step.Docker?.Kind.ToString() ?? step.Node?.Kind.ToString() ?? step.DotNet?.Kind.ToString()
                ?? throw new InvalidDataException("Expected a typed provider workflow.");
            result.Nodes.Add(new(id, node.Id, kind, node.Status,
                (node.FinishedAt - node.StartedAt)?.TotalSeconds,
                step.Dependencies is { Count: > 0 } ? string.Join(',', step.Dependencies) : null,
                step.CMakeBuildDirectory ?? step.Docker?.Directory ?? step.Node?.Project ?? step.DotNet!.Project, null, step.Node?.Entry ?? step.DotNet?.Entry));
            if (node.Artifacts.IsDefaultOrEmpty)
            {
                continue;
            }

            foreach (ProcessArtifactEvidence artifact in node.Artifacts)
            {
                string path = paths.Require(Path.Combine(directory, artifact.Leaf));
                result.Artifacts.Add(new(id, node.Id, artifact.Name, path, artifact.Sha256, null));
            }
        }

        using HistoryStore history = new(database);
        return history.ImportVerifiedProcess(result, cancellationToken);
    }

    private static string? Timestamp(DateTimeOffset? value) =>
        value?.ToString("O", CultureInfo.InvariantCulture);
}