using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Pipelines.Persistence;

public sealed partial class PipelineLedger
{
    private const string MigrationMagic = "cmwf-pipeline-migration-v1";

    private const string MigrationReceipts = """
                                             CREATE TABLE pipeline_migration (
                                                 receipt INTEGER PRIMARY KEY CHECK(receipt=1),
                                                 approval TEXT NOT NULL CHECK(length(approval)=64),
                                                 backup_path TEXT NOT NULL,
                                                 backup_sha256 TEXT NOT NULL CHECK(length(backup_sha256)=64)
                                             ) STRICT;
                                             """;

    internal static async Task<string> PlanMigrationAsync(string ledger, string plan, CancellationToken ct)
    {
        ledger = Path.GetFullPath(ledger);
        plan = MigrationOutput(ledger, plan);
        (int version, string fingerprint) = InspectHistoricalLedger(ledger, ct);
        using MemoryStream payload = new();
        using (BinaryWriter writer = new(payload, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(MigrationMagic);
            writer.Write(ledger);
            writer.Write(version);
            writer.Write(NativeVersion);
            writer.Write(fingerprint);
        }

        byte[] bytes = payload.ToArray();
        if (bytes.Length > 16_384)
        {
            throw new InvalidDataException("Pipeline migration path exceeds the plan length limit.");
        }

        string temporary = plan + "." + Guid.NewGuid().ToString("N");
        try
        {
            await DurableByteWriter.WriteAsync(temporary, bytes, ct).ConfigureAwait(false);
            DurableByteWriter.PublishNewFile(temporary, plan);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(temporary + ".tmp");
        }

        return Hash(bytes);
    }

    private static (int Version, string Fingerprint) InspectHistoricalLedger(string ledger, CancellationToken ct)
    {
        using SqliteConnection source = OpenMigrationConnection(ledger, SqliteOpenMode.ReadOnly);
        using SqliteTransaction read = source.BeginTransaction(deferred: true);
        int version = RequireHistorical(source, read);
        string fingerprint = Fingerprint(source, read, ct);
        TransferManifests(source, read, null, ct);
        read.Commit();
        return (version, fingerprint);
    }

    internal static void ApplyMigration(string ledger, string plan, string expectedApproval,
        string backup, Action<string> fault, CancellationToken ct)
    {
        ledger = Path.GetFullPath(ledger);
        plan = MigrationOutput(ledger, plan);
        backup = MigrationOutput(ledger, backup);
        if (PathEquals(plan, backup) || new FileInfo(plan).Length > 16_384)
        {
            throw new InvalidDataException("Invalid pipeline migration plan or backup path.");
        }

        ct.ThrowIfCancellationRequested();
        byte[] bytes = File.ReadAllBytes(plan);
        string approval = Hash(bytes);
        if (!string.Equals(approval, expectedApproval, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Pipeline migration plan differs from its approval digest.");
        }

        using BinaryReader input = new(new MemoryStream(bytes, writable: false), Encoding.UTF8);
        if (input.ReadString() != MigrationMagic || !PathEquals(input.ReadString(), ledger))
        {
            throw new InvalidDataException("Pipeline migration plan belongs to another ledger.");
        }

        int originalVersion = input.ReadInt32();
        int target = input.ReadInt32();
        string fingerprint = input.ReadString();
        if (originalVersion is < 1 or > 4 || target != NativeVersion || input.BaseStream.Position != bytes.Length ||
            !ArtifactStoreFiles.IsCanonicalHex(fingerprint, 64))
        {
            throw new InvalidDataException("Unsupported pipeline migration plan.");
        }

        using FileStream ownership =
            DeploymentStorageLease.Open(ExperimentStorageRoot(ledger) ?? ledger, exclusive: true);
        using SqliteConnection source = OpenMigrationConnection(ledger, SqliteOpenMode.ReadWrite);
        bool alreadyMigrated;
        using (SqliteTransaction read = source.BeginTransaction(deferred: true))
        {
            (long schema, long application) = ReadFormat(source, read);
            alreadyMigrated = schema == NativeVersion && application == ApplicationId;
            if (alreadyMigrated)
            {
                VerifyCommittedMigration(source, read, approval, backup, fingerprint, ct);
            }
            else
            {
                RequireApprovedSource(source, read, originalVersion, fingerprint, ct);
            }

            read.Commit();
        }

        if (!alreadyMigrated)
        {
            // Offline cutover commits directly to the ledger. A process killed after
            // commit leaves no WAL or shared-memory state for the next opener to recover.
            using (SqliteCommand journal = MigrationQuery(source, null,
                       static sql => sql.CommandText = "PRAGMA journal_mode=DELETE;"))
            {
                if (journal.ExecuteScalar() is not "delete")
                {
                    throw new InvalidDataException("Offline pipeline migration requires exclusive access to switch the ledger to rollback journaling.");
                }
            }

            using SqliteTransaction write = source.BeginTransaction();
            RequireApprovedSource(source, write, originalVersion, fingerprint, ct);
            string backupDigest = PublishBackup(ledger, backup, fingerprint, ct);
            DocumentStore destination = DocumentStore.InitializePipelineStoreAsync(DocumentPath(ledger), ct)
                .GetAwaiter().GetResult();
            MigrateCommand(source, write,
                static sql => sql.CommandText = ManifestReferences + ProviderSchema + MigrationReceipts);
            TransferManifests(source, write, destination, ct);
            MigrateCommand(source, write, static sql => sql.CommandText = """
                                                                          ALTER TABLE pipeline_runs DROP COLUMN manifest_json;
                                                                          ALTER TABLE pipeline_stages DROP COLUMN external_reference;
                                                                          """ + StateSchema + ResultSchema +
                                                                          ReportDocumentSchema + ResultWriterFence);
            using (SqliteCommand receipt = MigrationQuery(source, write,
                       static sql =>
                           sql.CommandText = "INSERT INTO pipeline_migration VALUES(1,$approval,$backup,$digest);"))
            {
                Add(receipt, "$approval", approval);
                Add(receipt, "$backup", backup);
                Add(receipt, "$digest", backupDigest);
                _ = receipt.ExecuteNonQuery();
            }

            MigrateCommand(source, write, static sql => sql.CommandText = NativeMarker);
            using (SqliteCommand check =
                   MigrationQuery(source, write, static sql => sql.CommandText = "PRAGMA foreign_key_check;"))
            using (SqliteDataReader invalid = check.ExecuteReader())
            {
                if (invalid.Read())
                {
                    throw new InvalidDataException("Pipeline ledger has inconsistent foreign keys.");
                }
            }

            fault("pipeline-migration-before-commit");
            ct.ThrowIfCancellationRequested();
            write.Commit();
            fault("pipeline-migration-after-commit");
        }

        using PipelineLedger migrated = OpenReadOnly(ledger);
        using SqliteTransaction reopen = migrated.db.BeginTransaction(deferred: true);
        using SqliteCommand operations =
            migrated.Command("SELECT operation_id FROM pipeline_runs ORDER BY operation_id;", reopen);
        using SqliteDataReader rows = operations.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            _ = migrated.Read(rows.GetString(0), reopen);
        }
    }

    private static void RequireApprovedSource(SqliteConnection source, SqliteTransaction transaction,
        int originalVersion, string fingerprint, CancellationToken ct)
    {
        (long schema, long application) = ReadFormat(source, transaction);
        if (application != 0 || schema != originalVersion || Fingerprint(source, transaction, ct) != fingerprint)
        {
            throw new InvalidDataException("Pipeline ledger changed since the approved plan.");
        }
    }

    private static void TransferManifests(SqliteConnection source, SqliteTransaction tx, DocumentStore? destination,
        CancellationToken ct)
    {
        using SqliteCommand query = MigrationQuery(source, tx,
            static sql =>
                sql.CommandText =
                    "SELECT operation_id,manifest_json,manifest_sha256,name FROM pipeline_runs ORDER BY operation_id;");
        using SqliteDataReader row = query.ExecuteReader();
        while (row.Read())
        {
            ct.ThrowIfCancellationRequested();
            string operation = row.GetString(0);
            string publicSha256 = row.GetString(2);
            PipelineDocument historical = ReadHistoricalManifest(row.GetString(1), publicSha256);
            byte[] frame = PipelineNativeManifest.Encode(historical);
            PipelineDocument decoded = PipelineNativeManifest.Decode(frame);
            PipelinePlan planned = PipelinePlanner.Plan(decoded);
            if (planned.Name != row.GetString(3) ||
                PipelineManifest.ToJson(historical) != PipelineManifest.ToJson(decoded))
            {
                throw new InvalidDataException("Historical pipeline differs from its native representation.");
            }

            VerifyHistoricalStages(source, tx, operation, decoded, planned, destination is not null);
            if (destination is not null)
            {
                DocumentDescriptor descriptor = PublishManifest(destination, operation, publicSha256, frame, ct);
                InsertManifestReference(source, operation, descriptor, tx);
            }
        }
    }

    private static void VerifyHistoricalStages(SqliteConnection source, SqliteTransaction tx, string operation,
        PipelineDocument document, PipelinePlan plan, bool migrating)
    {
        Dictionary<string, string> expected =
            plan.Stages.ToDictionary(stage => stage.Id, stage => stage.Kind, StringComparer.Ordinal);
        using SqliteCommand query = MigrationQuery(source, tx, static sql => sql.CommandText = """
            SELECT stage_id,kind,external_reference,status FROM pipeline_stages WHERE operation_id=$operation;
            """);
        Add(query, "$operation", operation);
        using SqliteDataReader rows = query.ExecuteReader();
        while (rows.Read())
        {
            string stageId = rows.GetString(0);
            if (!expected.Remove(stageId, out string? kind) || kind != rows.GetString(1))
            {
                throw new InvalidDataException("Historical pipeline stage state differs from its manifest.");
            }

            string? reference = Optional(rows, 2);
            if (reference is not null)
            {
                PipelineProviderAttempt pinned = ReadHistoricalProvider(document, stageId, reference);
                if (migrating)
                {
                    InsertProviderAttempt(source, operation, stageId, pinned, tx);
                }
            }
            else if (kind == "github.actions" &&
                     rows.GetString(3) is PipelineStageStates.WaitingExternal or PipelineStageStates.Succeeded
                         or PipelineStageStates.Failed)
            {
                throw new InvalidDataException("Historical GitHub stage is missing its provider binding.");
            }
        }

        if (expected.Count != 0)
        {
            throw new InvalidDataException("Historical pipeline stage state is incomplete.");
        }
    }

    private static string PublishBackup(string original, string backup, string fingerprint, CancellationToken ct)
    {
        if (!File.Exists(backup))
        {
            string temporary = backup + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (SqliteConnection from = OpenMigrationConnection(original, SqliteOpenMode.ReadOnly))
                using (SqliteConnection to = OpenMigrationConnection(temporary, SqliteOpenMode.ReadWriteCreate))
                {
                    from.BackupDatabase(to);
                    using SqliteCommand journal = MigrationQuery(to, null,
                        static sql => sql.CommandText = "PRAGMA journal_mode=DELETE;");
                    if (journal.ExecuteScalar() is not "delete")
                    {
                        throw new InvalidDataException("Pipeline backup must be a self-contained SQLite file.");
                    }
                }

                _ = VerifyBackup(temporary, fingerprint, ct);
                using (FileStream flushed = File.Open(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    RandomAccess.FlushToDisk(flushed.SafeFileHandle);
                }

                ct.ThrowIfCancellationRequested();
                DurableByteWriter.PublishNewFile(temporary, backup);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        return VerifyBackup(backup, fingerprint, ct);
    }

    private static string VerifyBackup(string backup, string fingerprint, CancellationToken ct)
    {
        using SqliteConnection db = OpenMigrationConnection(backup, SqliteOpenMode.ReadOnly);
        using SqliteTransaction read = db.BeginTransaction(deferred: true);
        _ = RequireHistorical(db, read);
        if (Fingerprint(db, read, ct) != fingerprint)
        {
            throw new InvalidDataException("Pipeline backup differs from the approved historical ledger.");
        }

        using FileStream bytes = File.OpenRead(backup);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static void VerifyCommittedMigration(SqliteConnection db, SqliteTransaction tx, string approval,
        string backup, string fingerprint, CancellationToken ct)
    {
        using SqliteCommand exists = MigrationQuery(db, tx,
            static sql =>
                sql.CommandText =
                    "SELECT count(*) FROM sqlite_schema WHERE name='pipeline_migration' AND type='table';");
        if (exists.ExecuteScalar() is not 1L)
        {
            throw new InvalidDataException("Pipeline ledger has no matching migration receipt.");
        }

        using SqliteCommand query = MigrationQuery(db, tx,
            static sql =>
                sql.CommandText = "SELECT approval,backup_path,backup_sha256 FROM pipeline_migration WHERE receipt=1;");
        using SqliteDataReader row = query.ExecuteReader();
        if (!row.Read() || row.GetString(0) != approval || !PathEquals(backup, row.GetString(1)) ||
            row.GetString(2) != VerifyBackup(backup, fingerprint, ct))
        {
            throw new InvalidDataException("Pipeline migration receipt or backup does not match the approved plan.");
        }
    }

    // Hash the entire logical SQLite snapshot. WAL frames, page placement and backup header counters
    // are not part of pipeline identity. Include schema and typed values, with explicit row boundaries.
    private static string Fingerprint(SqliteConnection db, SqliteTransaction tx, CancellationToken ct)
    {
        using SHA256 sha = SHA256.Create();
        using CryptoStream digest = new(Stream.Null, sha, CryptoStreamMode.Write);
        using BinaryWriter bytes = new(digest, Encoding.UTF8, leaveOpen: true);
        (long version, long application) = ReadFormat(db, tx);
        bytes.Write(version);
        bytes.Write(application);
        List<string> tables = [];
        using (SqliteCommand schema = MigrationQuery(db, tx, static sql => sql.CommandText = """
                   SELECT type,name,sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY type,name;
                   """))
        using (SqliteDataReader rows = schema.ExecuteReader())
        {
            while (rows.Read())
            {
                bytes.Write(true);
                string type = rows.GetString(0);
                string name = rows.GetString(1);
                bytes.Write(type);
                bytes.Write(name);
                bytes.Write(rows.GetString(2));
                if (type == "table")
                {
                    tables.Add(name);
                }
            }
        }

        bytes.Write(false);
        foreach (string table in tables)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteCommand query = MigrationRows(db, tx, table);
            using SqliteDataReader rows = query.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                bytes.Write(true);
                for (int i = 0; i < rows.FieldCount; i++)
                {
                    WriteSqliteValue(bytes, rows.GetValue(i));
                }
            }

            bytes.Write(false);
        }

        bytes.Flush();
        digest.FlushFinalBlock();
        return Convert.ToHexStringLower(sha.Hash!);
    }

    private static SqliteCommand MigrationRows(SqliteConnection db, SqliteTransaction tx, string table) =>
        table switch
        {
            "pipeline_runs" => MigrationQuery(db, tx,
                static sql => sql.CommandText = "SELECT * FROM pipeline_runs ORDER BY operation_id;"),
            "pipeline_stages" => MigrationQuery(db, tx,
                static sql => sql.CommandText = "SELECT * FROM pipeline_stages ORDER BY operation_id,stage_id;"),
            "pipeline_events" => MigrationQuery(db, tx,
                static sql => sql.CommandText = "SELECT * FROM pipeline_events ORDER BY operation_id,revision;"),
            "pipeline_child_launches" => MigrationQuery(db, tx,
                static sql =>
                    sql.CommandText = "SELECT * FROM pipeline_child_launches ORDER BY operation_id,stage_id;"),
            "experiment_controller_approvals" => MigrationQuery(db, tx,
                static sql => sql.CommandText = "SELECT * FROM experiment_controller_approvals ORDER BY plan_id;"),
            "experiment_results" => MigrationQuery(db, tx,
                static sql => sql.CommandText = "SELECT * FROM experiment_results ORDER BY plan_id;"),
            "experiment_result_artifacts" => MigrationQuery(db, tx,
                static sql => sql.CommandText = "SELECT * FROM experiment_result_artifacts ORDER BY plan_id,ordinal;"),
            "experiment_result_documents" => MigrationQuery(db, tx,
                static sql => sql.CommandText = "SELECT * FROM experiment_result_documents ORDER BY plan_id;"),
            _ => throw new InvalidDataException("Unknown table in historical pipeline ledger: " + table)
        };

    private static void WriteSqliteValue(BinaryWriter writer, object value)
    {
        switch (value)
        {
            case DBNull:
                writer.Write((byte)0);
                break;
            case long integer:
                writer.Write((byte)1);
                writer.Write(integer);
                break;
            case string text:
                writer.Write((byte)2);
                writer.Write(text);
                break;
            case byte[] blob:
                writer.Write((byte)3);
                writer.Write(blob.Length);
                writer.Write(blob);
                break;
            case double real:
                writer.Write((byte)4);
                writer.Write(real);
                break;
            default:
                throw new InvalidDataException("Unsupported SQLite value in historical pipeline.");
        }
    }

    private static (long Version, long Application) ReadFormat(SqliteConnection db, SqliteTransaction tx)
    {
        using SqliteCommand query = MigrationQuery(db, tx,
            static sql =>
                sql.CommandText = "SELECT user_version,application_id FROM pragma_user_version,pragma_application_id;");
        using SqliteDataReader row = query.ExecuteReader();
        _ = row.Read();
        return (row.GetInt64(0), row.GetInt64(1));
    }

    private static int RequireHistorical(SqliteConnection db, SqliteTransaction tx)
    {
        (long version, long application) = ReadFormat(db, tx);
        return version is >= 1 and <= 4 && application == 0
            ? (int)version
            : throw new InvalidDataException("Pipeline migration requires a historical ledger in format 1 through 4.");
    }

    private static SqliteConnection OpenMigrationConnection(string path, SqliteOpenMode mode)
    {
        ArtifactStoreFiles.RequireUnredirected(path);
        SQLitePCL.Batteries.Init();
        SqliteConnection db = new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            db.Open();
            if (mode != SqliteOpenMode.ReadOnly)
            {
                MigrateCommand(db, null, static sql => sql.CommandText = "PRAGMA synchronous=FULL;");
            }

            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static SqliteCommand MigrationQuery(SqliteConnection db, SqliteTransaction? tx,
        Action<SqliteCommand> configure)
    {
        SqliteCommand command = db.CreateCommand();
        command.Transaction = tx;
        configure(command);
        return command;
    }

    private static void MigrateCommand(SqliteConnection db, SqliteTransaction? tx, Action<SqliteCommand> configure)
    {
        using SqliteCommand command = MigrationQuery(db, tx, configure);
        _ = command.ExecuteNonQuery();
    }

    private static string MigrationOutput(string ledger, string path)
    {
        string absolute = Path.GetFullPath(path);
        if (PathEquals(ledger, absolute) || PathEquals(ledger + "-wal", absolute) ||
            PathEquals(ledger + "-shm", absolute) || PathEquals(ledger + "-journal", absolute) ||
            Path.GetRelativePath(DocumentPath(ledger), absolute).Split(Path.DirectorySeparatorChar)[0] != "..")
        {
            throw new InvalidDataException("Pipeline migration output overlaps the ledger or its document store.");
        }

        ArtifactStoreFiles.RequireUnredirected(absolute);
        return absolute;
    }

    private static bool PathEquals(string first, string second) =>
        string.Equals(first, second,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
