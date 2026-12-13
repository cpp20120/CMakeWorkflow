using System.Runtime.CompilerServices;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Core.Persistence;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.History.Models;
using CMakeWorkflow.CMake.Reporting;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.History.Storage;

public sealed class HistoryStore : IDisposable
{
    private const int CurrentIndexerVersion = 13;
    private const int CurrentSchemaVersion = 8;
    private const int HistoricalReadSchemaVersion = 7;

    public static string DefaultDatabasePath =>
        Environment.GetEnvironmentVariable("CMAKEWORKFLOW_HISTORY_DB") is { Length: > 0 } value
            ? Path.GetFullPath(value)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CMakeWorkflow", "history.sqlite");

    private readonly SqliteConnection db;
    private readonly FileStream? deployment;

    public HistoryStore(string path, bool readOnly = false)
    {
        SQLitePCL.Batteries.Init();
        path = Path.GetFullPath(path);
        if (!readOnly)
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }

        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        try
        {
            deployment = readOnly ? null : DeploymentStorageLease.Open(path);
            db.Open();
            using (SqliteCommand foreignKeys = db.CreateCommand())
            {
                foreignKeys.CommandText = "PRAGMA foreign_keys=ON";
                _ = foreignKeys.ExecuteNonQuery();
            }

            using SqliteTransaction? migration = readOnly ? null : db.BeginTransaction();
            using SqliteCommand version = db.CreateCommand();
            version.Transaction = migration;
            version.CommandText = "PRAGMA user_version";
            int current = Convert.ToInt32(version.ExecuteScalar(), CultureInfo.CurrentCulture);
            if (readOnly)
            {
                if (current is not (HistoricalReadSchemaVersion or CurrentSchemaVersion))
                {
                    throw new InvalidDataException(
                        $"History schema {current} requires an explicit CLI migration; read-only API supports schema {CurrentSchemaVersion}.");
                }

                return;
            }

            if (current > CurrentSchemaVersion)
            {
                throw new InvalidDataException(
                    $"History database schema {current} is newer than supported version {CurrentSchemaVersion}.");
            }

            if (current == 0)
            {
                Migrate0To1(migration!);
                current = 1;
            }

            if (current == 1)
            {
                Migrate1To2(migration!);
                current = 2;
            }

            if (current == 2)
            {
                Migrate2To3(migration!);
                current = 3;
            }

            if (current == 3)
            {
                Migrate3To4(migration!);
                current = 4;
            }

            if (current == 4)
            {
                Migrate4To5(migration!);
                current = 5;
            }

            if (current == 5)
            {
                Execute(static command => command.CommandText =
                    "ALTER TABLE measurements ADD COLUMN direction TEXT; PRAGMA user_version=6;", migration);
                current = 6;
            }

            if (current == 6)
            {
                Execute(static command => command.CommandText =
                    "ALTER TABLE measurements ADD COLUMN benchmark_trial TEXT; PRAGMA user_version=7;", migration);
                current = 7;
            }

            if (current == 7)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE workflow_native_sources (
                                                                    run_id TEXT PRIMARY KEY REFERENCES runs(id) ON DELETE CASCADE,
                                                                    operation_id TEXT NOT NULL CHECK(length(operation_id)=32),
                                                                    document_id TEXT NOT NULL CHECK(length(document_id)=64),
                                                                    blob_id TEXT NOT NULL CHECK(length(blob_id)=64),
                                                                    evidence_schema INTEGER NOT NULL CHECK(evidence_schema=1)
                                                                ) STRICT, WITHOUT ROWID;
                                                                PRAGMA user_version=8;
                                                                """, migration);
            }

            migration!.Commit();
        }
        catch
        {
            db.Dispose();
            deployment?.Dispose();
            throw;
        }
    }

    private void Migrate0To1(SqliteTransaction tx)
    {
        Execute(static command => command.CommandText = """
                                                        CREATE TABLE IF NOT EXISTS runs (
                                                          id TEXT PRIMARY KEY, directory TEXT NOT NULL UNIQUE, format TEXT NOT NULL,
                                                          workflow TEXT, manifest_hash TEXT, started_at TEXT, finished_at TEXT,
                                                          status TEXT NOT NULL, revision TEXT, source_hash TEXT NOT NULL);
                                                        CREATE TABLE IF NOT EXISTS nodes (
                                                          run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
                                                          id TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL,
                                                          duration_seconds REAL, dependencies TEXT, build_directory TEXT,
                                                          configuration TEXT, target TEXT, PRIMARY KEY(run_id,id));
                                                        CREATE TABLE IF NOT EXISTS measurements (
                                                          run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
                                                          node_id TEXT, metric TEXT NOT NULL, unit TEXT NOT NULL, value REAL NOT NULL,
                                                          variant TEXT, scenario TEXT, source TEXT NOT NULL, method TEXT NOT NULL,
                                                          sample_index INTEGER NOT NULL, workload TEXT, environment TEXT);
                                                        CREATE TABLE IF NOT EXISTS artifacts (
                                                          run_id TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
                                                          node_id TEXT, type TEXT NOT NULL, path TEXT NOT NULL, sha256 TEXT, metadata TEXT);
                                                        CREATE INDEX IF NOT EXISTS runs_status_time ON runs(status,started_at);
                                                        CREATE INDEX IF NOT EXISTS measurements_metric ON measurements(metric,variant,scenario);
                                                        """, tx);
        Execute(static command => command.CommandText = "PRAGMA user_version=1", tx);
    }

    private void Migrate1To2(SqliteTransaction tx)
    {
        Execute(
            static command => command.CommandText =
                "ALTER TABLE runs ADD COLUMN indexer_version INTEGER NOT NULL DEFAULT 0", tx);
        Execute(static command => command.CommandText = "PRAGMA user_version=2", tx);
    }

    private void Migrate2To3(SqliteTransaction tx)
    {
        Execute(static command => command.CommandText = "ALTER TABLE runs ADD COLUMN host_id TEXT", tx);
        Execute(static command => command.CommandText = "ALTER TABLE runs ADD COLUMN environment_fingerprint TEXT", tx);
        Execute(static command => command.CommandText = "ALTER TABLE runs ADD COLUMN environment_json TEXT", tx);
        Execute(static command => command.CommandText = "PRAGMA user_version=3", tx);
    }

    private void Migrate3To4(SqliteTransaction tx)
    {
        Execute(static command => command.CommandText = "ALTER TABLE runs ADD COLUMN build_environment_json TEXT", tx);
        Execute(static command => command.CommandText = "PRAGMA user_version=4", tx);
    }

    private void Migrate4To5(SqliteTransaction tx)
    {
        Execute(static command => command.CommandText = "ALTER TABLE runs ADD COLUMN source_snapshot_id TEXT", tx);
        Execute(static command => command.CommandText = "PRAGMA user_version=5", tx);
    }

    private void Execute(Action<SqliteCommand> configure, SqliteTransaction? tx = null, params object?[] args)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.Transaction = tx;

        // SQL text is assigned from static call-site lambdas containing only literal statements.
        // Runtime values remain bound through SQLite parameters.
        configure(cmd);

        for (int i = 0; i < args.Length; i++)
        {
            _ = cmd.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
        }

        _ = cmd.ExecuteNonQuery();
    }

    private static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static double? D(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

    /// <summary>Reads a batch of reports and commits the parsed runs in one transaction.</summary>
    /// <remarks>Cancellation is observed through parsing and before the SQLite transaction begins.</remarks>
    public async Task<string> ImportAsync(string directory, bool recursive,
        Action<HistoryImportResult>? onComplete = null,
        Action<string>? pathGuard = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        directory = Path.GetFullPath(directory);
        bool nativeMarker = Path.GetFileName(directory) == HistoricalNumericalStore.CatalogMarkerName &&
                            Path.GetFileName(Path.GetDirectoryName(directory)) ==
                            HistoricalNumericalStore.NamespaceName;
        if (nativeMarker)
        {
            pathGuard?.Invoke(directory);
            if (!File.Exists(directory))
            {
                throw new InvalidDataException("Native historical completion catalog is missing.");
            }

            directory = Path.GetDirectoryName(Path.GetDirectoryName(directory))!;
            if (!HistoricalNumericalStore.IsNativeRun(directory, pathGuard))
            {
                throw new InvalidDataException("The selected catalog is not authoritative native historical evidence.");
            }

            recursive = false;
        }
        else if (File.Exists(directory))
        {
            string file = Path.GetFileName(directory);
            if (file is not ("run.json" or "report.json" or "campaign-completion.json" or "historical-completion.json")
                && !file.EndsWith(".results.json", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Unsupported history input file: {directory}");
            }

            directory = Path.GetDirectoryName(directory)!;
        }

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Result directory is missing: {directory}");
        }

        IAsyncEnumerable<string> dirs = CandidateDirectories(directory, recursive, pathGuard, ct);
        int skipped = 0;
        List<ParsedRun> parsedRuns = [];
        await foreach (string path in dirs)
        {
            ct.ThrowIfCancellationRequested();
            pathGuard?.Invoke(path);
            ParsedRun? parsed = await HistoryReports.ParseAsync(path, ct, pathGuard);
            if (parsed is null)
            {
                if (nativeMarker)
                {
                    throw new InvalidDataException("The native historical capture has no committed completion.");
                }

                skipped++;
                continue;
            }

            parsedRuns.Add(parsed);
        }

        ct.ThrowIfCancellationRequested();
        (int imported, int unchanged) = WriteRuns(parsedRuns);
        onComplete?.Invoke(new(1, imported, unchanged, skipped));
        return $"Imported {imported}; unchanged {unchanged}; skipped {skipped}.";
    }

    /// <summary>Indexes a verified workflow finalization through the ordinary history writer.</summary>
    public async Task<HistoryImportResult> ImportFinalizedWorkflowAsync(string directory, string reportSha256,
        Action<string> pathGuard, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pathGuard);
        ct.ThrowIfCancellationRequested();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        pathGuard(root);
        ParsedRun parsed =
            await HistoryReports.ParseWorkflowAsync(root, Path.Combine(root, "run.json"), reportSha256, pathGuard, ct)
            ?? throw new InvalidDataException("Finalized workflow is not importable.");
        ct.ThrowIfCancellationRequested();
        (int imported, int unchanged) = WriteRuns([parsed]);
        return new(1, imported, unchanged, 0) { RunIdentities = [new(parsed.Run.Id, parsed.Run.SourceHash)] };
    }

    /// <summary>Indexes a verified native workflow without using a JSON report projection.</summary>
    public Task<HistoryImportResult> ImportNativeWorkflowAsync(NativeExecutionReport report,
        NativeHistoryEvidence evidence,
        Action<string> pathGuard, CancellationToken ct) =>
        ImportNativeWorkflowAsync(report, evidence, pathGuard, requireNativeProfileAnalysis: false, ct);

    internal async Task<HistoryImportResult> ImportNativeWorkflowAsync(NativeExecutionReport report,
        NativeHistoryEvidence evidence,
        Action<string> pathGuard, bool requireNativeProfileAnalysis, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pathGuard);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(evidence);
        ParsedRun parsed =
            await HistoryReports.ParseNativeWorkflowAsync(report, evidence, pathGuard, requireNativeProfileAnalysis,
                ct);
        ct.ThrowIfCancellationRequested();
        (int imported, int unchanged) = WriteRuns([parsed]);
        return new(1, imported, unchanged, 0) { RunIdentities = [new(parsed.Run.Id, parsed.Run.SourceHash)] };
    }

    internal HistoryImportResult ImportVerifiedProcess(ParsedRun parsed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        (int imported, int unchanged) = WriteRuns([parsed]);
        return new(1, imported, unchanged, 0) { RunIdentities = [new(parsed.Run.Id, parsed.Run.SourceHash)] };
    }

    /// <summary>Checks the indexed source identity against the committed import receipt.</summary>
    public bool ContainsIndexedRun(string runId, string sourceHash)
    {
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM runs WHERE id=$id AND source_hash=$hash";
        _ = command.Parameters.AddWithValue("$id", runId);
        _ = command.Parameters.AddWithValue("$hash", sourceHash);
        return command.ExecuteScalar() is not null;
    }

    private (int Imported, int Unchanged) WriteRuns(IReadOnlyList<ParsedRun> parsedRuns)
    {
        int imported = 0;
        int unchanged = 0;
        using SqliteTransaction tx = db.BeginTransaction();
        List<ParsedRun> changed = [];
        foreach (ParsedRun parsed in parsedRuns)
        {
            NativeHistoryEvidence? storedEvidence = ReadNativeEvidence(parsed.Run.Id, tx);
            if (storedEvidence is not null && storedEvidence != parsed.NativeEvidence)
            {
                throw new InvalidDataException(
                    "An indexed native terminal document cannot be replaced by different evidence.");
            }

            (string? Hash, int IndexerVersion) = ExistingHash(parsed.Run.Id, tx);
            if (Hash == parsed.Run.SourceHash && IndexerVersion == CurrentIndexerVersion
                                              && storedEvidence == parsed.NativeEvidence &&
                                              !ProfileMetadataChanged(parsed, tx))
            {
                unchanged++;
            }
            else
            {
                changed.Add(parsed);
            }
        }

        foreach (ParsedRun parsed in changed)
        {
            Execute(
                static command => command.CommandText =
                    "DELETE FROM measurements WHERE run_id=$p0; DELETE FROM artifacts WHERE run_id=$p0; DELETE FROM nodes WHERE run_id=$p0; DELETE FROM runs WHERE id=$p0;",
                tx, parsed.Run.Id);
            HistoryRun r = parsed.Run;
            Execute(
                static command => command.CommandText =
                    "INSERT INTO runs (id,directory,format,workflow,manifest_hash,started_at,finished_at,status,revision,source_hash,indexer_version,host_id,environment_fingerprint,environment_json,build_environment_json,source_snapshot_id) VALUES ($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,$p13,$p14,$p15)",
                tx,
                r.Id, r.Directory, r.Format, r.Workflow, r.ManifestHash, r.StartedAt,
                r.FinishedAt, r.Status, r.Revision, r.SourceHash, CurrentIndexerVersion,
                r.HostId, r.EnvironmentFingerprint,
                r.Environment is null
                    ? null
                    : JsonSerializer.Serialize(r.Environment, HistoryJson.Default.HistoryHostEnvironment),
                r.BuildEnvironments is null
                    ? null
                    : JsonSerializer.Serialize(r.BuildEnvironments,
                        HistoryJson.Default.ListHistoryBuildEnvironment),
                r.SourceSnapshotId);
            if (parsed.NativeEvidence is { } native)
            {
                Execute(static command => command.CommandText = """
                                                                INSERT INTO workflow_native_sources(run_id,operation_id,document_id,blob_id,evidence_schema)
                                                                VALUES($p0,$p1,$p2,$p3,$p4);
                                                                """, tx, r.Id, native.OperationId, native.DocumentId,
                    native.BlobId, native.SchemaVersion);
            }

            foreach (HistoryNode n in parsed.Nodes)
            {
                Execute(
                    static command =>
                        command.CommandText = "INSERT INTO nodes VALUES ($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8)", tx,
                    n.RunId, n.Id, n.Kind, n.Status, n.DurationSeconds, n.Dependencies,
                    n.BuildDirectory, n.Configuration, n.Target);
            }

            foreach (HistoryMeasurement m in parsed.Measurements)
            {
                Execute(
                    static command => command.CommandText =
                        "INSERT INTO measurements VALUES ($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,$p13)",
                    tx,
                    m.RunId, m.NodeId, m.Metric, m.Unit, m.Value, m.Variant, m.Scenario,
                    m.Source, m.Method, m.SampleIndex, m.Workload, m.Environment, m.Direction,
                    m.BenchmarkTrial is { } trial
                        ? JsonSerializer.Serialize(trial, HistoryJson.Default.BenchmarkTrial)
                        : null);
            }

            foreach (HistoryArtifact? a in parsed.Artifacts.Distinct())
            {
                Execute(
                    static command => command.CommandText = "INSERT INTO artifacts VALUES ($p0,$p1,$p2,$p3,$p4,$p5)",
                    tx,
                    a.RunId, a.NodeId, a.Type, a.Path, a.Sha256, a.Metadata);
            }

            imported++;
        }

        tx.Commit();
        return (imported, unchanged);
    }

    internal IEnumerable<(string Id, string Directory, NativeHistoryEvidence? Evidence)> GraphRuns(bool native,
        CancellationToken ct)
    {
        using SqliteTransaction read = db.BeginTransaction(deferred: true);
        using SqliteCommand command = db.CreateCommand();
        command.Transaction = read;
        command.CommandText = "SELECT id,directory FROM runs ORDER BY id;";
        using SqliteDataReader rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            string id = rows.GetString(0);
            yield return (id, rows.GetString(1), native ? ReadNativeEvidence(id, read) : null);
        }
    }

    private NativeHistoryEvidence? ReadNativeEvidence(string run, SqliteTransaction tx)
    {
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText =
            "SELECT operation_id,document_id,blob_id,evidence_schema FROM workflow_native_sources WHERE run_id=$run;";
        _ = sql.Parameters.AddWithValue("$run", run);
        using SqliteDataReader row = sql.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt32(3)) : null;
    }

    /// <summary>Enumerates result roots while pruning beneath recognized reports and bulky artifact directories.</summary>
    /// <remarks>
    /// Traversal order is deterministic for child names. Once a directory has a supported report/capture, its
    /// children are not separate import candidates. This enumeration does not authorize paths, prevent link
    /// cycles or freeze files; the import caller supplies any path guard and handles parse failures before commit.
    /// </remarks>
    private static async IAsyncEnumerable<string> CandidateDirectories(string root, bool recursive,
        Action<string>? guard, [EnumeratorCancellation] CancellationToken ct)
    {
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string path = pending.Pop();
            ct.ThrowIfCancellationRequested();
            if (HistoricalSeriesStore.Exists(path))
            {
                HistoricalSeriesStore series = await HistoricalSeriesStore.OpenAsync(path, null, guard, ct);
                _ = await series.IsCompleteAsync(ct);
                if (recursive || path == root)
                {
                    for (int i = series.Admission.Seeds.Count - 1; i >= 0; i--)
                    {
                        string child = series.ChildRoot(i);
                        if (Directory.Exists(child))
                        {
                            _ = await series.VerifyChildAsync(i, null, ct);
                            pending.Push(child);
                        }
                    }
                }

                continue;
            }

            yield return path;
            if (!recursive || StandaloneWorkflowEvidence.Exists(path) || File.Exists(Path.Combine(path, "run.json"))
                || HistoryReports.CampaignEvidenceRoot(path) is not null
                || File.Exists(Path.Combine(path, "campaign-completion.json"))
                || File.Exists(Path.Combine(path, "report.json"))
                || HistoricalNumericalStore.IsHistoricalCandidate(path)
                || Directory.GetFiles(path, "*.results.json", SearchOption.TopDirectoryOnly).Length > 0)
            {
                continue;
            }

            foreach (string? child in Directory.EnumerateDirectories(path)
                         .Where(x => Path.GetFileName(x) is not ("corpus" or "traces" or "raw" or "artifacts"))
                         .OrderByDescending(x => x, StringComparer.Ordinal))
            {
                pending.Push(child);
            }
        }
    }

    /// <summary>Detects supplemental artifacts and replacements of historical campaign projections.</summary>
    private bool ProfileMetadataChanged(ParsedRun run, SqliteTransaction tx)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT count(*) FROM artifacts WHERE run_id=$p0";
        _ = cmd.Parameters.AddWithValue("$p0", run.Run.Id);
        if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.CurrentCulture) != run.Artifacts.Distinct().Count())
        {
            return true;
        }

        cmd.CommandText =
            "SELECT count(*) FROM artifacts WHERE run_id=$p0 AND type=$type AND path=$path AND sha256=$sha;";
        SqliteParameter type = cmd.Parameters.AddWithValue("$type", "");
        SqliteParameter path = cmd.Parameters.AddWithValue("$path", "");
        SqliteParameter sha = cmd.Parameters.AddWithValue("$sha", "");
        foreach (HistoryArtifact artifact in run.Artifacts.Where(item =>
                     item.Type is "campaign-completion" or "fuzz-result" or "historical-schedule" or "mutation-result"
                         or "mutation-definition"
                         or "queue-mutation-result" or "queue-mutation-definition" or "weak-memory-result"
                         or "weak-memory-definition"))
        {
            type.Value = artifact.Type;
            path.Value = artifact.Path;
            sha.Value = artifact.Sha256;
            if (cmd.ExecuteScalar() is not 1L)
            {
                return true;
            }
        }

        return false;
    }

    private (string? Hash, int IndexerVersion) ExistingHash(string id, SqliteTransaction tx)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT source_hash,indexer_version FROM runs WHERE id=$p0";
        _ = cmd.Parameters.AddWithValue("$p0", id);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetInt32(1)) : (null, 0);
    }

    private static HistoryRun Run(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), S(r, 3), S(r, 4),
        S(r, 5), S(r, 6), r.GetString(7), S(r, 8), r.GetString(9),
        Directory.Exists(r.GetString(1)), S(r, 10), S(r, 11), S(r, 12) is { } json
            ? JsonSerializer.Deserialize(json, HistoryJson.Default.HistoryHostEnvironment)
            : null,
        S(r, 13) is { } builds
            ? JsonSerializer.Deserialize(builds,
                HistoryJson.Default.ListHistoryBuildEnvironment)
            : null)
    {
        SourceSnapshotId = S(r, 14)
    };

    [SuppressMessage("Design", "CA1002",
        Justification =
            "Materializes SQLite rows into an owned List for History result DTOs and Host response construction; the reader is disposed before the list escapes.")]
    public List<HistoryRun> Runs(int limit, string? status, string? since, string? until,
        string? workflow, string? variant, Func<string, bool>? includeDirectory = null,
        CancellationToken ct = default) =>
        Runs(limit, status, since, until, workflow, variant, null, null, includeDirectory, ct);

    internal List<HistoryRun> Runs(int limit, string? status, string? since, string? until,
        string? workflow, string? variant, string? metric, string? scenario, Func<string, bool>? includeDirectory,
        CancellationToken ct)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = """
                          SELECT id,directory,format,workflow,manifest_hash,started_at,finished_at,status,revision,source_hash,host_id,environment_fingerprint,environment_json,build_environment_json,source_snapshot_id
                          FROM runs WHERE ($p0 IS NULL OR status=$p0)
                            AND ($p1 IS NULL OR started_at >= $p1)
                            AND ($p2 IS NULL OR started_at <= $p2)
                            AND ($p3 IS NULL OR workflow LIKE '%' || $p3 || '%')
                            AND (($p4 IS NULL AND $p6 IS NULL AND $p7 IS NULL) OR EXISTS(
                              SELECT 1 FROM measurements m WHERE m.run_id=runs.id
                              AND ($p4 IS NULL OR m.variant=$p4)
                              AND ($p6 IS NULL OR m.metric=$p6)
                              AND ($p7 IS NULL OR m.scenario=$p7)))
                          ORDER BY started_at DESC, id LIMIT $p5
                          """;
        object?[] values =
        [
            status, since, until, workflow, variant, includeDirectory is null ? limit : int.MaxValue, metric, scenario
        ];
        for (int i = 0; i < values.Length; i++)
        {
            _ = cmd.Parameters.AddWithValue("$p" + i, values[i] ?? DBNull.Value);
        }

        using SqliteDataReader reader = cmd.ExecuteReader();
        List<HistoryRun> result = [];
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (includeDirectory is not null && !includeDirectory(reader.GetString(1)))
            {
                continue;
            }

            result.Add(Run(reader));
            if (result.Count >= limit)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>Stable keyset traversal of imported runs, without modifying the history database.</summary>
    /// <remarks>New imports are excluded by the first page's rowid watermark. Deletions or
    /// updates to existing run rows are not snapshot-isolated across requests.</remarks>
    public HistoryRunPage RunsPage(string databaseIdentity, int limit, string? status,
        string? since, string? until, string? workflow, string? variant, string? cursor,
        Func<string, bool>? includeDirectory = null, CancellationToken ct = default)
    {
        if (limit is < 1 or > 200 || string.IsNullOrWhiteSpace(databaseIdentity) ||
            cursor is { Length: < 1 or > 2048 })
        {
            throw new ArgumentException("Invalid history page request.");
        }

        ct.ThrowIfCancellationRequested();
        string binding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\0",
            databaseIdentity, status ?? "", since ?? "", until ?? "", workflow ?? "", variant ?? ""))));
        long watermark;
        string? lastStarted = null;
        string? lastId = null;
        if (cursor is not null)
        {
            try
            {
                if (cursor.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                {
                    throw new FormatException();
                }

                string input = cursor.Replace('-', '+').Replace('_', '/');
                byte[] encoded = Convert.FromBase64String(input + new string('=', (4 - (input.Length % 4)) % 4));
                string[] fields = Encoding.UTF8.GetString(encoded).Split('\n');
                if (fields.Length != 5 || fields[0] != "v1" || fields[1] != binding ||
                    !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out watermark) ||
                    watermark <= 0 || fields[4].Length is < 1 or > 256)
                {
                    throw new FormatException();
                }

                lastStarted = fields[3] == "-"
                    ? null
                    : Encoding.UTF8.GetString(
                        Convert.FromBase64String(fields[3] + new string('=', (4 - (fields[3].Length % 4)) % 4)));
                lastId = fields[4];
            }
            catch (Exception error) when (error is FormatException or ArgumentException or DecoderFallbackException)
            {
                throw new ArgumentException("Invalid or mismatched history page cursor.", nameof(cursor), error);
            }
        }
        else
        {
            using SqliteCommand max = db.CreateCommand();
            max.CommandText = "SELECT COALESCE(MAX(rowid),0) FROM runs;";
            watermark = (long)max.ExecuteScalar()!;
        }

        if (watermark == 0)
        {
            return new(1, [], null);
        }

        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = """
                          SELECT id,directory,format,workflow,manifest_hash,started_at,finished_at,status,revision,source_hash,host_id,environment_fingerprint,environment_json,build_environment_json,source_snapshot_id
                          FROM runs
                          WHERE rowid <= $watermark
                            AND ($status IS NULL OR status = $status)
                            AND ($since IS NULL OR started_at >= $since)
                            AND ($until IS NULL OR started_at <= $until)
                            AND ($workflow IS NULL OR workflow LIKE '%' || $workflow || '%')
                            AND ($variant IS NULL OR EXISTS (SELECT 1 FROM measurements m WHERE m.run_id = runs.id AND m.variant = $variant))
                            AND ($lastId IS NULL OR
                                 ($lastStarted IS NULL AND started_at IS NULL AND id > $lastId) OR
                                 ($lastStarted IS NOT NULL AND
                                  (started_at < $lastStarted OR started_at IS NULL OR
                                   (started_at = $lastStarted AND id > $lastId))))
                          ORDER BY started_at DESC, id ASC;
                          """;
        _ = cmd.Parameters.AddWithValue("$watermark", watermark);
        _ = cmd.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$since", (object?)since ?? DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$until", (object?)until ?? DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$workflow", (object?)workflow ?? DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$variant", (object?)variant ?? DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$lastId", (object?)lastId ?? DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$lastStarted", (object?)lastStarted ?? DBNull.Value);

        List<HistoryRun> items = new(limit);
        string? continuationId = null;
        string? continuationStart = null;
        bool hasMore = false;
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (includeDirectory is not null && !includeDirectory(reader.GetString(1)))
                {
                    continue;
                }

                if (items.Count == limit)
                {
                    hasMore = true;
                    break;
                }

                items.Add(Run(reader));
                continuationId = reader.GetString(0);
                continuationStart = reader.IsDBNull(5) ? null : reader.GetString(5);
            }
        }

        if (!hasMore)
        {
            return new(1, items, null);
        }

        string startedToken = continuationStart is null
            ? "-"
            : Convert.ToBase64String(
                Encoding.UTF8.GetBytes(continuationStart)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string value = string.Join("\n", "v1", binding,
            watermark.ToString(CultureInfo.InvariantCulture), startedToken, continuationId);
        string next = Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_');
        return new(1, items, next);
    }

    public HistoryDetail Show(string id, Action<string>? validateDirectory = null,
        int maxMeasurements = int.MaxValue, Func<string, bool>? artifactAllowed = null, CancellationToken ct = default)
    {
        HistoryRun run = GetRun(id, validateDirectory);
        return new(run, Nodes(id), Metrics(id, null, null, null, maxRows: maxMeasurements, ct: ct),
            Artifacts(id, artifactAllowed));
    }

    /// <summary>Reads a run's identity and metadata without materializing its measurements.</summary>
    public HistoryRun GetRun(string id, Action<string>? validateDirectory = null)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText =
            "SELECT id,directory,format,workflow,manifest_hash,started_at,finished_at,status,revision,source_hash,host_id,environment_fingerprint,environment_json,build_environment_json,source_snapshot_id FROM runs WHERE id=$p0";
        _ = cmd.Parameters.AddWithValue("$p0", id);
        using SqliteDataReader r = cmd.ExecuteReader();
        if (!r.Read())
        {
            throw new KeyNotFoundException($"Unknown run ID: {id}");
        }

        validateDirectory?.Invoke(r.GetString(1));
        return Run(r);
    }

    private List<HistoryNode> Nodes(string id)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText =
            "SELECT run_id,id,kind,status,duration_seconds,dependencies,build_directory,configuration,target FROM nodes WHERE run_id=$p0 ORDER BY id";
        _ = cmd.Parameters.AddWithValue("$p0", id);
        using SqliteDataReader r = cmd.ExecuteReader();
        List<HistoryNode> list = [];
        while (r.Read())
        {
            list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2),
                r.GetString(3), D(r, 4), S(r, 5), S(r, 6), S(r, 7), S(r, 8)));
        }

        return list;
    }

    [SuppressMessage("Design", "CA1002",
        Justification =
            "Materializes SQLite rows into an owned List for History result DTOs and Host response construction; the reader is disposed before the list escapes.")]
    public List<HistoryMeasurement> Metrics(string? run, string? metric, string? variant, string? scenario,
        Func<string, bool>? includeDirectory = null, int maxRows = int.MaxValue, CancellationToken ct = default) =>
        Metrics(run, metric, variant, scenario, null, includeDirectory, maxRows, ct);

    [SuppressMessage("Design", "CA1002",
        Justification =
            "The History query owns its materialized row list, which is the existing Host RPC payload type.")]
    public List<HistoryMeasurement> Metrics(string? run, string? metric, string? variant, string? scenario,
        string? environment, Func<string, bool>? includeDirectory, int maxRows, CancellationToken ct)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = """
                          SELECT run_id,node_id,metric,unit,value,variant,scenario,source,method,sample_index,workload,environment,direction,benchmark_trial,
                            (SELECT directory FROM runs WHERE id=measurements.run_id)
                          FROM measurements WHERE ($p0 IS NULL OR run_id=$p0) AND ($p1 IS NULL OR metric=$p1)
                            AND ($p2 IS NULL OR variant=$p2) AND ($p3 IS NULL OR scenario=$p3) AND ($p4 IS NULL OR environment=$p4)
                          ORDER BY metric,unit,method,variant,scenario,run_id,sample_index,node_id
                          """;
        object?[] values = [run, metric, variant, scenario, environment];
        for (int i = 0; i < values.Length; i++)
        {
            _ = cmd.Parameters.AddWithValue("$p" + i, values[i] ?? DBNull.Value);
        }

        using SqliteDataReader r = cmd.ExecuteReader();
        List<HistoryMeasurement> list = [];
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (includeDirectory is not null && !includeDirectory(r.GetString(14)))
            {
                continue;
            }

            if (list.Count >= maxRows)
            {
                throw new InvalidDataException($"Measurement limit {maxRows} exceeded; narrow the query.");
            }

            list.Add(new(r.GetString(0), S(r, 1), r.GetString(2), r.GetString(3),
                r.GetDouble(4), S(r, 5), S(r, 6), r.GetString(7), r.GetString(8), r.GetInt32(9),
                S(r, 10), S(r, 11))
            {
                Direction = S(r, 12),
                BenchmarkTrial = S(r, 13) is { } trial
                    ? JsonSerializer.Deserialize(trial, HistoryJson.Default.BenchmarkTrial)
                    : null
            });
        }

        return list;
    }

    private List<HistoryArtifact> Artifacts(string id, Func<string, bool>? allowed = null)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText =
            "SELECT run_id,node_id,type,path,sha256,metadata FROM artifacts WHERE run_id=$p0 ORDER BY type,path";
        _ = cmd.Parameters.AddWithValue("$p0", id);
        using SqliteDataReader r = cmd.ExecuteReader();
        List<HistoryArtifact> list = [];
        while (r.Read())
        {
            list.Add(new(r.GetString(0), S(r, 1), r.GetString(2), r.GetString(3),
                S(r, 4), S(r, 5),
                (allowed is null || allowed(r.GetString(3))) &&
                (File.Exists(r.GetString(3)) || Directory.Exists(r.GetString(3)))));
        }

        return list;
    }

    public void Dispose()
    {
        try
        {
            db.Dispose();
        }
        finally
        {
            deployment?.Dispose();
        }
    }
}