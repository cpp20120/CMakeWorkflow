using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static class IncrementalCheckpointRowsTests
{
    private const string Scope = "operation";
    private const int Count = 1024;

    internal static void Run()
    {
        SQLitePCL.Batteries.Init();
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cmwf-row-checkpoint-");
        try
        {
            string path = Path.Combine(directory.FullName, "checkpoint.sqlite");
            WorkflowReport report = new()
            {
                Workflow = Path.Combine(directory.FullName, "workflow.json"),
                ManifestHash = new string('a', 64),
                Nodes =
                [
                    .. Enumerable.Range(0, Count).Select(i => new NodeResult
                    {
                        Id = FormattableString.Invariant($"node-{i}"),
                        Kind = "invoke",
                        BuildDirectory = directory.FullName,
                        WorkingDirectory = directory.FullName,
                        Target = "all"
                    })
                ]
            };
            NativeExecutionCheckpoint state = new("workspace", Scope, "request", "manifest", "plan", "dispatch",
                directory.FullName, 1, 0, report);
            VerifySmallShapes(state);
            VerifyDispatchReceipts(state, Path.Combine(directory.FullName, "dispatch-receipts.sqlite"));
            using (SqliteConnection database = Open(path))
            {
                Execute(database, IncrementalCheckpointRows.Schema);
                Save(database, state, null);
                Verify(database, state);
                IncrementalCheckpointRows.Revision initial = Revision(database);
                VerifySelection(database, state, initial, [Count - 1, 0, 511]);
                VerifySelection(database, state, initial, []);
                Reject(() => ReadNodes(database, initial, [-1]), "Negative selection position was accepted.");
                Reject(() => ReadNodes(database, initial, [Count]), "Out-of-range selection was accepted.");
                Reject(() => ReadNodes(database, initial, [0, 0]), "Duplicate selection position was accepted.");
                Reject(() => ReadNodes(database, initial with { EventCursor = 1 }, [0]),
                    "Incorrect event cursor was accepted.");
                Reject(() => ReadNodes(database, initial with { StateRoot = new string('0', 64) }, [0]),
                    "Incorrect root was accepted.");
                Reject(() => ReadNodes(database, initial with { BindingDigest = new string('0', 64) }, [0]),
                    "Incorrect binding digest was accepted.");
                Execute(database, """
                                  CREATE TEMP TABLE touched_nodes(position INTEGER);
                                  CREATE TEMP TABLE touched_hashes(slot INTEGER);
                                  CREATE TEMP TRIGGER observe_nodes AFTER UPDATE ON main.incremental_checkpoint_nodes
                                      BEGIN INSERT INTO touched_nodes VALUES(new.position); END;
                                  CREATE TEMP TRIGGER observe_hashes AFTER UPDATE ON main.incremental_checkpoint_hashes
                                      BEGIN INSERT INTO touched_hashes VALUES(new.slot); END;
                                  """);
                report.Nodes[0].Status = "running";
                report.Nodes[Count - 1].Status = "running";
                state = state with { Generation = 2, EventCursor = 3 };
                Save(database, state, [0, Count - 1, 0]);
                Check(Scalar(database, "SELECT count(*) FROM touched_nodes;") == 2,
                    "Only unique dirty node records may be written.");
                Check(Scalar(database, "SELECT count(*) FROM touched_hashes;") == 22,
                    "Two dirty nodes must update only two logarithmic authentication paths.");
                Verify(database, state);
                IncrementalCheckpointRows.Revision changed = Revision(database);
                VerifySelection(database, state, changed, [Count - 1, 0]);
                Reject(() => ReadNodes(database, initial, [0]), "Stale revision was accepted.");
                Save(database, state with { Generation = 3 }, []);
                Check(Scalar(database, "SELECT count(*) FROM touched_nodes;") == 2,
                    "Metadata-only checkpoint rewrote a node.");
                state = state with { Generation = 3 };
                Verify(database, state);
                IncrementalCheckpointRows.Revision metadata = Revision(database);
                Check(metadata.StateRoot == changed.StateRoot && metadata.BindingDigest != changed.BindingDigest,
                    "Metadata-only revision must preserve the state root but change the binding.");
                Reject(() => ReadNodes(database, changed, [0]), "Metadata-only stale revision was accepted.");
                VerifySelection(database, state, metadata, [0, Count - 1]);
                Check(Scalar(database, "SELECT count(*) FROM touched_nodes;") == 2 &&
                      Scalar(database, "SELECT count(*) FROM touched_hashes;") == 22,
                    "Partial reads wrote node records or authentication paths.");

                report.Nodes[0].Status = "succeeded";
                Reject(() => Save(database, state with { Generation = 4 }, [0, Count]),
                    "A bad dirty index must fail after partial transactional writes.");
                report.Nodes[0].Status = "running";
                Verify(database, state);
                Check(Scalar(database, "SELECT count(*) FROM touched_nodes;") == 2,
                    "Rollback retained partial node updates.");
                Reject(() => Save(database, state with { Generation = 5 }, [0]),
                    "Generation gaps must be rejected.");
                Reject(() => Save(database, state with { Generation = 4, EventCursor = 2 }, []),
                    "Event cursor rollback must be rejected.");
            }

            using (SqliteConnection database = Open(path))
            {
                Verify(database, state);
                report.Nodes[0].Status = "succeeded";
                report.Nodes[Count - 1].Status = "succeeded";
                state = state with { Generation = 4 };
                Save(database, state, [0, Count - 1]);
                Verify(database, state);

                IncrementalCheckpointRows.Revision revision = Revision(database);
                VerifySelection(database, state, revision, [0, Count - 1]);
                // An unchanged leaf substituted at another position must not
                // acquire the authority of the original committed node.
                Execute(database, """
                                  UPDATE incremental_checkpoint_nodes SET frame=(SELECT frame FROM incremental_checkpoint_nodes
                                      WHERE scope='operation' AND position=1) WHERE scope='operation' AND position=0;
                                  """);
                Reject(() => Verify(database, state), "Swapped node frame was accepted.");
                Reject(() => ReadNodes(database, revision, [0]), "Partial read accepted a swapped frame.");
                // An unrelated frame is not decoded or audited by a partial read.
                VerifySelection(database, state, revision, [Count - 1]);
                Reject(() => Save(database, state with { Generation = 5 }, [0]),
                    "Dirty writer concealed corruption in the old record.");
                using SqliteCommand repair = database.CreateCommand();
                repair.CommandText =
                    "UPDATE incremental_checkpoint_nodes SET frame=$frame WHERE scope='operation' AND position=0;";
                _ = repair.Parameters.AddWithValue("$frame",
                    NativeExecutionReportCodec.EncodeCheckpointNode(report.Nodes[0]));
                _ = repair.ExecuteNonQuery();
                Verify(database, state);
                Execute(database,
                    "UPDATE incremental_checkpoint_nodes SET node_id='substituted' WHERE scope='operation' AND position=0;");
                Reject(() => ReadNodes(database, revision, [0]), "Partial read accepted a changed node identity.");
                Execute(database,
                    "UPDATE incremental_checkpoint_nodes SET node_id='node-0' WHERE scope='operation' AND position=0;");
                Execute(database,
                    "UPDATE incremental_checkpoint_hashes SET digest=zeroblob(32) WHERE scope='operation' AND slot=1025;");
                Reject(() => ReadNodes(database, revision, [0]), "Partial read accepted a corrupt sibling.");
                Reject(() => ReadNodes(database, revision, [1]), "Partial read accepted a corrupt leaf.");
                Reject(() => Save(database, state with { Generation = 5 }, [0]),
                    "Corrupt authentication sibling was accepted.");
                Verify(database, state);
                Execute(database, "DELETE FROM incremental_checkpoint_nodes WHERE scope='operation' AND position=1;");
                Reject(() => Verify(database, state), "Missing node was accepted.");
                Reject(() => ReadNodes(database, revision, [1]), "Partial read accepted a missing node.");
                Execute(database, "DELETE FROM incremental_checkpoint_hashes WHERE scope='operation' AND slot=3;");
                Reject(() => ReadNodes(database, revision, [0]),
                    "Partial read accepted a missing authentication sibling.");
                Execute(database,
                    "UPDATE incremental_checkpoint_heads SET binding=zeroblob(32) WHERE scope='operation';");
                Reject(() => ReadNodes(database, revision, [Count - 1]),
                    "Partial read accepted a corrupt header binding.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        Console.WriteLine(
            "Incremental checkpoint row, partial read, dispatch receipt, rollback, reopen and corruption checks passed.");
    }

    private static void VerifyDispatchReceipts(NativeExecutionCheckpoint fixture, string path)
    {
        WorkflowReport report = new()
        {
            Workflow = fixture.Report.Workflow,
            ManifestHash = fixture.Report.ManifestHash,
            Nodes = [.. fixture.Report.Nodes.Take(5).Select(NativeExecutionReportCodec.CloneNode)]
        };
        NativeExecutionCheckpoint state = fixture with { Report = report };
        WorkflowDispatchReceipts.Authority authority = new(
            state with { Generation = 0, EventCursor = 0, Report = new() },
            report.ManifestHash, report.SourceSnapshotId, 0, 0, [.. report.Nodes.Select(node => node.Id)]);
        string first;
        string second;
        string third;
        using (SqliteConnection database = Open(path))
        {
            Execute(database, """
                              PRAGMA foreign_keys=ON;
                              CREATE TABLE accepted_workflows(operation_id TEXT PRIMARY KEY);
                              INSERT INTO accepted_workflows VALUES('operation');
                              """);
            Execute(database, IncrementalCheckpointRows.Schema);
            Execute(database, WorkflowDispatchReceipts.Schema);
            report.Nodes[1].Status = "running";
            Save(database, state, null);
            WorkflowDispatchBatch batch = Batch(database, report, [1]);
            Reject(() => InsertReceipt(database, batch with { Nodes = [] }, authority),
                "Empty dispatch batch was accepted.");
            Reject(() => InsertReceipt(database, Batch(database, report, [2]), authority),
                "Pending node was authorized.");
            Reject(() => InsertReceipt(database, batch with { Nodes = [new("wrong", 1)] }, authority),
                "Wrong node identity was authorized.");
            Reject(
                () => InsertReceipt(database, batch,
                    authority with { PlanNodeIds = ["node-0", "wrong", "node-2", "node-3", "node-4"] }),
                "Node outside the authorized plan was admitted.");
            Reject(
                () => InsertReceipt(database, batch,
                    authority with { Identity = authority.Identity with { DispatchIdentity = "wrong" } }),
                "Changed plan authorization was accepted.");
            Reject(() => InsertReceipt(database, batch, authority with { ManifestDigest = new string('b', 64) }),
                "Changed admitted manifest was accepted.");
            Reject(() => InsertReceipt(database, batch, authority with { SourceSnapshotId = "wrong" }),
                "Changed source snapshot was accepted.");
            Reject(() => InsertReceipt(database, batch, authority with { Attempt = 1 }),
                "Wrong attempt was authorized.");
            Check(Scalar(database, "SELECT count(*) FROM workflow_dispatch_receipts;") == 0,
                "Rejected batch wrote a receipt.");

            first = InsertReceipt(database, batch, authority);
            Check(ReadReceipt(database, first).Batch.Revision == batch.Revision,
                "Receipt lost the committed revision.");
            RejectSql(() => InsertReceipt(database, batch, authority), "Repeated batch was authorized.");

            // Node 1 remains active. A later receipt must contain only the new
            // batch and must not scan or admit all running nodes.
            report.Nodes[4].Status = "running";
            report.Nodes[0].Status = "running";
            state = state with { Generation = 2, EventCursor = 3 };
            Save(database, state, [4, 0]);
            WorkflowDispatchBatch later = Batch(database, report, [4, 0]);
            Reject(() => InsertReceipt(database, batch, authority), "Stale dispatch revision was accepted.");
            Reject(() => InsertReceipt(database, later, authority), "Future event cursor was accepted.");
            authority = authority with { CommittedEventCursor = 3 };
            second = InsertReceipt(database, later, authority);
            WorkflowDispatchReceipts.Receipt receipt = ReadReceipt(database, second);
            Check(receipt.Batch.Nodes.SequenceEqual(later.Nodes) &&
                  receipt.Nodes.All(node => node.Status == "running") &&
                  receipt.Attempt == 0 && receipt.Sha256 != later.Revision.BindingDigest,
                "Receipt changed the batch order, running evidence or digest domain.");
            Check(Scalar(database, "SELECT count(*) FROM workflow_dispatch_receipt_nodes;") == 3,
                "Receipt unexpectedly included an earlier active node.");

            report.Nodes[1].Status = "succeeded";
            report.Nodes[2].Status = "running";
            state = state with { Generation = 3 };
            Save(database, state, [1, 2]);
            // Node 0 was previously authorized and is still running. Inserting
            // it after a new node fails the unique per-attempt constraint. The
            // header and the first inserted node must roll back together.
            RejectSql(() => InsertReceipt(database, Batch(database, report, [2, 0]), authority),
                "A new revision re-authorized an existing node attempt.");
            Check(Scalar(database, "SELECT count(*) FROM workflow_dispatch_receipts;") == 2 &&
                  Scalar(database, "SELECT count(*) FROM workflow_dispatch_receipt_nodes;") == 3,
                "Conflicting dispatch retained a partial receipt.");
            third = InsertReceipt(database, Batch(database, report, [2]), authority);
            Check(ReadReceipt(database, first).Nodes.Single().Status == "running",
                "Historical receipt read the current node instead of its original frame.");

            // A new attempt may only be supplied after the Host's existing
            // explicit recovery/one-shot claim. Here we test storage isolation
            // between attempts, not the policy that admits a resume.
            report.ResumeCount = 1;
            state = state with { Generation = 4 };
            Save(database, state, []);
            string resumed = InsertReceipt(database, Batch(database, report, [0]), authority with { Attempt = 1 });
            Check(ReadReceipt(database, resumed).Attempt == 1, "Receipt lost the attempt identity.");

            // An unselected corrupt frame is outside this proof. No global
            // reconstruction should be required for either capture or read.
            report.Nodes[3].Status = "running";
            state = state with { Generation = 5 };
            Save(database, state, [3]);
            Execute(database, """
                              UPDATE incremental_checkpoint_nodes SET frame=(SELECT frame FROM incremental_checkpoint_nodes
                                  WHERE scope='operation' AND position=2) WHERE scope='operation' AND position=1;
                              """);
            _ = InsertReceipt(database, Batch(database, report, [3]), authority with { Attempt = 1 });
            Reject(() => Verify(database, state), "Full verification failed to notice unrelated frame corruption.");
            Check(ReadReceipt(database, second).Batch.Nodes.SequenceEqual(later.Nodes),
                "Historical receipt depends on mutable checkpoint rows.");
        }

        using (SqliteConnection database = Open(path))
        {
            Check(ReadReceipt(database, first).Nodes.Single().Id == "node-1" &&
                  ReadReceipt(database, third).Nodes.Single().Id == "node-2", "Reopened receipts changed identity.");
            RejectSql(() => Execute(database, "UPDATE workflow_dispatch_receipts SET generation=99;"),
                "Receipt header was mutable.");
            RejectSql(() => Execute(database, "DELETE FROM workflow_dispatch_receipt_nodes;"),
                "Receipt nodes were mutable.");
            Execute(database, """
                              INSERT INTO accepted_workflows VALUES('other-operation');
                              INSERT INTO workflow_dispatch_receipts
                              SELECT 'other-operation',receipt_sha256,generation,event_cursor,attempt,node_count,selected_count,header,state_root,binding
                              FROM workflow_dispatch_receipts WHERE operation_id='operation';
                              INSERT INTO workflow_dispatch_receipt_nodes
                              SELECT 'other-operation',receipt_sha256,attempt,ordinal,position,node_id,frame,siblings
                              FROM workflow_dispatch_receipt_nodes WHERE operation_id='operation';
                              """);
            Reject(() => ReadReceipt(database, first, "other-operation"),
                "A copied receipt authorized a different operation.");
            // Inject corruption outside the normal immutable writer path.
            Execute(database, """
                              DROP TRIGGER workflow_receipt_node_no_update;
                              UPDATE workflow_dispatch_receipt_nodes SET siblings=zeroblob(length(siblings)) WHERE position=4;
                              """);
            Reject(() => ReadReceipt(database, second), "Historical receipt accepted a corrupted authentication path.");
            Check(ReadReceipt(database, first).Attempt == 0, "Unrelated receipt failed after localized corruption.");
        }
    }

    private static WorkflowDispatchBatch Batch(SqliteConnection database, WorkflowReport report,
        IReadOnlyList<int> positions) =>
        new(Revision(database),
            [.. positions.Select(position => new WorkflowDispatchNode(report.Nodes[position].Id, position))]);

    private static string InsertReceipt(SqliteConnection database, WorkflowDispatchBatch batch,
        WorkflowDispatchReceipts.Authority authority)
    {
        using SqliteTransaction transaction = database.BeginTransaction();
        string digest = WorkflowDispatchReceipts.Insert(database, transaction, Scope, batch, authority);
        transaction.Commit();
        return digest;
    }

    private static WorkflowDispatchReceipts.Receipt ReadReceipt(SqliteConnection database, string digest,
        string operation = Scope)
    {
        using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
        WorkflowDispatchReceipts.Receipt receipt =
            WorkflowDispatchReceipts.Read(database, transaction, operation, digest);
        transaction.Commit();
        return receipt;
    }

    private static void RejectSql(Action action, string message)
    {
        try
        {
            action();
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            return;
        }

        throw new System.Diagnostics.UnreachableException(message);
    }

    private static void VerifySmallShapes(NativeExecutionCheckpoint fixture)
    {
        int[] counts = [0, 1, 3];
        foreach (int count in counts)
        {
            using SqliteConnection database = new("Data Source=:memory:;Pooling=False");
            database.Open();
            Execute(database, IncrementalCheckpointRows.Schema);
            NativeExecutionCheckpoint state = fixture with
            {
                Report = new()
                {
                    Workflow = fixture.Report.Workflow,
                    ManifestHash = fixture.Report.ManifestHash,
                    Nodes = [.. fixture.Report.Nodes.Take(count)]
                }
            };
            Save(database, state, null);
            IncrementalCheckpointRows.Revision revision = Revision(database);
            int[] positions = [.. Enumerable.Range(0, count).Reverse()];
            VerifySelection(database, state, revision, positions);
            using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
            IncrementalCheckpointRows.CapturedSelection captured = IncrementalCheckpointRows.CaptureSelection(database,
                transaction, Scope, revision, positions);
            transaction.Commit();
            IncrementalCheckpointRows.VerifiedSelection detached =
                IncrementalCheckpointRows.VerifyEvidence(Scope, revision, captured.Evidence);
            Check(detached.Head.Identity == revision && detached.Nodes.Select(node => node.Id)
                    .SequenceEqual(positions.Select(position => state.Report.Nodes[position].Id)),
                "Detached proof changed selection order.");
            Reject(
                () => IncrementalCheckpointRows.VerifyEvidence(Scope, revision,
                    captured.Evidence with { Count = count + 1 }),
                "Detached proof accepted a changed node count.");
            if (count > 0)
            {
                IncrementalCheckpointRows.NodeProof first = captured.Evidence.Proofs[0];
                Reject(() => IncrementalCheckpointRows.VerifyEvidence(Scope, revision,
                        captured.Evidence with { Proofs = [first with { Siblings = [.. first.Siblings, 0] }] }),
                    "Detached proof accepted an invalid path length.");
            }
        }
    }

    private static IncrementalCheckpointRows.Revision Revision(SqliteConnection database)
    {
        using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
        IncrementalCheckpointRows.Head head = IncrementalCheckpointRows.ReadHead(database, transaction, Scope) ??
                                              throw new System.Diagnostics.UnreachableException(
                                                  "Expected checkpoint head.");
        transaction.Commit();
        return head.Identity;
    }

    private static IReadOnlyList<NodeResult> ReadNodes(SqliteConnection database,
        IncrementalCheckpointRows.Revision revision, IReadOnlyList<int> positions)
    {
        using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
        IReadOnlyList<NodeResult> nodes =
            IncrementalCheckpointRows.ReadNodes(database, transaction, Scope, revision, positions);
        transaction.Commit();
        return nodes;
    }

    private static void VerifySelection(
        SqliteConnection database,
        NativeExecutionCheckpoint state,
        IncrementalCheckpointRows.Revision revision,
        int[] positions)
    {
        IReadOnlyList<NodeResult> nodes =
            ReadNodes(database, revision, positions);

        Check(nodes.Count == positions.Length,
            "Partial checkpoint read returned the wrong number of nodes.");

        for (int i = 0; i < positions.Length; i++)
        {
            Check(NativeExecutionReportCodec.EncodeCheckpointNode(nodes[i])
                    .AsSpan().SequenceEqual(
                        NativeExecutionReportCodec.EncodeCheckpointNode(
                            state.Report.Nodes[positions[i]])),
                "Partial checkpoint read changed node contents or selection order.");
        }
    }

    private static SqliteConnection Open(string path)
    {
        SqliteConnection database =
            new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        database.Open();
        return database;
    }

    private static void Save(SqliteConnection database, NativeExecutionCheckpoint state, IEnumerable<int>? dirty)
    {
        using SqliteTransaction transaction = database.BeginTransaction();
        IncrementalCheckpointRows.Head? previous = IncrementalCheckpointRows.ReadHead(database, transaction, Scope);
        IncrementalCheckpointRows.Revision written =
            IncrementalCheckpointRows.WriteRevision(database, transaction, Scope, state, previous, dirty);
        transaction.Commit();
        Check(
            written == Revision(database) && written.Generation == state.Generation &&
            written.EventCursor == state.EventCursor,
            "Committed write returned a different checkpoint revision.");
    }

    private static void Verify(SqliteConnection database, NativeExecutionCheckpoint expected)
    {
        using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
        NativeExecutionCheckpoint actual = IncrementalCheckpointRows.Read(database, transaction, Scope);
        Check(
            NativeExecutionReportCodec.EncodeCheckpoint(actual).AsSpan()
                .SequenceEqual(NativeExecutionReportCodec.EncodeCheckpoint(expected)),
            "Reassembled report differs from the original canonical checkpoint.");
        transaction.Commit();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100",
        Justification = "Only fixed SQL fixture statements are supplied.")]
    private static void Execute(SqliteConnection database, string sql)
    {
        using SqliteCommand command = database.CreateCommand();
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100",
        Justification = "Only fixed SQL fixture statements are supplied.")]
    private static long Scalar(SqliteConnection database, string sql)
    {
        using SqliteCommand command = database.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private static void Reject(Action action, string message)
    {
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            return;
        }

        throw new System.Diagnostics.UnreachableException(message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new System.Diagnostics.UnreachableException(message);
        }
    }
}