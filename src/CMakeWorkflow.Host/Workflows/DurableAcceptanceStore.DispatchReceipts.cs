using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

public sealed partial class DurableAcceptanceStore
{
    private const string WorkflowDispatchBindingSchema = """

        CREATE TABLE workflow_dispatch_bindings (
            operation_id TEXT PRIMARY KEY REFERENCES accepted_workflows(operation_id),
            run_directory TEXT NOT NULL,
            receipt_sha256 TEXT NOT NULL CHECK(length(receipt_sha256)=64),
            FOREIGN KEY(operation_id,receipt_sha256) REFERENCES workflow_dispatch_receipts(operation_id,receipt_sha256)
        ) STRICT, WITHOUT ROWID;
        CREATE TABLE workflow_dispatch_recovery_sources (
            operation_id TEXT PRIMARY KEY REFERENCES operation_reconciliations(operation_id),
            receipt_sha256 TEXT NOT NULL CHECK(length(receipt_sha256)=64),
            checkpoint_sha256 TEXT NOT NULL CHECK(length(checkpoint_sha256)=64),
            FOREIGN KEY(operation_id,receipt_sha256) REFERENCES workflow_dispatch_receipts(operation_id,receipt_sha256)
        ) STRICT, WITHOUT ROWID;
        CREATE TRIGGER workflow_receipt_binding_no_delete BEFORE DELETE ON workflow_dispatch_bindings
        BEGIN SELECT raise(ABORT,'Workflow dispatch binding cannot be deleted'); END;
        CREATE TRIGGER workflow_receipt_source_no_update BEFORE UPDATE ON workflow_dispatch_recovery_sources
        BEGIN SELECT raise(ABORT,'Workflow dispatch recovery source is immutable'); END;
        CREATE TRIGGER workflow_receipt_source_no_delete BEFORE DELETE ON workflow_dispatch_recovery_sources
        BEGIN SELECT raise(ABORT,'Workflow dispatch recovery source is immutable'); END;
        """;

    private sealed record ReceiptDispatchBinding(string Directory, WorkflowDispatchReceipts.Receipt Receipt);

