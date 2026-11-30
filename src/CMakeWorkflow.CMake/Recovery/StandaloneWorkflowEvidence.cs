using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Contracts.Workflows;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.CMake.Recovery;

// A standalone run holds the existing runner lease. This store binds its input,
// dispatch plan and checkpoint without introducing Host admission or task ownership.
internal sealed class StandaloneWorkflowEvidence : IDisposable
{
    private const int ApplicationId = 0x434D5753;
    private const int Limit = 16777224;
    private readonly string directory;
    private readonly SqliteConnection database;
    private readonly bool incremental;

    internal sealed record Input(string Operation, string Source, string SourceSha, byte[] Manifest,
        byte[] Plan, string? Controller, int Jobs);

    static StandaloneWorkflowEvidence()
    {
        SQLitePCL.Batteries.Init();
    }

    private static string Namespace(string directory) => Path.Combine(directory, "run.native");

    internal static bool Exists(string directory) => Path.Exists(Namespace(directory)) ||
        new DirectoryInfo(Namespace(directory)).LinkTarget is not null;

    private StandaloneWorkflowEvidence(string directory, SqliteOpenMode mode, Action<string>? guard)
    {
        this.directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string root = Namespace(this.directory);
        string path = Path.Combine(root, "evidence.sqlite");
        foreach (string candidate in new[] { root, path, path + "-journal", path + "-wal", path + "-shm" })
        {
            guard?.Invoke(candidate);
            if (new FileInfo(candidate).LinkTarget is not null ||
                (Path.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0))
            {
                throw new InvalidDataException("Standalone evidence cannot be redirected.");
            }
        }

        database = new(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        try
        {
            database.Open();
            if (mode != SqliteOpenMode.ReadWriteCreate)
            {
                using SqliteCommand query = database.CreateCommand();
                query.CommandText = "SELECT user_version FROM pragma_application_id, pragma_user_version WHERE application_id=$application;";
                _ = query.Parameters.AddWithValue("$application", ApplicationId);
                incremental = query.ExecuteScalar() switch
                {
                    1L => false,
                    2L => true,
                    _ => throw new InvalidDataException("Unrecognized standalone workflow evidence.")
                };
            }
            else
            {
                incremental = IncrementalCheckpointRows.EnabledForNewStores;
            }

            if (mode != SqliteOpenMode.ReadOnly)
            {
                using SqliteCommand sync = database.CreateCommand();
                sync.CommandText = "PRAGMA synchronous=FULL;";
                _ = sync.ExecuteNonQuery();
            }
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    internal static StandaloneWorkflowEvidence Open(string directory, bool writable = false, Action<string>? guard = null) =>
        new(directory, writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, guard);

    internal static byte[] EncodeManifest(WorkflowDocument document)
    {
        byte[] segment = CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(document));
        WorkflowDocument restored = ProductionWorkflowCodec.Decode(segment);
        return JsonElement.DeepEquals(JsonSerializer.SerializeToElement(document, WorkflowDefinitionJson.Default.WorkflowDocument),
            JsonSerializer.SerializeToElement(restored, WorkflowDefinitionJson.Default.WorkflowDocument))
            ? CapnpWire.Frame(segment)
            : throw new InvalidDataException("Workflow cannot be represented losslessly in native persistence.");
    }

    internal static Task<WorkflowPlan> LoadPlanAsync(Input input, WorkflowReport checkpoint, CancellationToken ct) =>
        WorkflowPlanner.LoadDocumentAsync(input.Source, ProductionWorkflowCodec.Decode(CapnpWire.Unframe(input.Manifest)),
            input.SourceSha, checkpoint.Nodes.Select(node => node.Id).ToArray(), input.Controller, ct);

    internal static async Task PublishAsync(string directory, string? controller, WorkflowPlan plan, int jobs,
        byte[] manifest, IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains, CancellationToken ct)
    {
        Input input = new(Guid.NewGuid().ToString("N"), plan.File, plan.ManifestHash, manifest, [],
            controller is null ? null : Path.GetFullPath(controller), jobs);
        Dictionary<string, CompilerCacheProfile> cache = await CompilerCacheProfile.ResolveAsync(plan, ct);
        byte[] dispatch = EncodePlan(input, directory, plan, toolchains, cache);
        ct.ThrowIfCancellationRequested();
        _ = Directory.CreateDirectory(Namespace(directory));
        using StandaloneWorkflowEvidence evidence = new(directory, SqliteOpenMode.ReadWriteCreate, null);
        evidence.Initialize(input with { Plan = dispatch });
        Core.Persistence.DurableByteWriter.SyncDeploymentDirectory(Namespace(directory));
        Core.Persistence.DurableByteWriter.SyncDeploymentDirectory(directory);
    }

    private void Initialize(Input input)
    {
        using SqliteTransaction transaction = database.BeginTransaction();
        using SqliteCommand sql = database.CreateCommand();
        sql.Transaction = transaction;
        sql.CommandText = """
            CREATE TABLE admission(id INTEGER PRIMARY KEY CHECK(id=1), operation TEXT NOT NULL, source TEXT NOT NULL,
                source_sha TEXT NOT NULL, manifest BLOB NOT NULL, manifest_sha TEXT NOT NULL, plan BLOB NOT NULL,
                plan_sha TEXT NOT NULL, controller TEXT, jobs INTEGER NOT NULL CHECK(jobs>0)) STRICT;
            CREATE TABLE checkpoint(id INTEGER PRIMARY KEY CHECK(id=1), frame BLOB NOT NULL, sha TEXT NOT NULL) STRICT;
            INSERT INTO admission VALUES(1,$operation,$source,$sha,$manifest,$manifestSha,$plan,$planSha,$controller,$jobs);
            PRAGMA application_id=1129142099;
            PRAGMA user_version=1;
            """;
        if (incremental)
        {
            sql.CommandText += IncrementalCheckpointRows.Schema + "PRAGMA user_version=2;";
        }
        _ = sql.Parameters.AddWithValue("$operation", input.Operation);
        _ = sql.Parameters.AddWithValue("$source", input.Source);
        _ = sql.Parameters.AddWithValue("$sha", input.SourceSha);
        _ = sql.Parameters.AddWithValue("$manifest", input.Manifest);
        _ = sql.Parameters.AddWithValue("$manifestSha", Hex(input.Manifest));
        _ = sql.Parameters.AddWithValue("$plan", input.Plan);
        _ = sql.Parameters.AddWithValue("$planSha", Hex(input.Plan));
        _ = sql.Parameters.AddWithValue("$controller", (object?)input.Controller ?? DBNull.Value);
        _ = sql.Parameters.AddWithValue("$jobs", input.Jobs);
        _ = sql.ExecuteNonQuery();
        transaction.Commit();
    }

    internal Input ReadInput()
    {
        using SqliteCommand sql = database.CreateCommand();
        sql.CommandText = """
            SELECT operation,source,source_sha,manifest,manifest_sha,plan,plan_sha,controller,jobs
            FROM admission WHERE id=1 AND length(manifest) BETWEEN 16 AND 16777224 AND length(plan) BETWEEN 16 AND 16777224;
            """;
        using SqliteDataReader row = sql.ExecuteReader();
        if (!row.Read())
        {
            throw new InvalidDataException("Missing standalone workflow admission.");
        }

        byte[] manifest = ReadVerified(row, 3);
        byte[] plan = ReadVerified(row, 5);
        return new(row.GetString(0), row.GetString(1), row.GetString(2), manifest, plan,
            row.IsDBNull(7) ? null : row.GetString(7), row.GetInt32(8));
    }

    internal WorkflowReportSnapshot ReadCheckpoint(Input input)
    {
        if (incremental)
        {
            using SqliteTransaction transaction = database.BeginTransaction(deferred: true);
            NativeExecutionCheckpoint state = IncrementalCheckpointRows.Read(database, transaction, input.Operation);
            ValidateCheckpoint(input, state, Bind(input, state.Report, state.Generation));
            transaction.Commit();
            return new(1, directory, Hex(NativeExecutionReportCodec.EncodeCheckpoint(state)), state.Report);
        }

        using SqliteCommand query = database.CreateCommand();
        query.CommandText = "SELECT frame,sha FROM checkpoint WHERE id=1 AND length(frame) BETWEEN 16 AND 16777224;";
        using SqliteDataReader row = query.ExecuteReader();
        if (!row.Read())
        {
            throw new InvalidDataException("Missing standalone workflow checkpoint.");
        }
        NativeExecutionCheckpoint decoded = NativeExecutionReportCodec.DecodeCheckpoint(ReadVerified(row, 0));
        ValidateCheckpoint(input, decoded, Bind(input, decoded.Report, decoded.Generation));
        return new(1, directory, row.GetString(1), decoded.Report);
    }

    private static void ValidateCheckpoint(Input input, NativeExecutionCheckpoint state, NativeExecutionCheckpoint identity)
    {
        if (state != (identity with { Generation = state.Generation, Report = state.Report }) || state.Report.ManifestHash != input.SourceSha ||
            !WorkflowPlanner.PathComparer.Equals(state.Report.Workflow, input.Source))
        {
            throw new InvalidDataException("Standalone workflow checkpoint differs from admission.");
        }
    }

    internal WorkflowCheckpointPersistence Persistence(Input input)
    {
        // The admitted input/plan are owned by this invocation and immutable.
        // Do not rehash either multi-megabyte frame on each node transition.
        NativeExecutionCheckpoint identity = Bind(input, new(), 0);
        return new(() => ReadCheckpoint(input).Report, report => Save(input, report, identity, null), WriteProjection: true,
            SaveDirty: incremental ? (report, dirty) => Save(input, report, identity, dirty) : null,
            WriteProjectionAtBoundariesOnly: incremental);
    }

    internal void Save(Input input, WorkflowReport report) => Save(input, report, Bind(input, new(), 0), null);

    private void Save(Input input, WorkflowReport report, NativeExecutionCheckpoint identity, IEnumerable<int>? dirty)
    {
        using SqliteTransaction transaction = database.BeginTransaction();
        if (incremental)
        {
            IncrementalCheckpointRows.Head? previous = IncrementalCheckpointRows.ReadHead(database, transaction, input.Operation);
            if (previous is not null)
            {
                ValidateCheckpoint(input, previous.Header, identity);
                if (dirty is null)
                {
                    _ = IncrementalCheckpointRows.Read(database, transaction, input.Operation);
                }
            }

            NativeExecutionCheckpoint state = identity with { Report = report, Generation = checked((previous?.Header.Generation ?? 0) + 1) };
            ValidateCheckpoint(input, state, identity);
            IncrementalCheckpointRows.Write(database, transaction, input.Operation, state, previous, dirty);
            Commit(transaction, report, dirty);
            return;
        }

        using SqliteCommand write = database.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = "SELECT frame,sha FROM checkpoint WHERE id=1 AND length(frame) BETWEEN 16 AND 16777224;";
        long generation;
        using (SqliteDataReader row = write.ExecuteReader())
        {
            generation = row.Read() ? checked(NativeExecutionReportCodec.DecodeCheckpoint(ReadVerified(row, 0)).Generation + 1) : 1;
        }

        byte[] bytes = NativeExecutionReportCodec.EncodeCheckpoint(identity with { Report = report, Generation = generation });
        if (bytes.Length > Limit)
        {
            throw new InvalidDataException("Standalone workflow checkpoint exceeds the size limit.");
        }
        write.CommandText = "INSERT INTO checkpoint VALUES(1,$frame,$sha) ON CONFLICT(id) DO UPDATE SET frame=excluded.frame, sha=excluded.sha;";
        _ = write.Parameters.AddWithValue("$frame", bytes);
        _ = write.Parameters.AddWithValue("$sha", Hex(bytes));
        _ = write.ExecuteNonQuery();
        Commit(transaction, report, dirty: null);
    }

    private static void Commit(SqliteTransaction transaction, WorkflowReport report, IEnumerable<int>? dirty)
    {
        IEnumerable<NodeResult> candidates = dirty is null ? report.Nodes : dirty.Select(i => report.Nodes[i]);
        string? faultNode = candidates.FirstOrDefault(n => n.Status == "running")?.Id
                            ?? report.Reconciliations.LastOrDefault()?.NodeId;
        RecoveryFaults.HitAsync("native-checkpoint-before-commit", faultNode, CancellationToken.None)
            .GetAwaiter().GetResult();
        transaction.Commit();
        RecoveryFaults.HitAsync("native-checkpoint-after-commit", faultNode, CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    internal async Task VerifyPlanAsync(Input input, WorkflowPlan plan,
        IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains, CancellationToken ct)
    {
        Dictionary<string, CompilerCacheProfile> cache = await CompilerCacheProfile.ResolveAsync(plan, ct);
        if (!input.Plan.AsSpan().SequenceEqual(EncodePlan(input, directory, plan, toolchains, cache)))
        {
            throw new InvalidDataException("Standalone workflow dispatch plan changed.");
        }
    }

    private static byte[] EncodePlan(Input input, string directory, WorkflowPlan plan,
        IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains, IReadOnlyDictionary<string, CompilerCacheProfile> cache) =>
        WorkflowDispatchBinding.Encode(input.Operation, input.Operation, RequestDigest(input), DocumentId(input),
            Hex(input.Manifest), CapnpWire.HashCanonical(CapnpWire.Unframe(input.Manifest)), input.Source,
            directory, input.Jobs, plan, toolchains, cache, null, documentPlan: true);

    private NativeExecutionCheckpoint Bind(Input input, WorkflowReport report, long generation) =>
        new(input.Operation, input.Operation, RequestDigest(input), DocumentId(input), Hex(input.Plan),
            WorkflowDispatchBinding.Identity(input.Plan, documentPlan: true), directory, generation, 0, report);

    private static string RequestDigest(Input input) => Hex(Encoding.UTF8.GetBytes(
        $"cmwf-standalone-workflow-v1\n{input.Operation}\n{input.SourceSha}"));

    private static string DocumentId(Input input) => Hex(input.Manifest);

    internal static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] ReadVerified(SqliteDataReader row, int column)
    {
        byte[] bytes = (byte[])row.GetValue(column);
        return string.Equals(Hex(bytes), row.GetString(column + 1), StringComparison.Ordinal)
            ? bytes : throw new InvalidDataException("Standalone workflow evidence digest changed.");
    }

    public void Dispose() => database.Dispose();
}
