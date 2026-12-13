using CMakeWorkflow.Contracts.History;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

internal sealed record OperationGraphEvidence(
    OperationReference Operation,
    string? Input,
    string? InlineInput,
    string? Plan,
    string? Report,
    string? ProcessReport,
    string? Source,
    string? DispatchCheckpoint,
    string? CurrentCheckpoint,
    HistoryIndexStatus History,
    IReadOnlyList<IndexedRunIdentity> HistoryRuns);

internal sealed record DispatchGraphEvidence(string Digest, string? RecoveryCheckpoint, bool Current);

public sealed partial class DurableAcceptanceStore
{
    internal IEnumerable<OperationGraphEvidence> GraphOperations(Action<long> consume, CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            OperationListPage page = ListOperations(new(Limit: 100, Cursor: cursor), ct);
            foreach (OperationReference operation in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                string id = operation.OperationId;
                bool process = operation.Kind == "process";
                BinaryWorkflowInput? input = operation.Kind == "workflow" ? ReadBinaryInput(id) : null;
                string? plan = input is not null && UsesDocumentPlans
                    ? FindPlanAuthorization(id, null)?.Document.Value
                    : null;
                NativeReportReference? report = ReadNativeReportReference(id);
                HistoryIndexStatus history = GetHistoryIndexStatus(id);
                bool indexed = history.State == HistoryIndexState.Indexed;
                (string RunDirectory, string CheckpointSha256)? dispatch = GetDispatchCheckpoint(id);
                Finalization? final = GetFinalization(id);
                string? directory = final?.RunDirectory ?? GetDispatchRunDirectory(id);
                string? inline = input is null ? GraphInlineInput(operation, process, consume) : null;
                string? current = null;
                string? processReport = null;
                if (directory is not null)
                {
                    if (process && UsesNativeProcessCheckpoints)
                    {
                        (current, processReport) = GraphProcessEvidence(id, directory, final is not null, consume);
                    }
                    else if (input is not null && FindNativeCheckpointByResults(directory) is { } checkpoint)
                    {
                        current = checkpoint.Digest;
                    }
                }

                yield return new(operation, input?.Document.Id.Value, inline, plan, report?.Document.Value,
                    processReport,
                    GetSourceSnapshotId(id), dispatch?.CheckpointSha256, current, history,
                    indexed ? IndexedHistoryRuns(id) : []);
            }

            cursor = page.NextCursor;
        } while (cursor is not null);
    }

    private string GraphInlineInput(OperationReference operation, bool process, Action<long> consume)
    {
        using SqliteCommand sql = connection.CreateCommand();
        sql.CommandText = "SELECT manifest_sha256,length(snapshot) FROM accepted_workflows WHERE operation_id=$id;";
        if (process && UsesNativeJsonAdmission)
        {
            sql.CommandText = """
                              SELECT COALESCE(n.frame_sha256,a.manifest_sha256),length(COALESCE(n.frame,a.snapshot))
                              FROM accepted_workflows a LEFT JOIN process_admitted_inputs n USING(operation_id) WHERE operation_id=$id;
                              """;
        }

        _ = sql.Parameters.AddWithValue("$id", operation.OperationId);
        using SqliteDataReader row = sql.ExecuteReader();
        if (!row.Read() || row.GetInt64(1) is < 1 or > 16_777_224)
        {
            throw new InvalidDataException("Invalid inline admission evidence length.");
        }

        string digest = row.GetString(0);
        consume(row.GetInt64(1));
        row.Close();
        if (process)
        {
            _ = ReadProcessPlan(operation.OperationId);
        }
        else
        {
            _ = ReadSnapshot(operation.OperationId, 16_777_224);
        }

        return digest;
    }

    private (string? Current, string? Terminal) GraphProcessEvidence(string operation, string directory, bool finalized,
        Action<long> consume)
    {
        using SqliteTransaction tx = connection.BeginTransaction(deferred: true);
        using SqliteCommand query = connection.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
                            SELECT (SELECT length(frame) FROM process_native_checkpoints WHERE operation_id=$id),
                                   (SELECT length(frame) FROM process_terminal_evidence WHERE operation_id=$id);
                            """;
        _ = query.Parameters.AddWithValue("$id", operation);
        using SqliteDataReader row = query.ExecuteReader();
        _ = row.Read();
        bool current = !row.IsDBNull(0);
        bool terminal = !row.IsDBNull(1);
        consume((current ? row.GetInt64(0) : 0) + (terminal ? row.GetInt64(1) : 0));
        row.Close();
        return finalized && !terminal
            ? throw new InvalidDataException("Finalized process lacks terminal evidence.")
            : (current ? ReadBoundProcessCheckpoint(operation, directory, tx).Digest : null,
                terminal ? ReadBoundProcessCheckpoint(operation, directory, tx, terminal: true).Digest : null);
    }

    internal IEnumerable<DispatchGraphEvidence> GraphDispatchReceipts(string operation, Action<long> consume,
        CancellationToken ct)
    {
        if (!UsesWorkflowReceipts(operation))
        {
            yield break;
        }

        using SqliteTransaction tx = connection.BeginTransaction(deferred: true);
        ReceiptDispatchBinding? binding = ReadReceiptBinding(operation, tx);
        if (binding is null)
        {
            yield break;
        }

        string? recovery = ReadReceiptRecoverySource(operation, binding, tx);
        using SqliteCommand query = connection.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
                            SELECT r.receipt_sha256,s.checkpoint_sha256,length(r.header)+64+COALESCE((
                                SELECT sum(length(n.frame)+length(n.siblings)) FROM workflow_dispatch_receipt_nodes n
                                WHERE n.operation_id=r.operation_id AND n.receipt_sha256=r.receipt_sha256),0) FROM workflow_dispatch_receipts r
                            LEFT JOIN workflow_dispatch_recovery_sources s ON s.operation_id=r.operation_id AND s.receipt_sha256=r.receipt_sha256
                            WHERE r.operation_id=$operation ORDER BY generation;
                            """;
        _ = query.Parameters.AddWithValue("$operation", operation);
        using SqliteDataReader rows = query.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            string digest = rows.GetString(0);
            bool current = digest == binding.Receipt.Sha256;
            consume(rows.GetInt64(2));
            if (!current)
            {
                _ = ReadAuthorizedReceipt(operation, digest, tx);
            }

            yield return new(digest, rows.IsDBNull(1) ? null : recovery, current);
        }
    }
}