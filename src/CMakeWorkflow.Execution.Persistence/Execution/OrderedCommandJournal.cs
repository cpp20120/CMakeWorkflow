using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.CMake.Execution;

// Request-owned ordered execution, not Host admission and not another scheduler.
// Only the owner may dispatch. The SQLite intent must commit before an external
// effect; an incomplete entry is never permission to launch it again.
internal sealed partial class OrderedCommandJournal(
    string directory,
    bool historicalAuthority = false,
    string? journalPath = null)
{
    internal const string NamespaceName = "commands.native";
    private const int ApplicationId = 0x434D574A;
    private readonly string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    internal sealed record Intent(
        string Label,
        string StartedUtc,
        string[] Argv,
        string WorkingDirectory,
        int? TimeoutSeconds,
        string? DeclaredOutput,
        string EnvironmentSha256,
        bool CaptureLogs,
        string? ExecutableSha256 = null);

    internal sealed record Outcome(
        int? ReturnCode,
        bool? TimedOut,
        double ElapsedSeconds,
        string? StdoutSha256 = null,
        string? StderrSha256 = null,
        string? OutputSha256 = null,
        string? ObservedOutput = null,
        ProcessResourceUsage? Resources = null);

    internal sealed record Entry(Intent Intent, Outcome? Outcome)
    {
        internal CampaignRecoveryState RecoveryState => Outcome is { ReturnCode: not null } or { TimedOut: true }
            ? CampaignRecoveryState.CommittedOutcome
            : CampaignRecoveryState.UnknownExternalOutcome;

        internal JsonObject Project()
        {
            JsonObject result = new()
            {
                ["nativeJournalVersion"] = 1,
                ["label"] = Intent.Label,
                ["started_utc"] = Intent.StartedUtc,
                ["argv"] = new JsonArray([.. Intent.Argv.Select(x => (JsonNode?)JsonValue.Create(x))]),
                ["working_directory"] = Intent.WorkingDirectory,
                ["timeout_seconds"] = Intent.TimeoutSeconds,
                ["declared_output"] = Intent.DeclaredOutput,
                ["environment_sha256"] = Intent.EnvironmentSha256,
                ["capture_logs"] = Intent.CaptureLogs,
                ["executable_sha256"] = Intent.ExecutableSha256
            };
            if (Outcome is { } outcome)
            {
                result["returncode"] = outcome.ReturnCode;
                result["timed_out"] = outcome.TimedOut;
                result["elapsed_seconds"] = outcome.ElapsedSeconds;
                result["stdout_sha256"] = outcome.StdoutSha256;
                result["stderr_sha256"] = outcome.StderrSha256;
                result["external_output_sha256"] = outcome.OutputSha256;
                result["observed_output"] = outcome.ObservedOutput;
                result["processResources"] = JsonSerializer.SerializeToNode(outcome.Resources,
                    WorkflowJson.Default.ProcessResourceUsage);
            }

            return result;
        }

        internal string Digest() => Hash(Project().ToJsonString());
    }

    static OrderedCommandJournal()
    {
        SQLitePCL.Batteries.Init();
    }

    internal static bool Exists(string directory)
    {
        string root = Path.Combine(directory, NamespaceName);
        return Path.Exists(root) || new DirectoryInfo(root).LinkTarget is not null;
    }

    internal static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string EnvironmentHash(IReadOnlyDictionary<string, string> environment) => Hash(new JsonArray(
    [
        .. environment.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => (JsonNode?)new JsonArray(
            JsonValue.Create(x.Key), JsonValue.Create(x.Value)))
    ]).ToJsonString());

    internal static Intent Prepare(string label, string executable, IEnumerable<string> arguments,
        string workingDirectory,
        int? timeoutSeconds, string? declaredOutput, IReadOnlyDictionary<string, string> environment,
        bool captureLogs, string? executableSha256 = null) => new(label,
        DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), [executable, .. arguments],
        Path.GetFullPath(workingDirectory), timeoutSeconds,
        declaredOutput is null ? null : Path.GetFullPath(declaredOutput),
        EnvironmentHash(environment), captureLogs, executableSha256);

    internal void Initialize(IReadOnlyDictionary<string, string?>? campaignDefinition = null)
    {
        string root = Path.Combine(output, NamespaceName);
        ArtifactStoreFiles.RequireUnredirected(root);
        if (Exists(output) || File.Exists(Path.Combine(output, "commands.json")))
        {
            throw new InvalidDataException("Ordered command evidence already exists; use a fresh directory.");
        }

        _ = Directory.CreateDirectory(root);
        using SqliteConnection db = Open(SqliteOpenMode.ReadWriteCreate);
        using SqliteTransaction tx = db.BeginTransaction();
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = """
                          CREATE TABLE metadata(id INTEGER PRIMARY KEY CHECK(id=1), directory TEXT NOT NULL,
                              command_count INTEGER NOT NULL CHECK(command_count>=0), schedule_sha TEXT) STRICT;
                          INSERT INTO metadata VALUES(1,$directory,0,NULL);
                          CREATE TABLE commands(seq INTEGER PRIMARY KEY CHECK(seq>0), label TEXT NOT NULL UNIQUE,
                              started TEXT NOT NULL, working_directory TEXT NOT NULL, timeout_seconds INTEGER,
                              declared_output TEXT, environment_sha TEXT NOT NULL, capture_logs INTEGER NOT NULL CHECK(capture_logs IN(0,1)),
                              executable_sha TEXT, arg_count INTEGER NOT NULL CHECK(arg_count>0),
                              completed INTEGER NOT NULL CHECK(completed IN(0,1)), return_code INTEGER, timed_out INTEGER CHECK(timed_out IN(0,1)),
                              elapsed REAL, stdout_sha TEXT, stderr_sha TEXT, output_sha TEXT, observed_output TEXT,
                              resource_version INTEGER, resource_scope TEXT, resource_method TEXT, resource_interval INTEGER,
                              resource_samples INTEGER, resource_peak INTEGER, resource_cpu REAL, digest TEXT NOT NULL) STRICT;
                          CREATE TABLE arguments(seq INTEGER NOT NULL REFERENCES commands(seq), position INTEGER NOT NULL CHECK(position>=0),
                              value TEXT NOT NULL, PRIMARY KEY(seq,position)) STRICT;
                          PRAGMA application_id=1129142090;
                          PRAGMA user_version=1;
                          """;
        _ = sql.Parameters.AddWithValue("$directory", output);
        _ = sql.ExecuteNonQuery();
        if (campaignDefinition is not null)
        {
            sql.Parameters.Clear();
            sql.CommandText = "CREATE TABLE campaign_definition(name TEXT PRIMARY KEY NOT NULL, value TEXT) STRICT;";
            _ = sql.ExecuteNonQuery();
            sql.CommandText = "INSERT INTO campaign_definition VALUES($name,$value);";
            SqliteParameter name = sql.Parameters.AddWithValue("$name", "");
            SqliteParameter value = sql.Parameters.AddWithValue("$value", DBNull.Value);
            foreach ((string key, string? item) in campaignDefinition.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                name.Value = key;
                value.Value = (object?)item ?? DBNull.Value;
                _ = sql.ExecuteNonQuery();
            }

            sql.Parameters.Clear();
            sql.CommandText = "UPDATE metadata SET schedule_sha=$sha WHERE id=1;";
            Bind(sql, "$sha", HashFields(campaignDefinition));
            _ = sql.ExecuteNonQuery();
        }

        tx.Commit();
        DurableByteWriter.SyncDeploymentDirectory(root);
        DurableByteWriter.SyncDeploymentDirectory(output);
    }

    private SqliteConnection Open(SqliteOpenMode mode, Action<string>? guard = null, bool admitHistorical = false)
    {
        string path = journalPath ?? Path.Combine(output, NamespaceName, "journal.sqlite");
        string root = Path.GetDirectoryName(path)!;
        foreach (string candidate in new[] { root, path, path + "-journal", path + "-wal", path + "-shm" })
        {
            guard?.Invoke(candidate);
            ArtifactStoreFiles.RequireUnredirected(candidate);
        }

        if (mode != SqliteOpenMode.ReadWriteCreate && !File.Exists(path))
        {
            throw new InvalidDataException("Missing native ordered command journal.");
        }

        SqliteConnection? db = null;
        try
        {
            db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = mode,
                Pooling = false,
                ForeignKeys = true
            }.ToString());
            db.Open();
            using SqliteCommand sql = db.CreateCommand();
            if (mode != SqliteOpenMode.ReadWriteCreate)
            {
                sql.CommandText = """
                                  SELECT count(*) FROM pragma_application_id,pragma_user_version
                                  WHERE application_id=$id AND (user_version=$version OR ($admit=1 AND user_version=1));
                                  """;
                _ = sql.Parameters.AddWithValue("$id", ApplicationId);
                _ = sql.Parameters.AddWithValue("$version", historicalAuthority ? 2 : 1);
                _ = sql.Parameters.AddWithValue("$admit", admitHistorical ? 1 : 0);
                if (sql.ExecuteScalar() is not 1L)
                {
                    throw new InvalidDataException("Unrecognized native ordered command journal.");
                }

                sql.Parameters.Clear();
            }

            if (mode != SqliteOpenMode.ReadOnly)
            {
                sql.CommandText = "PRAGMA synchronous=FULL;";
                _ = sql.ExecuteNonQuery();
            }

            SqliteConnection result = db;
            db = null;
            return result;
        }
        finally
        {
            db?.Dispose();
        }
    }

    internal void BindSchedule(string digest)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadWrite);
        using SqliteTransaction tx = db.BeginTransaction();
        _ = Read(db, tx);
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText =
            "UPDATE metadata SET schedule_sha=$sha WHERE id=1 AND schedule_sha IS NULL AND command_count=0;";
        Bind(sql, "$sha", digest);
        if (sql.ExecuteNonQuery() != 1)
        {
            throw new InvalidDataException("Cannot bind an already admitted historical schedule.");
        }

        tx.Commit();
    }

    internal sealed record HistoricalScheduleReference(
        string Document,
        string Blob,
        string PublicSha256,
        string? Approval = null);

    internal HistoricalScheduleReference? FindHistoricalSchedule(Action<string>? guard = null)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadOnly, guard);
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        return FindHistoricalSchedule(db, tx);
    }

    private HistoricalScheduleReference? FindHistoricalSchedule(SqliteConnection db, SqliteTransaction tx)
    {
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='historical_schedule' AND type='table';";
        if (sql.ExecuteScalar() is not 1L)
        {
            return null;
        }

        sql.CommandText = """
                          SELECT h.document,h.blob,h.public_sha,h.approval FROM historical_schedule h
                          JOIN metadata m ON m.schedule_sha=h.blob WHERE h.id=1 AND m.directory=$directory;
                          """;
        Bind(sql, "$directory", output);
        using SqliteDataReader row = sql.ExecuteReader();
        return row.Read()
            ? new(row.GetString(0), row.GetString(1), row.GetString(2), Text(row, 3))
            : throw new InvalidDataException("Missing native historical schedule reference.");
    }

    internal void BindHistoricalSchedule(HistoricalScheduleReference reference, string? previous)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadWrite);
        using SqliteTransaction tx = db.BeginTransaction();
        _ = Read(db, tx);
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = """
                          UPDATE metadata SET schedule_sha=$blob WHERE id=1 AND
                          ((schedule_sha IS NULL AND $previous IS NULL AND command_count=0) OR schedule_sha=$previous);
                          """;
        Bind(sql, "$blob", reference.Blob);
        Bind(sql, "$previous", previous);
        if (sql.ExecuteNonQuery() != 1)
        {
            throw new InvalidDataException("Historical schedule was already admitted or changed.");
        }

        sql.Parameters.Clear();
        sql.CommandText = """
                          CREATE TABLE historical_schedule (
                              id INTEGER PRIMARY KEY CHECK(id=1),
                              document TEXT NOT NULL CHECK(length(document)=64),
                              blob TEXT NOT NULL CHECK(length(blob)=64),
                              public_sha TEXT NOT NULL CHECK(length(public_sha)=64),
                              approval TEXT CHECK(approval IS NULL OR length(approval)=64)
                          ) STRICT;
                          """;
        _ = sql.ExecuteNonQuery();
        sql.CommandText = "INSERT INTO historical_schedule VALUES(1,$document,$blob,$sha,$approval);";
        Bind(sql, "$document", reference.Document);
        Bind(sql, "$blob", reference.Blob);
        Bind(sql, "$sha", reference.PublicSha256);
        Bind(sql, "$approval", reference.Approval);
        _ = sql.ExecuteNonQuery();
        tx.Commit();
    }

    internal void VerifySchedule(string digest, Action<string>? guard = null)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadOnly, guard);
        using SqliteCommand sql = db.CreateCommand();
        sql.CommandText = "SELECT schedule_sha FROM metadata WHERE id=1 AND directory=$directory;";
        Bind(sql, "$directory", output);
        if (sql.ExecuteScalar() is not string stored || stored != digest)
        {
            throw new InvalidDataException("Native ordered command schedule binding changed.");
        }
    }

    internal JsonArray ReadProjection(Action<string>? guard = null, bool writable = false)
    {
        using SqliteConnection db = Open(writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly, guard);
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        return new JsonArray([.. Read(db, tx).Select(x => (JsonNode?)x.Project())]);
    }

    internal static async Task<JsonArray> LoadProjectionAsync(string directory, bool requireNative,
        CancellationToken ct,
        Action<string>? guard = null, bool writable = false)
    {
        ct.ThrowIfCancellationRequested();
        if (requireNative || Exists(directory))
        {
            return new OrderedCommandJournal(directory).ReadProjection(guard, writable);
        }

        string path = Path.Combine(directory, "commands.json");
        guard?.Invoke(path);
        JsonArray result = File.Exists(path)
            ? JsonNode.Parse(await File.ReadAllTextAsync(path, ct))?.AsArray()
              ?? throw new InvalidDataException("Invalid historical command journal.")
            : [];
        RejectNativeProjection(result);
        return result;
    }

    internal static void RejectNativeProjection(JsonArray commands)
    {
        if (commands.OfType<JsonObject>().Any(x => x.ContainsKey("nativeJournalVersion")))
        {
            throw new InvalidDataException(
                "Native ordered command journal is missing; cannot use its JSON projection.");
        }
    }

    private List<Entry> Read(SqliteConnection db, SqliteTransaction tx)
    {
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "SELECT directory,command_count FROM metadata WHERE id=1;";
        int count;
        using (SqliteDataReader row = sql.ExecuteReader())
        {
            if (!row.Read() || !DirectoryIdentity.PathComparer.Equals(row.GetString(0), output))
            {
                throw new InvalidDataException("Ordered command journal belongs to another directory.");
            }

            count = row.GetInt32(1);
        }

        Dictionary<int, List<string>> arguments = [];
        sql.CommandText = "SELECT seq,position,value FROM arguments ORDER BY seq,position;";
        using (SqliteDataReader row = sql.ExecuteReader())
        {
            while (row.Read())
            {
                int seq = row.GetInt32(0);
                if (!arguments.TryGetValue(seq, out List<string>? values))
                {
                    values = [];
                    arguments.Add(seq, values);
                }

                if (row.GetInt32(1) != values.Count)
                {
                    throw new InvalidDataException("Ordered command argument sequence is damaged.");
                }

                values.Add(row.GetString(2));
            }
        }

        sql.CommandText = """
                          SELECT seq,label,started,working_directory,timeout_seconds,declared_output,environment_sha,capture_logs,
                              executable_sha,arg_count,completed,return_code,timed_out,elapsed,stdout_sha,stderr_sha,output_sha,
                              observed_output,resource_version,resource_scope,resource_method,resource_interval,resource_samples,
                              resource_peak,resource_cpu,digest FROM commands ORDER BY seq;
                          """;
        List<Entry> entries = [];
        using SqliteDataReader reader = sql.ExecuteReader();
        while (reader.Read())
        {
            int seq = reader.GetInt32(0);
            if (seq != entries.Count + 1 || !arguments.Remove(seq, out List<string>? argv) ||
                argv.Count != reader.GetInt32(9))
            {
                throw new InvalidDataException("Ordered command journal sequence is damaged.");
            }

            Intent intent = new(reader.GetString(1), reader.GetString(2), [.. argv], reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4), Text(reader, 5), reader.GetString(6),
                reader.GetBoolean(7), Text(reader, 8));
            Outcome? outcome = null;
            if (reader.GetBoolean(10))
            {
                ProcessResourceUsage? resources = reader.IsDBNull(18)
                    ? null
                    : new(reader.GetInt32(18), reader.GetString(19),
                        reader.GetString(20), reader.GetInt32(21), reader.GetInt32(22),
                        reader.IsDBNull(23) ? null : reader.GetInt64(23),
                        reader.IsDBNull(24) ? null : reader.GetDouble(24));
                outcome = new(reader.IsDBNull(11) ? null : reader.GetInt32(11),
                    reader.IsDBNull(12) ? null : reader.GetBoolean(12), reader.GetDouble(13),
                    Text(reader, 14), Text(reader, 15), Text(reader, 16), Text(reader, 17), resources);
            }

            Entry entry = new(intent, outcome);
            if (entry.Digest() != reader.GetString(25))
            {
                throw new InvalidDataException("Ordered command evidence digest changed.");
            }

            entries.Add(entry);
        }

        return entries.Count != count || arguments.Count != 0
            ? throw new InvalidDataException("Ordered command journal has missing or orphaned evidence.")
            : entries;
    }

    // Definition and journal digests use a length-delimited binary preimage; no
    // serialized JSON definition is stored or consulted during campaign execution.
    internal static string HashFields(IEnumerable<KeyValuePair<string, string?>> fields)
    {
        using MemoryStream bytes = new();
        using (BinaryWriter writer = new(bytes, Encoding.UTF8, leaveOpen: true))
        {
            foreach ((string name, string? value) in fields.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                writer.Write(name);
                writer.Write(value is not null);
                if (value is not null)
                {
                    writer.Write(value);
                }
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
    }

    private static Dictionary<string, string?> ReadCampaignDefinition(SqliteConnection db, SqliteTransaction tx,
        string? expectedDigest = null)
    {
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "SELECT name,value FROM campaign_definition ORDER BY name;";
        Dictionary<string, string?> definition = new(StringComparer.Ordinal);
        using (SqliteDataReader row = sql.ExecuteReader())
        {
            while (row.Read())
            {
                definition.Add(row.GetString(0), Text(row, 1));
            }
        }

        string digest = HashFields(definition);
        sql.CommandText = "SELECT schedule_sha FROM metadata WHERE id=1;";
        return sql.ExecuteScalar() is not string stored || stored != digest ||
               (expectedDigest is not null && digest != expectedDigest)
            ? throw new InvalidDataException("Campaign definition digest changed.")
            : definition;
    }

    internal Dictionary<string, string?> ReadLegacyCampaignDefinition()
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadOnly);
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        return ReadCampaignDefinition(db, tx);
    }

    internal (string Digest, IReadOnlyList<Entry> Commands) ReadCampaign(string campaign, string report,
        bool requireComplete,
        string? definitionDocument, string? definitionBlob, Action<string>? guard = null)
    {
        (Dictionary<string, string?> definition, IReadOnlyList<Entry> entries) = ReadCampaignSnapshot(guard);
        if (definition.GetValueOrDefault("campaign") != campaign || definition.GetValueOrDefault("report") != report ||
            definition.GetValueOrDefault("definitionDocumentId") != definitionDocument ||
            definition.GetValueOrDefault("definitionBlobId") != definitionBlob ||
            (requireComplete && (entries.Count == 0 || entries.Any(x => x.Outcome is null))))
        {
            throw new InvalidDataException("Campaign journal does not match terminal evidence.");
        }

        using MemoryStream bytes = new();
        using (BinaryWriter writer = new(bytes, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("cmwf-campaign-trials-v1");
            writer.Write(HashFields(definition));
            writer.Write(entries.Count);
            foreach (Entry entry in entries)
            {
                writer.Write(entry.Digest());
            }
        }

        return (Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray())), entries);
    }

    internal (Dictionary<string, string?> Definition, IReadOnlyList<Entry> Commands) ReadCampaignSnapshot(
        Action<string>? guard = null)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadOnly, guard);
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        Dictionary<string, string?> definition = ReadCampaignDefinition(db, tx);
        List<Entry> entries = Read(db, tx);
        return entries.Take(Math.Max(0, entries.Count - 1)).Any(x => x.Outcome is null)
            ? throw new InvalidDataException("Campaign journal continued after an unresolved command.")
            : (definition, entries.AsReadOnly());
    }

    internal void Append(Intent intent, int expectedCount, string? campaignDefinitionDigest = null) =>
        AppendCore(intent, expectedCount, campaignDefinitionDigest, indexed: false, null);

    internal void AppendHistorical(Intent intent, int expectedCount, string? tailDigest) =>
        AppendCore(intent, expectedCount, null, indexed: true, tailDigest);

    private void AppendCore(Intent intent, int expectedCount, string? campaignDefinitionDigest, bool indexed,
        string? tailDigest)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadWrite);
        using SqliteTransaction tx = db.BeginTransaction();
        if (indexed)
        {
            RequireHistoricalTail(db, tx, expectedCount, tailDigest, completed: true);
        }
        else
        {
            List<Entry> entries = Read(db, tx);
            if (campaignDefinitionDigest is not null)
            {
                _ = ReadCampaignDefinition(db, tx, campaignDefinitionDigest);
            }

            if (entries.Count != expectedCount || entries.Any(x => x.Intent.Label == intent.Label ||
                                                                   (campaignDefinitionDigest is null
                                                                       ? x.Outcome is not
                                                                       { ReturnCode: 0, TimedOut: false }
                                                                       : x.Outcome is not
                                                                       {
                                                                           ReturnCode: not null, TimedOut: not null
                                                                       })))
            {
                throw new InvalidDataException(
                    "Cannot append: ordered command journal changed or has an unresolved prior outcome.");
            }
        }

        int seq = checked(expectedCount + 1);
        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = """
                          INSERT INTO commands(seq,label,started,working_directory,timeout_seconds,declared_output,environment_sha,
                              capture_logs,executable_sha,arg_count,completed,digest)
                          VALUES($seq,$label,$started,$working,$timeout,$declared,$environment,$capture,$executable,$argc,0,$digest);
                          UPDATE metadata SET command_count=$seq WHERE id=1;
                          """;
        Bind(sql, "$seq", seq);
        Bind(sql, "$label", intent.Label);
        Bind(sql, "$started", intent.StartedUtc);
        Bind(sql, "$working", intent.WorkingDirectory);
        Bind(sql, "$timeout", intent.TimeoutSeconds);
        Bind(sql, "$declared", intent.DeclaredOutput);
        Bind(sql, "$environment", intent.EnvironmentSha256);
        Bind(sql, "$capture", intent.CaptureLogs);
        Bind(sql, "$executable", intent.ExecutableSha256);
        Bind(sql, "$argc", intent.Argv.Length);
        Bind(sql, "$digest", new Entry(intent, null).Digest());
        _ = sql.ExecuteNonQuery();
        sql.Parameters.Clear();
        sql.CommandText = "INSERT INTO arguments VALUES($seq,$position,$value);";
        Bind(sql, "$seq", seq);
        SqliteParameter position = sql.Parameters.AddWithValue("$position", 0);
        SqliteParameter value = sql.Parameters.AddWithValue("$value", "");
        for (int i = 0; i < intent.Argv.Length; i++)
        {
            position.Value = i;
            value.Value = intent.Argv[i];
            _ = sql.ExecuteNonQuery();
        }

        tx.Commit();
    }

    internal void Complete(Intent intent, Outcome outcome, int expectedCount,
        string? campaignDefinitionDigest = null) =>
        CompleteCore(intent, outcome, expectedCount, campaignDefinitionDigest, indexed: false);

    internal void CompleteHistorical(Intent intent, Outcome outcome, int expectedCount) =>
        CompleteCore(intent, outcome, expectedCount, null, indexed: true);

    private void CompleteCore(Intent intent, Outcome outcome, int expectedCount, string? campaignDefinitionDigest,
        bool indexed)
    {
        using SqliteConnection db = Open(SqliteOpenMode.ReadWrite);
        using SqliteTransaction tx = db.BeginTransaction();
        string digest = new Entry(intent, null).Digest();
        if (indexed)
        {
            RequireHistoricalTail(db, tx, expectedCount, digest, completed: false);
        }
        else
        {
            List<Entry> entries = Read(db, tx);
            if (campaignDefinitionDigest is not null)
            {
                _ = ReadCampaignDefinition(db, tx, campaignDefinitionDigest);
            }

            if (entries.Count == 0 || entries.Count != expectedCount || entries[^1].Outcome is not null ||
                entries[^1].Digest() != digest)
            {
                throw new InvalidDataException("Ordered command completion does not match the committed intent.");
            }
        }

        using SqliteCommand sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = """
                          UPDATE commands SET completed=1,return_code=$code,timed_out=$timed,elapsed=$elapsed,stdout_sha=$stdout,
                              stderr_sha=$stderr,output_sha=$output,observed_output=$observed,resource_version=$version,
                              resource_scope=$scope,resource_method=$method,resource_interval=$interval,resource_samples=$samples,
                              resource_peak=$peak,resource_cpu=$cpu,digest=$digest WHERE seq=$seq AND completed=0;
                          """;
        Bind(sql, "$seq", expectedCount);
        Bind(sql, "$code", outcome.ReturnCode);
        Bind(sql, "$timed", outcome.TimedOut);
        Bind(sql, "$elapsed", outcome.ElapsedSeconds);
        Bind(sql, "$stdout", outcome.StdoutSha256);
        Bind(sql, "$stderr", outcome.StderrSha256);
        Bind(sql, "$output", outcome.OutputSha256);
        Bind(sql, "$observed", outcome.ObservedOutput);
        Bind(sql, "$version", outcome.Resources?.SchemaVersion);
        Bind(sql, "$scope", outcome.Resources?.Scope);
        Bind(sql, "$method", outcome.Resources?.Method);
        Bind(sql, "$interval", outcome.Resources?.SampleIntervalMilliseconds);
        Bind(sql, "$samples", outcome.Resources?.Samples);
        Bind(sql, "$peak", outcome.Resources?.PeakRssBytes);
        Bind(sql, "$cpu", outcome.Resources?.CpuSeconds);
        Bind(sql, "$digest", new Entry(intent, outcome).Digest());
        if (sql.ExecuteNonQuery() != 1)
        {
            throw new InvalidDataException("Ordered command completion lost ownership.");
        }

        tx.Commit();
    }

    internal Task WriteProjectionAsync(JsonArray projection)
    {
        string path = Path.Combine(output, "commands.json");
        ArtifactStoreFiles.RequireUnredirected(path);
        ArtifactStoreFiles.RequireUnredirected(path + ".tmp");
        return DurableByteWriter.WriteAsync(path, Encoding.UTF8.GetBytes(projection.ToJsonString() + "\n"),
            CancellationToken.None);
    }

    internal async Task RefreshProjectionAsync(JsonArray projection)
    {
        ReplaceView(projection, ReadProjection());
        await WriteProjectionAsync(projection);
    }

    internal static void ReplaceView(JsonArray target, JsonArray source)
    {
        target.Clear();
        foreach (JsonNode? entry in source)
        {
            target.Add(entry?.DeepClone());
        }
    }

    private static void Bind(SqliteCommand command, string name, object? value) =>
        _ = command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string? Text(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}