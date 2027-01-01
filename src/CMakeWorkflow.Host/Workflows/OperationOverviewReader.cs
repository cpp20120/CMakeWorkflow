using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Contracts.Docker;
using System.Collections.Immutable;
using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Host.Execution;

namespace CMakeWorkflow.Host.Workflows;

/// <summary>Read-only domain projection. Never interprets an unfinalized run.json as evidence.</summary>
internal static class OperationOverviewReader
{
    /// <summary>Projects operation state without presenting unfinalized node reports as verified results.</summary>
    /// <remarks>
    /// Before finalization, returns no report-derived node/environment/timing evidence even if run.json exists.
    /// After finalization, delegates exact-byte verification to the domain reader; process dependencies come from
    /// the immutable accepted graph, including legacy reports without saved edges. No live execution lock is acquired.
    /// </remarks>
    internal static async Task<OperationOverview> ReadAsync(
        WorkspaceReadPaths paths, string operationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128)
        {
            throw new ArgumentException("Invalid operation ID.", nameof(operationId));
        }

        ct.ThrowIfCancellationRequested();
        string database = WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory);
        if (!File.Exists(database))
        {
            throw new KeyNotFoundException("Unknown operation.");
        }

        _ = paths.Database(database);
        OperationReference operation;
        bool finalized;
        string? sourceId;
        ImmutableArray<DockerCleanupStatus>? cleanup = null;
        using (DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true))
        {
            AcceptedWorkflow accepted = store.Get(operationId) ?? throw new KeyNotFoundException("Unknown operation.");
            operation = new OperationReference(accepted.WorkspaceId, accepted.OperationId,
                accepted.ClientRequestId, store.GetDomainKind(operationId), accepted.State,
                accepted.ManifestSha256, accepted.ManifestBaseDirectory)
            {
                CanceledBeforeDispatch = accepted.CanceledBeforeDispatch
            };
            sourceId = store.GetSourceSnapshotId(operationId);
            if (operation.Kind == "process" && store.DockerIntents(operationId, false) is { Count: > 0 } intents)
            {
                cleanup = [.. intents.Select(item => new DockerCleanupStatus(item.Node, item.State, item.Resource, item.Diagnostic))];
            }
            // Get returns acceptance and terminal state in one SQLite statement.
            // A separate finalization read could observe a commit after Get returned.
            finalized = accepted.State is "succeeded" or "failed" or "canceled";
        }

        // A dispatch-authorized operation can have an incomplete or ambiguous report.
        // The view deliberately does not expose mutable checkpoint/node state.
        if (!finalized)
        {
            return new OperationOverview(1, operation, false, null, null, null, null, null, null, null, [])
            {
                SourceSnapshotId = sourceId,
                DockerCleanup = cleanup
            };
        }

        if (operation.Kind == "workflow")
        {
            WorkflowReportSnapshot verified = await OperationArtifactReader.ReportAsync(paths, operationId, ct);
            // Older P4.2 reports predate provenance; still expose the immutable
            // admission binding without treating those historical bytes as corrupted.
            return verified.Report.SourceSnapshotId is not null &&
                   !string.Equals(verified.Report.SourceSnapshotId, sourceId, StringComparison.Ordinal)
                ? throw new ApplicationRefusal("report_changed", "Report source binding differs from admission.")
                : new OperationOverview(1, operation, true, verified.RunDirectory, verified.Revision,
                    verified.Report.StartedAt, verified.Report.FinishedAt, verified.Report.Error,
                    verified.Report.Environment?.HostId, verified.Report.Environment?.Fingerprint,
                    [
                        .. verified.Report.Nodes.Select(n => new OperationNodeView(n.Id, n.Kind, n.Status,
                            [.. n.Dependencies], n.StartedAt, n.FinishedAt,
                            n.ExitCode, n.Error, n.Stdout, n.Stderr))
                    ])
                {
                    SourceSnapshotId = sourceId
                };
        }

        if (operation.Kind == "process")
        {
            ProcessOperationReportReader.Verified verified =
                await ProcessOperationReportReader.ReadVerifiedAsync(paths, operationId, ct);
            // The immutable admission snapshot is the authority for DAG edges;
            // the terminal process report intentionally records outcomes only.
            using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
            ProcessWorkflowManifest plan = store.ReadProcessPlan(operationId);
            if (plan.Domain != "process" || plan.SchemaVersion != 1 || plan.Nodes is null ||
                plan.Nodes.Count != verified.Report.Nodes.Count ||
                plan.Nodes.Select(n => n.Id).Distinct(StringComparer.Ordinal).Count() != plan.Nodes.Count)
            {
                throw new ApplicationRefusal("report_changed", "Process report does not match the accepted graph.");
            }

            Dictionary<string, ProcessWorkflowNode> declared =
                plan.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
            return verified.Report.Nodes.Any(n => !declared.ContainsKey(n.Id)) ||
                   verified.Report.Nodes.Select(n => n.Id).Distinct(StringComparer.Ordinal).Count() != declared.Count
                ? throw new ApplicationRefusal("report_changed",
                    "Process report node identities differ from admission.")
                : new OperationOverview(1, operation, true, verified.Directory, verified.Revision,
                    null, verified.Report.FinishedAt, verified.Report.Error, null, null,
                    [
                        .. verified.Report.Nodes.Select(n => new OperationNodeView(n.Id, declared[n.Id].CMakeBuildDirectory is not null ? "CMakeBuild" : declared[n.Id].Docker?.Kind.ToString() ?? "process", n.Status,
                            [.. declared[n.Id].Dependencies ?? []], n.StartedAt, n.FinishedAt,
                            n.ExitCode, n.Error, n.Stdout, n.Stderr))
                    ])
                {
                    SourceSnapshotId = sourceId,
                    DockerCleanup = cleanup
                };
        }

        throw new ApplicationRefusal("unknown_execution_domain", "Unsupported durable operation domain.");
    }
}