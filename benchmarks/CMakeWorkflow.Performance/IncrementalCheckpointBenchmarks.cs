using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using BenchmarkDotNet.Attributes;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Performance;

[MemoryDiagnoser]
[SuppressMessage("Maintainability", "CA1515", Justification = "BenchmarkDotNet generates a derived benchmark host.")]
public class IncrementalCheckpointBenchmarks : IDisposable
{
    private const string Scope = "benchmark-operation";
    private DirectoryInfo directory = null!;
    private SqliteConnection database = null!;
    private NativeExecutionCheckpoint state = null!;
    private int[] one = [];
    private int[] eight = [];
    private int[] sixtyFour = [];

    [Params(100, 1000, 10000, 16384)]
    public int Nodes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        SQLitePCL.Batteries.Init();
        directory = Directory.CreateTempSubdirectory("cmwf-checkpoint-bench-");
        database = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory.FullName, "checkpoint.sqlite"),
            Pooling = false
        }.ToString());
        database.Open();
        using SqliteCommand schema = database.CreateCommand();
        schema.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE full_checkpoint (scope TEXT PRIMARY KEY, generation INTEGER NOT NULL,
                sha256 BLOB NOT NULL, frame BLOB NOT NULL) STRICT, WITHOUT ROWID;
            """;
        _ = schema.ExecuteNonQuery();
        schema.CommandText = IncrementalCheckpointRows.Schema;
        _ = schema.ExecuteNonQuery();
        string digest = new('a', 64);
        WorkflowReport report = new()
        {
            Workflow = Path.Combine(directory.FullName, "workflow.json"),
            ManifestHash = digest,
            Nodes = [.. Enumerable.Range(0, Nodes).Select(i => new NodeResult
            {
                Id = FormattableString.Invariant($"node-{i}"), Kind = "invoke",
                BuildDirectory = directory.FullName, WorkingDirectory = directory.FullName, Target = "all"
            })]
        };
        state = new("workspace", Scope, digest, digest, digest, digest, directory.FullName, 1, 0, report);
        one = Indices(1);
        eight = Indices(8);
        sixtyFour = Indices(64);
        using (SqliteTransaction tx = database.BeginTransaction())
        {
            IncrementalCheckpointRows.Write(database, tx, Scope, state, null, null);
            tx.Commit();
        }
        using (SqliteTransaction tx = database.BeginTransaction())
        {
            WriteFull(tx);
            tx.Commit();
        }
        using SqliteTransaction read = database.BeginTransaction(deferred: true);
        NativeExecutionCheckpoint restored = IncrementalCheckpointRows.Read(database, read, Scope);
        if (!NativeExecutionReportCodec.EncodeCheckpoint(restored).AsSpan().SequenceEqual(NativeExecutionReportCodec.EncodeCheckpoint(state)))
        {
            throw new InvalidDataException("Initial incremental checkpoint differs from full checkpoint.");
        }
        read.Commit();
    }

    private int[] Indices(int count) => [.. Enumerable.Range(0, count).Select(i => (int)((long)i * Nodes / count))];

    private void Advance(int[] dirty)
    {
        foreach (int i in dirty)
        {
            NodeResult node = state.Report.Nodes[i];
            node.Status = node.Status == "running" ? "succeeded" : "running";
        }
        state = state with { Generation = checked(state.Generation + 1), EventCursor = checked(state.EventCursor + 1) };
    }

    private void WriteFull(SqliteTransaction tx)
    {
        byte[] frame = NativeExecutionReportCodec.EncodeCheckpoint(state);
        using SqliteCommand command = database.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO full_checkpoint(scope,generation,sha256,frame) VALUES($scope,$generation,$hash,$frame)
            ON CONFLICT(scope) DO UPDATE SET generation=excluded.generation,sha256=excluded.sha256,frame=excluded.frame;
            """;
        _ = command.Parameters.AddWithValue("$scope", Scope);
        _ = command.Parameters.AddWithValue("$generation", state.Generation);
        _ = command.Parameters.AddWithValue("$hash", SHA256.HashData(frame));
        _ = command.Parameters.AddWithValue("$frame", frame);
        _ = command.ExecuteNonQuery();
    }

    [Benchmark(Baseline = true)]
    public long FullCheckpointCommit()
    {
        Advance(one);
        using SqliteTransaction tx = database.BeginTransaction();
        WriteFull(tx);
        tx.Commit();
        return state.Generation;
    }

    private long CommitRows(int[]? dirty)
    {
        Advance(dirty ?? one);
        using SqliteTransaction tx = database.BeginTransaction();
        IncrementalCheckpointRows.Head previous = IncrementalCheckpointRows.ReadHead(database, tx, Scope)
            ?? throw new InvalidDataException("Missing checkpoint.");
        IncrementalCheckpointRows.Write(database, tx, Scope, state, previous, dirty);
        tx.Commit();
        return state.Generation;
    }

    [Benchmark] public long FullRowRewrite() => CommitRows(null);
    [Benchmark] public long CommitOneDirtyNode() => CommitRows(one);
    [Benchmark] public long CommitEightDirtyNodes() => CommitRows(eight);
    [Benchmark] public long Commit64DirtyNodes() => CommitRows(sixtyFour);

    [GlobalCleanup]
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            database?.Dispose();
            directory?.Delete(recursive: true);
        }
    }
}