    // Invoked only by the Host-owned runner, after the write-ahead checkpoint
    // transaction commits and while the operation and run leases are held.
    // The verified plan's ordered node IDs were prepared once by the executor.
    private string ConfirmIncrementalDispatch(string operationId, string directory, WorkflowDispatchBatch? batch,
        StoredPlanAuthorization? authorization, IReadOnlyList<string>? planNodeIds, SqliteTransaction tx)
    {
        if (batch is null || authorization is null || planNodeIds is null)
        {
            throw new InvalidOperationException("Incremental dispatch requires a committed batch and verified plan authority.");
        }

        BinaryWorkflowInput binary = ReadBinaryInput(operationId, tx) ??
            throw new InvalidDataException("Missing binary dispatch input.");
        RequireBinaryDispatch(operationId, null, authorization, tx);
        (NativeExecutionCheckpoint identity, string manifestDigest, string? source) = ReadCheckpointIdentity(operationId, tx);
        if (!PathComparer.Equals(directory, identity.RunDirectory) || !PathComparer.Equals(directory, binary.ResultsDirectory) ||
            !string.Equals(binary.ManifestSha256, manifestDigest, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Incremental dispatch differs from admitted input or result reservation.");
        }

        int attempt;
        long cursor;
        using (SqliteCommand state = connection.CreateCommand())
        {
            state.Transaction = tx;
            state.CommandText = """
                SELECT EXISTS(SELECT 1 FROM operation_finalizations WHERE operation_id=$operation),
                    EXISTS(SELECT 1 FROM operation_cancellations WHERE operation_id=$operation),
                    EXISTS(SELECT 1 FROM operation_resume_attempts WHERE operation_id=$operation),
                    EXISTS(SELECT 1 FROM operation_resume_admissions WHERE operation_id=$operation AND revision=2),
                    EXISTS(SELECT 1 FROM operation_reconciliations WHERE operation_id=$operation AND decision='needs_attention'),
                    EXISTS(SELECT 1 FROM operation_reconciliations WHERE operation_id=$operation),
                    EXISTS(SELECT 1 FROM dispatch_checkpoints WHERE operation_id=$operation),
                    coalesce((SELECT max(sequence) FROM workflow_events WHERE operation_id=$operation),0);
                """;
            _ = state.Parameters.AddWithValue("$operation", operationId);
            using SqliteDataReader row = state.ExecuteReader();
            _ = row.Read();
            bool claimed = row.GetBoolean(2);
            if (row.GetBoolean(0) || row.GetBoolean(1) || row.GetBoolean(6) ||
                (claimed ? !row.GetBoolean(3) || !row.GetBoolean(4) : row.GetBoolean(3) || row.GetBoolean(5)))
            {
                throw new InvalidOperationException("Incremental dispatch has no active authorized attempt.");
            }

            attempt = claimed ? 1 : 0;
            cursor = row.GetInt64(7);
        }

        string digest = WorkflowDispatchReceipts.Insert(connection, tx, operationId, batch,
            new(identity, manifestDigest, source, cursor, attempt, planNodeIds));
        using SqliteCommand bind = connection.CreateCommand();
        bind.Transaction = tx;
        bind.CommandText = """
            INSERT INTO workflow_dispatch_bindings(operation_id,run_directory,receipt_sha256)
            VALUES($operation,$directory,$receipt)
            ON CONFLICT(operation_id) DO UPDATE SET receipt_sha256=excluded.receipt_sha256
            WHERE workflow_dispatch_bindings.run_directory=excluded.run_directory AND
                (SELECT generation FROM workflow_dispatch_receipts WHERE operation_id=$operation
                    AND receipt_sha256=workflow_dispatch_bindings.receipt_sha256)<$generation;
            """;
        _ = bind.Parameters.AddWithValue("$operation", operationId);
        _ = bind.Parameters.AddWithValue("$directory", directory);
        _ = bind.Parameters.AddWithValue("$receipt", digest);
        _ = bind.Parameters.AddWithValue("$generation", batch.Revision.Generation);
        return bind.ExecuteNonQuery() != 1 ? throw new InvalidOperationException("Incremental dispatch binding conflict.") : digest;
    }

    // Cold path: read the separately retained latest receipt identity and verify
    // its historical proof without depending on the current checkpoint rows.
    private ReceiptDispatchBinding? ReadReceiptBinding(string operationId, SqliteTransaction tx)
    {
        string? directory;
        string? digest;
        using (SqliteCommand query = connection.CreateCommand())
        {
            query.Transaction = tx;
            query.CommandText = """
                SELECT b.run_directory,b.receipt_sha256,
                    (SELECT receipt_sha256 FROM workflow_dispatch_receipts WHERE operation_id=$operation
                        ORDER BY generation DESC LIMIT 1),
                    EXISTS(SELECT 1 FROM dispatch_checkpoints WHERE operation_id=$operation)
                FROM accepted_workflows a LEFT JOIN workflow_dispatch_bindings b USING(operation_id)
                WHERE a.operation_id=$operation;
                """;
            _ = query.Parameters.AddWithValue("$operation", operationId);
            using SqliteDataReader row = query.ExecuteReader();
            if (!row.Read())
            {
                throw new KeyNotFoundException("Unknown operation.");
            }

            directory = row.IsDBNull(0) ? null : row.GetString(0);
            digest = row.IsDBNull(1) ? null : row.GetString(1);
            if (row.GetBoolean(3) || (directory is null) != (digest is null) ||
                !string.Equals(digest, row.IsDBNull(2) ? null : row.GetString(2), StringComparison.Ordinal))
            {
                throw new InvalidDataException("Workflow dispatch receipt binding changed.");
            }
        }

        if (digest is null || directory is null)
        {
            return null;
        }

        WorkflowDispatchReceipts.Receipt receipt = ReadAuthorizedReceipt(operationId, digest, tx);
        return !PathComparer.Equals(directory, receipt.Header.RunDirectory)
            ? throw new InvalidDataException("Workflow dispatch receipt run directory changed.")
            : new(directory, receipt);
    }

    private WorkflowDispatchReceipts.Receipt ReadAuthorizedReceipt(string operationId, string digest, SqliteTransaction tx)
    {
        WorkflowDispatchReceipts.Receipt receipt = WorkflowDispatchReceipts.Read(connection, tx, operationId, digest);
        (NativeExecutionCheckpoint identity, string manifestDigest, string? source) = ReadCheckpointIdentity(operationId, tx);
        NativeExecutionCheckpoint header = receipt.Header;
        using SqliteCommand query = connection.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT coalesce((SELECT max(sequence) FROM workflow_events WHERE operation_id=$operation),0),
                EXISTS(SELECT 1 FROM operation_resume_attempts WHERE operation_id=$operation);
            """;
        _ = query.Parameters.AddWithValue("$operation", operationId);
        using SqliteDataReader row = query.ExecuteReader();
        _ = row.Read();
        return (header with { Generation = 0, EventCursor = 0, Report = identity.Report }) != identity ||
            header.EventCursor > row.GetInt64(0) || (receipt.Attempt == 1 && !row.GetBoolean(1)) ||
            !string.Equals(header.Report.ManifestHash, manifestDigest, StringComparison.OrdinalIgnoreCase) ||
            header.Report.SourceSnapshotId != source
            ? throw new InvalidDataException("Historical dispatch receipt differs from admitted execution identity.")
            : receipt;
    }

    // The old API projects a genuine canonical frame hash only at an exact
    // matching revision, or from the immutable reconciliation source binding.
    // Once the live revision moves, the historical receipt remains available but
    // the old full-frame digest cannot be reconstructed from current records.
    private RecoveryInspection ProjectReceiptRecovery(RecoveryInspection state, SqliteTransaction tx)
    {
        ReceiptDispatchBinding? binding = ReadReceiptBinding(state.OperationId, tx);
        if (binding is null)
        {
            return state;
        }

        string? hash = ReadReceiptRecoverySource(state.OperationId, binding, tx);
        if (hash is null && state.TerminalState is null)
        {
            IncrementalCheckpointRows.Head head = IncrementalCheckpointRows.ReadHead(connection, tx, state.OperationId) ??
                throw new InvalidDataException("Missing incremental checkpoint for dispatch receipt.");
            if (head.Identity == binding.Receipt.Batch.Revision)
            {
                hash = ReadNativeCheckpoint(state.OperationId, tx).Digest;
            }
        }

        return state with
        {
            RunDirectory = binding.Directory,
            CheckpointSha256 = hash,
            DispatchReceiptSha256 = binding.Receipt.Sha256
        };
    }

    private string? ReadReceiptRecoverySource(string operationId, ReceiptDispatchBinding binding, SqliteTransaction tx)
    {
        using SqliteCommand query = connection.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT receipt_sha256,checkpoint_sha256 FROM workflow_dispatch_recovery_sources WHERE operation_id=$operation;
            """;
        _ = query.Parameters.AddWithValue("$operation", operationId);
        using SqliteDataReader row = query.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }

        string receipt = row.GetString(0);
        string hash = row.GetString(1);
        if (!IsSha256(hash))
        {
            throw new InvalidDataException("Invalid canonical reconciliation source digest.");
        }

        // The latest pointer advances on resume. The original source is not
        // a projection of that newer dispatch receipt.
        return binding.Receipt.Sha256 != receipt
            ? binding.Receipt.Attempt == 0 ? throw new InvalidDataException("Workflow reconciliation receipt binding changed.") : null
            : hash;
    }

