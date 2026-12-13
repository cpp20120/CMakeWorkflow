using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

// Installed only for fresh epoch 13 ledgers. Recovery distinguishes receipt
// identity from the canonical full-frame checkpoint SHA-256.
internal static class WorkflowDispatchReceipts
{
    internal const string Schema = """

                                   CREATE TABLE workflow_dispatch_receipts (
                                       operation_id TEXT NOT NULL REFERENCES accepted_workflows(operation_id),
                                       receipt_sha256 TEXT NOT NULL CHECK(length(receipt_sha256)=64),
                                       generation INTEGER NOT NULL CHECK(generation>0),
                                       event_cursor INTEGER NOT NULL CHECK(event_cursor>=0),
                                       attempt INTEGER NOT NULL CHECK(attempt IN (0,1)),
                                       node_count INTEGER NOT NULL CHECK(node_count BETWEEN 1 AND 16384),
                                       selected_count INTEGER NOT NULL CHECK(selected_count BETWEEN 1 AND node_count),
                                       header BLOB NOT NULL CHECK(length(header) BETWEEN 16 AND 16777224),
                                       state_root BLOB NOT NULL CHECK(length(state_root)=32),
                                       binding BLOB NOT NULL CHECK(length(binding)=32),
                                       PRIMARY KEY(operation_id,receipt_sha256),
                                       UNIQUE(operation_id,generation),
                                       UNIQUE(operation_id,receipt_sha256,attempt)
                                   ) STRICT, WITHOUT ROWID;
                                   CREATE TABLE workflow_dispatch_receipt_nodes (
                                       operation_id TEXT NOT NULL,
                                       receipt_sha256 TEXT NOT NULL,
                                       attempt INTEGER NOT NULL CHECK(attempt IN (0,1)),
                                       ordinal INTEGER NOT NULL CHECK(ordinal BETWEEN 0 AND 16383),
                                       position INTEGER NOT NULL CHECK(position BETWEEN 0 AND 16383),
                                       node_id TEXT NOT NULL,
                                       frame BLOB NOT NULL CHECK(length(frame) BETWEEN 16 AND 16777224),
                                       siblings BLOB NOT NULL CHECK(length(siblings) BETWEEN 0 AND 448 AND length(siblings)%32=0),
                                       PRIMARY KEY(operation_id,receipt_sha256,ordinal),
                                       UNIQUE(operation_id,receipt_sha256,position),
                                       UNIQUE(operation_id,attempt,node_id),
                                       FOREIGN KEY(operation_id,receipt_sha256,attempt)
                                           REFERENCES workflow_dispatch_receipts(operation_id,receipt_sha256,attempt)
                                   ) STRICT, WITHOUT ROWID;
                                   CREATE TRIGGER workflow_receipt_no_update BEFORE UPDATE ON workflow_dispatch_receipts
                                   BEGIN SELECT raise(ABORT,'Workflow dispatch receipt is immutable'); END;
                                   CREATE TRIGGER workflow_receipt_no_delete BEFORE DELETE ON workflow_dispatch_receipts
                                   BEGIN SELECT raise(ABORT,'Workflow dispatch receipt is immutable'); END;
                                   CREATE TRIGGER workflow_receipt_node_no_update BEFORE UPDATE ON workflow_dispatch_receipt_nodes
                                   BEGIN SELECT raise(ABORT,'Workflow dispatch receipt node is immutable'); END;
                                   CREATE TRIGGER workflow_receipt_node_no_delete BEFORE DELETE ON workflow_dispatch_receipt_nodes
                                   BEGIN SELECT raise(ABORT,'Workflow dispatch receipt node is immutable'); END;
                                   """;

    // Supplied by the Host from the admitted ledger and the already verified
    // immutable plan, never from a caller's checkpoint or untrusted batch.
    internal sealed record Authority(
        NativeExecutionCheckpoint Identity,
        string ManifestDigest,
        string? SourceSnapshotId,
        long CommittedEventCursor,
        int Attempt,
        IReadOnlyList<string> PlanNodeIds);

    internal sealed record Receipt(
        string Sha256,
        WorkflowDispatchBatch Batch,
        int Attempt,
        NativeExecutionCheckpoint Header,
        IReadOnlyList<NodeResult> Nodes);

