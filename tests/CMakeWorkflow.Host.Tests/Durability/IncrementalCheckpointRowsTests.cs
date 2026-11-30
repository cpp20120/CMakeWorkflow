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
            using (SqliteConnection database = Open(path))
            {
                Execute(database, IncrementalCheckpointRows.Schema);
                Save(database, state, null);
                Verify(database, state);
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
                Save(database, state with { Generation = 3 }, []);
                Check(Scalar(database, "SELECT count(*) FROM touched_nodes;") == 2,
                    "Metadata-only checkpoint rewrote a node.");
                state = state with { Generation = 3 };
                Verify(database, state);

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

                // An unchanged leaf substituted at another position must not
                // acquire the authority of the original committed node.
                Execute(database, """
                    UPDATE incremental_checkpoint_nodes SET frame=(SELECT frame FROM incremental_checkpoint_nodes
                        WHERE scope='operation' AND position=1) WHERE scope='operation' AND position=0;
                    """);
                Reject(() => Verify(database, state), "Swapped node frame was accepted.");
                Reject(() => Save(database, state with { Generation = 5 }, [0]),
                    "Dirty writer concealed corruption in the old record.");
                using SqliteCommand repair = database.CreateCommand();
                repair.CommandText = "UPDATE incremental_checkpoint_nodes SET frame=$frame WHERE scope='operation' AND position=0;";
                _ = repair.Parameters.AddWithValue("$frame", NativeExecutionReportCodec.EncodeCheckpointNode(report.Nodes[0]));
                _ = repair.ExecuteNonQuery();
                Verify(database, state);
                Execute(database, "UPDATE incremental_checkpoint_hashes SET digest=zeroblob(32) WHERE scope='operation' AND slot=1025;");
                Reject(() => Save(database, state with { Generation = 5 }, [0]),
                    "Corrupt authentication sibling was accepted.");
                Verify(database, state);
                Execute(database, "DELETE FROM incremental_checkpoint_nodes WHERE scope='operation' AND position=1;");
                Reject(() => Verify(database, state), "Missing node was accepted.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
        Console.WriteLine("Incremental checkpoint row, generation, canonical projection, rollback, reopen and corruption checks passed.");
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
        IncrementalCheckpointRows.Write(database, transaction, Scope, state, previous, dirty);
        transaction.Commit();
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