    private void BindReceiptRecoverySource(string operationId, WorkflowReport report, string canonicalHash, SqliteTransaction tx)
    {
        ReceiptDispatchBinding binding = ReadReceiptBinding(operationId, tx) ??
            throw new InvalidOperationException("reconciliation_receipt_missing");
        IncrementalCheckpointRows.Head head = IncrementalCheckpointRows.ReadHead(connection, tx, operationId) ??
            throw new InvalidOperationException("native_checkpoint_missing");
        WorkflowReconciliation reconciliation = report.Reconciliations.LastOrDefault() ??
            throw new InvalidDataException("Missing workflow reconciliation evidence.");
        if (binding.Receipt.Attempt != 0 || head.Identity != binding.Receipt.Batch.Revision ||
            !string.Equals(reconciliation.CheckpointSha256, canonicalHash, StringComparison.OrdinalIgnoreCase) ||
            reconciliation.Decision != "retry" || !binding.Receipt.Nodes.Any(node => node.Id == reconciliation.NodeId))
        {
            throw new InvalidOperationException("reconciliation_receipt_changed");
        }

        // WriteNativeCheckpoint performs the existing full-frame CAS in the
        // same transaction; failure rolls this mapping back with the decision.
        using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO workflow_dispatch_recovery_sources(operation_id,receipt_sha256,checkpoint_sha256)
            VALUES($operation,$receipt,$checkpoint);
            """;
        _ = insert.Parameters.AddWithValue("$operation", operationId);
        _ = insert.Parameters.AddWithValue("$receipt", binding.Receipt.Sha256);
        _ = insert.Parameters.AddWithValue("$checkpoint", canonicalHash);
        _ = insert.ExecuteNonQuery();
    }

    internal string? GetDispatchRunDirectory(string operationId)
    {
        if (!UsesIncrementalDispatch || GetDomainKind(operationId) != "workflow")
        {
            return GetDispatchCheckpoint(operationId)?.RunDirectory;
        }

        using SqliteTransaction tx = connection.BeginTransaction(deferred: true);
        string? directory = ReadReceiptBinding(operationId, tx)?.Directory;
        tx.Commit();
        return directory;
    }

    // Offline deployment is a cold full audit, not part of live dispatch.
    private void VerifyRetainedDispatchReceipts(string operationId)
    {
        using SqliteTransaction tx = connection.BeginTransaction(deferred: true);
        _ = ReadReceiptBinding(operationId, tx) ?? throw new InvalidDataException("Missing finalized dispatch receipt.");
        List<string> digests = [];
        using (SqliteCommand query = connection.CreateCommand())
        {
            query.Transaction = tx;
            query.CommandText = "SELECT receipt_sha256 FROM workflow_dispatch_receipts WHERE operation_id=$operation ORDER BY generation;";
            _ = query.Parameters.AddWithValue("$operation", operationId);
            using SqliteDataReader row = query.ExecuteReader();
            while (row.Read())
            {
                digests.Add(row.GetString(0));
            }
        }

        foreach (string digest in digests)
        {
            _ = ReadAuthorizedReceipt(operationId, digest, tx);
        }

        tx.Commit();
    }
}
