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
                query.CommandText = "SELECT count(*) FROM pragma_application_id, pragma_user_version WHERE application_id=$application AND user_version=1;";
                _ = query.Parameters.AddWithValue("$application", ApplicationId);
                if (query.ExecuteScalar() is not 1L)
                {
                    throw new InvalidDataException("Unrecognized standalone workflow evidence.");
                }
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
        CMakeWorkflow.Core.Persistence.DurableByteWriter.SyncDeploymentDirectory(Namespace(directory));
        CMakeWorkflow.Core.Persistence.DurableByteWriter.SyncDeploymentDirectory(directory);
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
        using SqliteCommand query = database.CreateCommand();
        query.CommandText = "SELECT frame,sha FROM checkpoint WHERE id=1 AND length(frame) BETWEEN 16 AND 16777224;";
        using SqliteDataReader row = query.ExecuteReader();
        if (!row.Read())
        {
            throw new InvalidDataException("Missing standalone workflow checkpoint.");
        }
        NativeExecutionCheckpoint decoded = NativeExecutionReportCodec.DecodeCheckpoint(ReadVerified(row, 0));
        return decoded != Bind(input, decoded.Report, decoded.Generation) ||
            decoded.Report.ManifestHash != input.SourceSha || !WorkflowPlanner.PathComparer.Equals(decoded.Report.Workflow, input.Source)
            ? throw new InvalidDataException("Standalone workflow checkpoint differs from admission.")
            : new(1, directory, row.GetString(1), decoded.Report);
    }

    internal WorkflowCheckpointPersistence Persistence(Input input) =>
        new(() => ReadCheckpoint(input).Report, report => Save(input, report), WriteProjection: true);

    internal void Save(Input input, WorkflowReport report)
    {
        using SqliteTransaction transaction = database.BeginTransaction();
        using SqliteCommand write = database.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = "SELECT frame,sha FROM checkpoint WHERE id=1 AND length(frame) BETWEEN 16 AND 16777224;";
        long generation;
        using (SqliteDataReader row = write.ExecuteReader())
        {
            generation = row.Read() ? checked(NativeExecutionReportCodec.DecodeCheckpoint(ReadVerified(row, 0)).Generation + 1) : 1;
        }

        byte[] bytes = NativeExecutionReportCodec.EncodeCheckpoint(Bind(input, report, generation));
        if (bytes.Length > Limit)
        {
            throw new InvalidDataException("Standalone workflow checkpoint exceeds the size limit.");
        }
        write.CommandText = "INSERT INTO checkpoint VALUES(1,$frame,$sha) ON CONFLICT(id) DO UPDATE SET frame=excluded.frame, sha=excluded.sha;";
        _ = write.Parameters.AddWithValue("$frame", bytes);
        _ = write.Parameters.AddWithValue("$sha", Hex(bytes));
        _ = write.ExecuteNonQuery();
        string? faultNode = report.Nodes.FirstOrDefault(n => n.Status == "running")?.Id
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
