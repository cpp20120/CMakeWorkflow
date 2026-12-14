using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Pipelines.Persistence;

internal sealed record PipelineGraphRun(string Operation, DocumentId Manifest);

internal sealed record PipelineGraphStage(
    string Operation,
    string Stage,
    string Status,
    string? Child,
    string? Workspace,
    string? Evidence,
    string? ProviderRun);

public sealed partial class PipelineLedger
{
    internal static string GraphDocuments(string ledger) => DocumentPath(ledger);

    internal IEnumerable<PipelineGraphRun> GraphRuns(CancellationToken ct)
    {
        RequireGraphSchema();
        using SqliteCommand command = Command("""
                                              SELECT p.operation_id,m.document_id FROM pipeline_runs p LEFT JOIN pipeline_manifests m USING(operation_id)
                                              ORDER BY p.operation_id;
                                              """);
        using SqliteDataReader rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return !rows.IsDBNull(1) && ArtifactStoreFiles.IsCanonicalHex(rows.GetString(1), 64)
                ? new(rows.GetString(0), new(rows.GetString(1)))
                : throw new InvalidDataException("A native pipeline has no recognized retained manifest.");
        }
    }

    internal IEnumerable<PipelineGraphStage> GraphStages(CancellationToken ct)
    {
        RequireGraphSchema();
        using SqliteCommand command = Command("""
                                              SELECT s.operation_id,s.stage_id,s.child_operation_id,l.workspace_directory,s.evidence_reference,p.run_id,p.run_attempt,s.status
                                              FROM pipeline_stages s LEFT JOIN pipeline_child_launches l USING(operation_id,stage_id)
                                              LEFT JOIN pipeline_provider_attempts p USING(operation_id,stage_id)
                                              ORDER BY s.operation_id,s.stage_id;
                                              """);
        using SqliteDataReader rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return new(rows.GetString(0), rows.GetString(1), rows.GetString(7), Optional(rows, 2),
                Optional(rows, 3), Optional(rows, 4),
                rows.IsDBNull(5) ? null : FormattableString.Invariant($"{rows.GetInt64(5)}/{rows.GetInt64(6)}"));
        }
    }

    private void RequireGraphSchema()
    {
        if (documents is null)
        {
            throw new NotSupportedException("Historical pipeline schema has no native graph reference projection.");
        }
    }
}