    // Caller owns the runner lease and the transaction, and must roll back on
    // any failure. A returned digest is not a launch capability before COMMIT.
    // The unique generation and per-attempt node constraints deliberately reject
    // duplicate confirmations, including retries at a newer checkpoint revision.
    internal static string Insert(SqliteConnection database, SqliteTransaction transaction, string operationId,
        WorkflowDispatchBatch batch, Authority authority)
    {
        if (batch.Nodes.Count is < 1 or > 16_384 || batch.Nodes.Count > authority.PlanNodeIds.Count)
        {
            throw new InvalidDataException("Invalid workflow dispatch receipt selection size.");
        }

        IncrementalCheckpointRows.CapturedSelection captured = IncrementalCheckpointRows.CaptureSelection(database,
            transaction, operationId, batch.Revision, [.. batch.Nodes.Select(node => node.Position)]);
        IncrementalCheckpointRows.SelectionEvidence evidence = captured.Evidence;
        VerifyBatch(batch, captured.Verified, authority.Attempt);
        VerifyAuthority(batch, captured.Verified.Head, authority);
        string digest = Identity(batch);
        using SqliteCommand insert = Command(database, transaction, operationId, """
            INSERT INTO workflow_dispatch_receipts(operation_id,receipt_sha256,generation,event_cursor,attempt,
                node_count,selected_count,header,state_root,binding)
            VALUES($operation,$receipt,$generation,$cursor,$attempt,$count,$selected,$header,$root,$binding);
            """);
        _ = insert.Parameters.AddWithValue("$receipt", digest);
        _ = insert.Parameters.AddWithValue("$generation", batch.Revision.Generation);
        _ = insert.Parameters.AddWithValue("$cursor", batch.Revision.EventCursor);
        _ = insert.Parameters.AddWithValue("$attempt", authority.Attempt);
        _ = insert.Parameters.AddWithValue("$count", evidence.Count);
        _ = insert.Parameters.AddWithValue("$selected", evidence.Proofs.Count);
        _ = insert.Parameters.AddWithValue("$header", evidence.HeaderFrame);
        _ = insert.Parameters.AddWithValue("$root", evidence.Root);
        _ = insert.Parameters.AddWithValue("$binding", evidence.Binding);
        _ = insert.ExecuteNonQuery();

        using SqliteCommand nodes = Command(database, transaction, operationId, """
            INSERT INTO workflow_dispatch_receipt_nodes(operation_id,receipt_sha256,attempt,ordinal,position,node_id,frame,siblings)
            VALUES($operation,$receipt,$attempt,$ordinal,$position,$node,$frame,$siblings);
            """);
        _ = nodes.Parameters.AddWithValue("$receipt", digest);
        _ = nodes.Parameters.AddWithValue("$attempt", authority.Attempt);
        SqliteParameter ordinal = nodes.Parameters.Add("$ordinal", SqliteType.Integer);
        SqliteParameter position = nodes.Parameters.Add("$position", SqliteType.Integer);
        SqliteParameter id = nodes.Parameters.Add("$node", SqliteType.Text);
        SqliteParameter frame = nodes.Parameters.Add("$frame", SqliteType.Blob);
        SqliteParameter siblings = nodes.Parameters.Add("$siblings", SqliteType.Blob);
        nodes.Prepare();
        for (int i = 0; i < evidence.Proofs.Count; i++)
        {
            IncrementalCheckpointRows.NodeProof proof = evidence.Proofs[i];
            ordinal.Value = i;
            position.Value = proof.Position;
            id.Value = proof.Id;
            frame.Value = proof.Frame;
            siblings.Value = proof.Siblings;
            _ = nodes.ExecuteNonQuery();
        }

        return digest;
    }

