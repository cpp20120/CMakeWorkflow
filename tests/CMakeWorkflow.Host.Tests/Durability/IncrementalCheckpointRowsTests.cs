using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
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
                Nodes = [.. Enumerable.Range(0, Count).Select(i => new NodeResult
                {
                    Id = FormattableString.Invariant($"node-{i}"),
                    Kind = "invoke",
                    BuildDirectory = directory.FullName,
                    WorkingDirectory = directory.FullName,
                    Target = "all"
                })]
            };
            NativeExecutionCheckpoint state = new("workspace", Scope, "request", "manifest", "plan", "dispatch",
                directory.FullName, 1, 0, report);
            VerifySmallShapes(state);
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
                repair.CommandText = "UPDATE incremental_checkpoint_nodes SET frame=$frame WHERE scope='operation' AND position=0;";
                _ = repair.Parameters.AddWithValue("$frame", NativeExecutionReportCodec.EncodeCheckpointNode(report.Nodes[0]));
                _ = repair.ExecuteNonQuery();
                Verify(database, state);
                Execute(database, "UPDATE incremental_checkpoint_nodes SET node_id='substituted' WHERE scope='operation' AND position=0;");
                Reject(() => ReadNodes(database, revision, [0]), "Partial read accepted a changed node identity.");
                Execute(database, "UPDATE incremental_checkpoint_nodes SET node_id='node-0' WHERE scope='operation' AND position=0;");
                Execute(database, "UPDATE incremental_checkpoint_hashes SET digest=zeroblob(32) WHERE scope='operation' AND slot=1025;");
                Reject(() => ReadNodes(database, revision, [0]), "Partial read accepted a corrupt sibling.");
                Reject(() => ReadNodes(database, revision, [1]), "Partial read accepted a corrupt leaf.");
                Reject(() => Save(database, state with { Generation = 5 }, [0]),
                    "Corrupt authentication sibling was accepted.");
                Verify(database, state);
                Execute(database, "DELETE FROM incremental_checkpoint_nodes WHERE scope='operation' AND position=1;");
                Reject(() => Verify(database, state), "Missing node was accepted.");
                Reject(() => ReadNodes(database, revision, [1]), "Partial read accepted a missing node.");
                Execute(database, "DELETE FROM incremental_checkpoint_hashes WHERE scope='operation' AND slot=3;");
                Reject(() => ReadNodes(database, revision, [0]), "Partial read accepted a missing authentication sibling.");
                Execute(database, "UPDATE incremental_checkpoint_heads SET binding=zeroblob(32) WHERE scope='operation';");
                Reject(() => ReadNodes(database, revision, [Count - 1]), "Partial read accepted a corrupt header binding.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
        Console.WriteLine("Incremental checkpoint row, generation, canonical projection, partial reads, rollback, reopen and corruption checks passed.");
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
            VerifySelection(database, state, Revision(database), [.. Enumerable.Range(0, count).Reverse()]);
        }
    }

    private static IncrementalCheckpointRows.Revision Revision(SqliteConnection database)
    {
        using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
        IncrementalCheckpointRows.Head head = IncrementalCheckpointRows.ReadHead(database, transaction, Scope) ??
            throw new System.Diagnostics.UnreachableException("Expected checkpoint head.");
        transaction.Commit();
        return head.Identity;
    }

    private static IReadOnlyList<NodeResult> ReadNodes(SqliteConnection database,
        IncrementalCheckpointRows.Revision revision, IReadOnlyList<int> positions)
    {
        using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
        IReadOnlyList<NodeResult> nodes = IncrementalCheckpointRows.ReadNodes(database, transaction, Scope, revision, positions);
        transaction.Commit();
        return nodes;
    }

    private static void VerifySelection(SqliteConnection database, NativeExecutionCheckpoint state,
        IncrementalCheckpointRows.Revision revision, IReadOnlyList<int> positions)
    {
        IReadOnlyList<NodeResult> nodes = ReadNodes(database, revision, positions);
        Check(nodes.Count == positions.Count, "Partial checkpoint read returned the wrong number of nodes.");
        for (int i = 0; i < positions.Count; i++)
        {
            Check(NativeExecutionReportCodec.EncodeCheckpointNode(nodes[i]).AsSpan().SequenceEqual(
                NativeExecutionReportCodec.EncodeCheckpointNode(state.Report.Nodes[positions[i]])),
                "Partial checkpoint read changed node contents or selection order.");
        }
    }

    private static SqliteConnection Open(string path)
    {
        SqliteConnection database = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        database.Open();
        return database;
    }

    private static void Save(SqliteConnection database, NativeExecutionCheckpoint state, IEnumerable<int>? dirty)
    {
        using SqliteTransaction transaction = database.BeginTransaction();
        IncrementalCheckpointRows.Head? previous = IncrementalCheckpointRows.ReadHead(database, transaction, Scope);
        IncrementalCheckpointRows.Revision written = IncrementalCheckpointRows.WriteRevision(database, transaction, Scope, state, previous, dirty);
        transaction.Commit();
        Check(written == Revision(database) && written.Generation == state.Generation && written.EventCursor == state.EventCursor,
            "Committed write returned a different checkpoint revision.");
    }

    private static void Verify(SqliteConnection database, NativeExecutionCheckpoint expected)
    {
        using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
        NativeExecutionCheckpoint actual = IncrementalCheckpointRows.Read(database, transaction, Scope);
        Check(NativeExecutionReportCodec.EncodeCheckpoint(actual).AsSpan().SequenceEqual(NativeExecutionReportCodec.EncodeCheckpoint(expected)),
            "Reassembled report differs from the original canonical checkpoint.");
        transaction.Commit();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "Only fixed SQL fixture statements are supplied.")]
    private static void Execute(SqliteConnection database, string sql)
    {
        using SqliteCommand command = database.CreateCommand();
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "Only fixed SQL fixture statements are supplied.")]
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
