using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

internal sealed record BoundNativeCheckpoint(NativeExecutionCheckpoint State, string Digest);

public sealed partial class DurableAcceptanceStore
{
    private const string NativeWorkflowCheckpointSchema = """

                                                          CREATE TABLE workflow_native_checkpoints (
                                                              operation_id TEXT PRIMARY KEY REFERENCES workflow_binary_authorizations(operation_id),
                                                              generation INTEGER NOT NULL CHECK(generation>0),
                                                              event_cursor INTEGER NOT NULL CHECK(event_cursor>=0),
                                                              sha256 TEXT NOT NULL CHECK(length(sha256)=64),
                                                              frame BLOB NOT NULL CHECK(length(frame) BETWEEN 16 AND 16777224)
                                                          ) STRICT, WITHOUT ROWID;
                                                          """;

    private bool UsesNativeCheckpoint(string operationId) =>
        UsesNativeWorkflowCheckpoints && ReadBinaryInput(operationId) is not null;

    // A caller owns the execution lease. The row and its identity change together.
    internal void SaveNativeCheckpoint(string operationId, WorkflowReport report, IEnumerable<int>? dirty = null)
    {
        using SqliteTransaction tx = connection.BeginTransaction();
        _ = WriteNativeCheckpoint(operationId, report, expected: null, tx, dirty);
        tx.Commit();
    }

    internal IncrementalCheckpointRows.Revision SaveNativeCheckpointRevision(string operationId, WorkflowReport report,
        IEnumerable<int> dirty)
    {
        using SqliteTransaction tx = connection.BeginTransaction();
        IncrementalCheckpointRows.Revision revision =
            WriteNativeCheckpoint(operationId, report, expected: null, tx, dirty)
            ?? throw new InvalidOperationException("Incremental checkpoint revision requires incremental storage.");
        RecoveryFaults.HitAsync("incremental-checkpoint-before-commit", null, CancellationToken.None).GetAwaiter()
            .GetResult();
        tx.Commit();
        return revision;
    }