    // Historical read: no dependency on the current checkpoint revision. The
    // caller supplies the independently retained receipt identity. A receipt
    // is proof of admission, never proof of OS launch, exit or quiescence.
    internal static Receipt Read(SqliteConnection database, SqliteTransaction transaction, string operationId,
        string digest)
    {
        IncrementalCheckpointRows.Revision revision;
        int count;
        int selected;
        int attempt;
        byte[] header;
        byte[] root;
        byte[] binding;
        using (SqliteCommand query = Command(database, transaction, operationId, """
                   SELECT generation,event_cursor,attempt,node_count,selected_count,header,state_root,binding
                   FROM workflow_dispatch_receipts WHERE operation_id=$operation AND receipt_sha256=$receipt;
                   """))
        {
            _ = query.Parameters.AddWithValue("$receipt", digest);
            using SqliteDataReader row = query.ExecuteReader();
            if (!row.Read())
            {
                throw new InvalidDataException("Missing workflow dispatch receipt.");
            }

            attempt = row.GetInt32(2);
            count = row.GetInt32(3);
            selected = row.GetInt32(4);
            header = (byte[])row.GetValue(5);
            root = (byte[])row.GetValue(6);
            binding = (byte[])row.GetValue(7);
            revision = new(row.GetInt64(0), row.GetInt64(1), Convert.ToHexStringLower(root),
                Convert.ToHexStringLower(binding));
        }

        if (count is < 1 or > 16_384 || selected < 1 || selected > count || attempt is not (0 or 1))
        {
            throw new InvalidDataException("Invalid workflow dispatch receipt header.");
        }

        List<IncrementalCheckpointRows.NodeProof> proofs = new(selected);
        List<WorkflowDispatchNode> selection = new(selected);
        using (SqliteCommand query = Command(database, transaction, operationId, """
                   SELECT ordinal,position,node_id,frame,siblings,attempt FROM workflow_dispatch_receipt_nodes
                   WHERE operation_id=$operation AND receipt_sha256=$receipt ORDER BY ordinal;
                   """))
        {
            _ = query.Parameters.AddWithValue("$receipt", digest);
            using SqliteDataReader rows = query.ExecuteReader();
            while (rows.Read())
            {
                if (proofs.Count >= selected || rows.GetInt32(0) != proofs.Count || rows.GetInt32(5) != attempt)
                {
                    throw new InvalidDataException("Workflow dispatch receipt node order or attempt changed.");
                }

                int position = rows.GetInt32(1);
                string id = rows.GetString(2);
                proofs.Add(new(position, id, (byte[])rows.GetValue(3), (byte[])rows.GetValue(4)));
                selection.Add(new(id, position));
            }
        }

        WorkflowDispatchBatch batch = new(revision, selection);
        if (proofs.Count != selected || !string.Equals(Identity(batch), digest, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Workflow dispatch receipt identity changed.");
        }

        IncrementalCheckpointRows.VerifiedSelection verified = IncrementalCheckpointRows.VerifyEvidence(operationId,
            revision, new(count, header, root, binding, proofs));
        VerifyBatch(batch, verified, attempt);
        return new(digest, batch, attempt, verified.Head.Header, verified.Nodes);
    }

    private static void VerifyBatch(WorkflowDispatchBatch batch, IncrementalCheckpointRows.VerifiedSelection verified,
        int attempt)
    {
        WorkflowReport report = verified.Head.Header.Report;
        if (attempt is not (0 or 1) || report.Status != "running" || report.ResumeCount != attempt ||
            batch.Nodes.Count == 0 || batch.Nodes.Count != verified.Nodes.Count ||
            batch.Revision != verified.Head.Identity)
        {
            throw new InvalidDataException("Workflow dispatch receipt has no matching running batch.");
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        for (int i = 0; i < batch.Nodes.Count; i++)
        {
            NodeResult node = verified.Nodes[i];
            if (node.Id != batch.Nodes[i].Id || node.Status != "running" || !ids.Add(node.Id))
            {
                throw new InvalidDataException("Workflow dispatch receipt node differs from running intent.");
            }
        }
    }

    private static void VerifyAuthority(WorkflowDispatchBatch batch, IncrementalCheckpointRows.Head head,
        Authority authority)
    {
        NativeExecutionCheckpoint header = head.Header;
        if ((header with { Generation = 0, EventCursor = 0, Report = authority.Identity.Report }) !=
            authority.Identity ||
            header.EventCursor > authority.CommittedEventCursor || head.Count != authority.PlanNodeIds.Count ||
            !string.Equals(header.Report.ManifestHash, authority.ManifestDigest, StringComparison.OrdinalIgnoreCase) ||
            header.Report.SourceSnapshotId != authority.SourceSnapshotId)
        {
            throw new InvalidDataException("Workflow dispatch receipt differs from admitted execution identity.");
        }

        foreach (WorkflowDispatchNode node in batch.Nodes)
        {
            if ((uint)node.Position >= (uint)authority.PlanNodeIds.Count ||
                authority.PlanNodeIds[node.Position] != node.Id)
            {
                throw new InvalidDataException("Workflow dispatch receipt node differs from the authorized plan.");
            }
        }
    }

    // The binding already commits the exact header (including operation and
    // attempt), root and node count. The ordered positions specify the subset.
    // The retained proofs establish the corresponding frame contents and IDs.
    // This is a new domain-separated receipt identity, not FrameSha256.
    private static string Identity(WorkflowDispatchBatch batch)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("cmwf-workflow-dispatch-receipt-v1\n"u8);
        hash.AppendData(Convert.FromHexString(batch.Revision.BindingDigest));
        Span<byte> value = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(value, batch.Nodes.Count);
        hash.AppendData(value);
        foreach (WorkflowDispatchNode node in batch.Nodes)
        {
            BinaryPrimitives.WriteInt32LittleEndian(value, node.Position);
            hash.AppendData(value);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    [SuppressMessage("Security", "CA2100",
        Justification = "Only fixed SQL statements are passed to this helper; values are parameters.")]
    private static SqliteCommand Command(SqliteConnection database, SqliteTransaction transaction, string operationId,
        string text)
    {
        SqliteCommand command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        _ = command.Parameters.AddWithValue("$operation", operationId);
        return command;
    }
}