    private IncrementalCheckpointRows.Revision? WriteNativeCheckpoint(string operationId, WorkflowReport report,
        string? expected, SqliteTransaction tx,
        IEnumerable<int>? dirty = null)
    {
        if (WorkflowEvidenceEpoch(operationId, tx) != binaryLedgerVersion)
        {
            throw new InvalidOperationException("Historical checkpoint evidence is immutable.");
        }

        (NativeExecutionCheckpoint identity, string manifestDigest, string? source) =
            ReadCheckpointIdentity(operationId, tx);
        if (!string.Equals(report.ManifestHash, manifestDigest, StringComparison.OrdinalIgnoreCase) ||
            report.SourceSnapshotId != source)
        {
            throw new InvalidDataException("Native checkpoint differs from the admitted snapshot.");
        }

        if (UsesIncrementalWorkflowCheckpoints)
        {
            return WriteIncrementalCheckpoint(operationId, report, expected, tx, dirty, identity);
        }

        long generation;
        using (SqliteCommand previous = connection.CreateCommand())
        {
            previous.Transaction = tx;
            previous.CommandText =
                "SELECT generation,sha256 FROM workflow_native_checkpoints WHERE operation_id=$operation;";
            _ = previous.Parameters.AddWithValue("$operation", operationId);
            using SqliteDataReader row = previous.ExecuteReader();
            bool exists = row.Read();
            if (expected is not null &&
                (!exists || !expected.Equals(row.GetString(1), StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("native_checkpoint_conflict");
            }

            generation = exists ? checked(row.GetInt64(0) + 1) : 1;
        }

        using SqliteCommand sql = connection.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "SELECT coalesce(max(sequence),0) FROM workflow_events WHERE operation_id=$operation;";
        _ = sql.Parameters.AddWithValue("$operation", operationId);
        long cursor = (long)sql.ExecuteScalar()!;
        byte[] bytes = NativeExecutionReportCodec.EncodeCheckpoint(identity with
        {
            Generation = generation,
            EventCursor = cursor,
            Report = report
        });
        sql.CommandText = """
                          INSERT INTO workflow_native_checkpoints(operation_id,generation,event_cursor,sha256,frame)
                          VALUES($operation,$generation,$cursor,$digest,$frame)
                          ON CONFLICT(operation_id) DO UPDATE SET generation=excluded.generation,
                              event_cursor=excluded.event_cursor,sha256=excluded.sha256,frame=excluded.frame;
                          """;
        _ = sql.Parameters.AddWithValue("$generation", generation);
        _ = sql.Parameters.AddWithValue("$cursor", cursor);
        _ = sql.Parameters.AddWithValue("$digest", Hex(bytes));
        _ = sql.Parameters.AddWithValue("$frame", bytes);
        _ = sql.ExecuteNonQuery();
        return null;
    }

    private IncrementalCheckpointRows.Revision WriteIncrementalCheckpoint(string operationId, WorkflowReport report,
        string? expected,
        SqliteTransaction tx, IEnumerable<int>? dirty, NativeExecutionCheckpoint identity)
    {
        IncrementalCheckpointRows.Head? previous = IncrementalCheckpointRows.ReadHead(connection, tx, operationId);
        if (expected is not null)
        {
            if (previous is null || !expected.Equals(ReadNativeCheckpoint(operationId, tx).Digest,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("native_checkpoint_conflict");
            }
        }
        else if (previous is not null && dirty is null)
        {
            // Boundary writes may replace the whole report, but never conceal
            // a corrupt checkpoint when resuming an existing execution.
            _ = ReadNativeCheckpoint(operationId, tx);
        }

        using SqliteCommand sql = connection.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "SELECT coalesce(max(sequence),0) FROM workflow_events WHERE operation_id=$operation;";
        _ = sql.Parameters.AddWithValue("$operation", operationId);
        long cursor = (long)sql.ExecuteScalar()!;
        NativeExecutionCheckpoint state = identity with
        {
            Generation = checked((previous?.Header.Generation ?? 0) + 1),
            EventCursor = cursor,
            Report = report
        };
        return IncrementalCheckpointRows.WriteRevision(connection, tx, operationId, state, previous, dirty);
    }

    private static void VerifyDispatchSelection(WorkflowDispatchBatch batch, WorkflowReport report)
    {
        HashSet<int> seen = [];
        foreach (WorkflowDispatchNode selected in batch.Nodes)
        {
            if ((uint)selected.Position >= (uint)report.Nodes.Count || !seen.Add(selected.Position))
            {
                throw new InvalidDataException("Invalid dispatch batch node position.");
            }

            NodeResult node = report.Nodes[selected.Position];
            if (node.Id != selected.Id || node.Status != "running")
            {
                throw new InvalidDataException("Dispatch batch node differs from committed running intent.");
            }
        }
    }

    internal BoundNativeCheckpoint? FindNativeCheckpointByResults(string directory)
    {
        if (!UsesNativeWorkflowCheckpoints)
        {
            return null;
        }

        string? operation;
        using (SqliteCommand sql = connection.CreateCommand())
        {
#pragma warning disable CA2100 // Both SQL alternatives are fixed literals; directory is parameterized.
            sql.CommandText = UsesIncrementalWorkflowCheckpoints
                ? """
                  SELECT r.operation_id FROM operation_results_reservations r
                  WHERE r.run_directory=$directory AND
                      (EXISTS(SELECT 1 FROM incremental_checkpoint_heads WHERE scope=r.operation_id) OR
                       EXISTS(SELECT 1 FROM workflow_native_checkpoints WHERE operation_id=r.operation_id));
                  """
                : """
                  SELECT reservation.operation_id FROM operation_results_reservations reservation
                  JOIN workflow_native_checkpoints checkpoint ON checkpoint.operation_id=reservation.operation_id
                  WHERE reservation.run_directory=$directory;
                  """;
#pragma warning restore CA2100
            _ = sql.Parameters.AddWithValue("$directory", directory);
            operation = (string?)sql.ExecuteScalar();
        }

        return operation is null ? null : ReadNativeCheckpoint(operation);
    }

    internal BoundNativeCheckpoint ReadNativeCheckpoint(string operationId)
    {
        using SqliteTransaction tx = connection.BeginTransaction(deferred: true);
        BoundNativeCheckpoint checkpoint = ReadNativeCheckpoint(operationId, tx);
        tx.Commit();
        return checkpoint;
    }

    private BoundNativeCheckpoint ReadNativeCheckpoint(string operationId, SqliteTransaction tx)
    {
        (NativeExecutionCheckpoint identity, string manifestDigest, string? source) =
            ReadCheckpointIdentity(operationId, tx);
        if (WorkflowEvidenceEpoch(operationId, tx) >= IncrementalCheckpointLedgerVersion)
        {
            NativeExecutionCheckpoint restored = IncrementalCheckpointRows.Read(connection, tx, operationId);
            using SqliteCommand cursor = connection.CreateCommand();
            cursor.Transaction = tx;
            cursor.CommandText = "SELECT coalesce(max(sequence),0) FROM workflow_events WHERE operation_id=$operation;";
            _ = cursor.Parameters.AddWithValue("$operation", operationId);
            return (restored with { Generation = 0, EventCursor = 0, Report = identity.Report }) != identity ||
                   restored.EventCursor > (long)cursor.ExecuteScalar()! ||
                   !string.Equals(restored.Report.ManifestHash, manifestDigest, StringComparison.OrdinalIgnoreCase) ||
                   restored.Report.SourceSnapshotId != source
                ? throw new InvalidDataException("Native checkpoint differs from its ledger binding.")
                : new(restored, Hex(NativeExecutionReportCodec.EncodeCheckpoint(restored)));
        }

        using SqliteCommand sql = connection.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = """
                          SELECT generation,event_cursor,sha256,frame,
                              (SELECT coalesce(max(sequence),0) FROM workflow_events WHERE operation_id=$operation)
                          FROM workflow_native_checkpoints WHERE operation_id=$operation;
                          """;
        _ = sql.Parameters.AddWithValue("$operation", operationId);
        using SqliteDataReader row = sql.ExecuteReader();
        if (!row.Read())
        {
            throw new InvalidOperationException("native_checkpoint_missing");
        }

        byte[] bytes = (byte[])row.GetValue(3);
        string digest = row.GetString(2);
        if (Hex(bytes) != digest)
        {
            throw new InvalidDataException("Native checkpoint bytes failed hash verification.");
        }

        NativeExecutionCheckpoint state = NativeExecutionReportCodec.DecodeCheckpoint(bytes);
        return state with { Generation = 0, EventCursor = 0, Report = identity.Report } != identity ||
               state.Generation != row.GetInt64(0) || state.EventCursor != row.GetInt64(1) ||
               state.EventCursor > row.GetInt64(4) ||
               !string.Equals(state.Report.ManifestHash, manifestDigest, StringComparison.OrdinalIgnoreCase) ||
               state.Report.SourceSnapshotId != source
            ? throw new InvalidDataException("Native checkpoint differs from its ledger binding.")
            : new(state, digest);
    }

    private (NativeExecutionCheckpoint Identity, string ManifestDigest, string? Source) ReadCheckpointIdentity(
        string operationId, SqliteTransaction tx)
    {
        using SqliteCommand sql = connection.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = """
                          SELECT a.request_digest,a.manifest_sha256,input.document_id,auth.plan_document_id,auth.identity,
                              reservation.run_directory,snapshot.snapshot_id
                          FROM accepted_workflows a
                          JOIN workflow_binary_inputs input USING(operation_id)
                          JOIN workflow_binary_authorizations auth USING(operation_id)
                          JOIN operation_results_reservations reservation USING(operation_id)
                          LEFT JOIN operation_source_snapshots snapshot USING(operation_id)
                          WHERE a.operation_id=$operation AND a.state='dispatch_authorized';
                          """;
        _ = sql.Parameters.AddWithValue("$operation", operationId);
        using SqliteDataReader row = sql.ExecuteReader();
        if (!row.Read())
        {
            throw new InvalidOperationException(
                "Native checkpoint requires an authorized execution and reserved results.");
        }

        NativeExecutionCheckpoint identity = new(WorkspaceId, operationId, row.GetString(0), row.GetString(2),
            row.GetString(3), row.GetString(4), row.GetString(5), 0, 0, new());
        return (identity, row.GetString(1), row.IsDBNull(6) ? null : row.GetString(6));
    }
}