using System.Diagnostics.CodeAnalysis;
using CMakeWorkflow.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents;

internal sealed partial class Catalog : IDisposable
{
    internal const int PrototypeVersion = 1;
    internal const int WorkflowVersion = 2;
    internal const int ExecutionVersion = 3;
    internal const int ReportVersion = 4;
    internal const int PipelineVersion = 5;
    internal const int CampaignVersion = 6;
    internal const int MutationVersion = 7;
    internal const int QueueMutationVersion = 8;
    internal const int WeakMemoryVersion = 9;
    internal const int HistoricalNumericalVersion = 10;
    internal const int HistoricalAuthorityVersion = 11;
    internal const int HistoricalSeriesVersion = 12;
    internal const int WorkspaceEvidenceVersion = 13;
    internal const int CollectProduction = 0;
    private const string Columns = "id, codec, schema_version, blob, canonical, stored_length";
    private readonly SqliteConnection connection;

    static Catalog()
    {
        SQLitePCL.Batteries.Init();
    }

    internal Catalog(string path, int expectedVersion, bool initialize = false, bool graphReadOnly = false)
    {
        connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = graphReadOnly ? new Uri(path).AbsoluteUri + "?immutable=1" : path,
            Mode = graphReadOnly ? SqliteOpenMode.ReadOnly :
                initialize ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            if (!graphReadOnly)
            {
                _ = Execute("PRAGMA synchronous=FULL;");
            }

            CheckVersion(expectedVersion, initialize);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void CheckVersion(int expectedVersion, bool initialize)
    {
        using SqliteCommand version = Command("PRAGMA user_version;");
        using SqliteCommand appId = Command("PRAGMA application_id;");
        long schema = (long)(version.ExecuteScalar() ?? -1L);
        long code = (long)(appId.ExecuteScalar() ?? -1L);
        bool newCatalog = schema == 0 && code == 0 && initialize;
        bool supported = expectedVersion == CollectProduction
            ? schema is WorkflowVersion or ExecutionVersion or ReportVersion or PipelineVersion or CampaignVersion
                or MutationVersion or QueueMutationVersion or WeakMemoryVersion or HistoricalNumericalVersion
                or HistoricalAuthorityVersion or HistoricalSeriesVersion or WorkspaceEvidenceVersion
            : schema == expectedVersion;
        if (!newCatalog && (!supported || code != 0x434d5744))
        {
            throw new InvalidDataException("Unrecognized document catalog application or schema version.");
        }

        if (!initialize)
        {
            return;
        }

        if (newCatalog && Exists("SELECT 1 FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';"))
        {
            throw new InvalidDataException("Document catalog path belongs to another database.");
        }

        using SqliteCommand journal = Command("PRAGMA journal_mode=WAL;");
        if (!string.Equals(journal.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Document catalog requires SQLite WAL.");
        }

        if (newCatalog)
        {
            CreateSchema(expectedVersion);
        }
    }

    private void CreateSchema(int version)
    {
        using SqliteTransaction transaction = connection.BeginTransaction();
        _ = Execute(version switch
        {
            PrototypeVersion => DocumentCatalogSchema.Prototype,
            WorkflowVersion => DocumentCatalogSchema.ProductionWorkflow,
            ExecutionVersion => DocumentCatalogSchema.Execution,
            ReportVersion => DocumentCatalogSchema.Terminal,
            PipelineVersion => DocumentCatalogSchema.PipelineManifest,
            CampaignVersion => DocumentCatalogSchema.CampaignEvidence,
            MutationVersion => DocumentCatalogSchema.MutationEvidence,
            QueueMutationVersion => DocumentCatalogSchema.QueueMutationEvidence,
            WeakMemoryVersion => DocumentCatalogSchema.WeakMemoryEvidence,
            HistoricalNumericalVersion => DocumentCatalogSchema.HistoricalNumericalEvidence,
            HistoricalAuthorityVersion => DocumentCatalogSchema.HistoricalAuthority,
            WorkspaceEvidenceVersion => DocumentCatalogSchema.WorkspaceEvidence,
            HistoricalSeriesVersion => DocumentCatalogSchema.HistoricalSeries,
            _ => throw new ArgumentOutOfRangeException(nameof(version))
        }, transaction);
        transaction.Commit();
    }

    internal SqliteTransaction Begin() => connection.BeginTransaction();

    internal DocumentDescriptor? Find(DocumentId id, SqliteTransaction? tx = null)
    {
        using SqliteCommand command = Command($"SELECT {Columns} FROM documents WHERE id=$id;", tx, ("$id", id.Value));
        using SqliteDataReader row = command.ExecuteReader();
        return !row.Read() ? null : ReadDescriptor(row, id);
    }

    private static DocumentDescriptor ReadDescriptor(SqliteDataReader row, DocumentId id)
    {
        try
        {
            DocumentDescriptor result = DocumentDescriptor.Create((DocumentCodec)row.GetInt32(1), row.GetInt32(2),
                new(row.GetString(3)), row.IsDBNull(4) ? null : new CanonicalDigest(row.GetString(4)), row.GetInt64(5));
            return result.Id == id && row.GetString(0) == id.Value
                ? result
                : throw new InvalidDataException("Catalog logical identity is inconsistent.");
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("Malformed catalog identity.", exception);
        }
    }

    internal void Insert(DocumentDescriptor descriptor, SqliteTransaction tx)
    {
        DocumentDescriptor? previous = Find(descriptor.Id, tx);
        if (previous is not null)
        {
            if (previous != descriptor)
            {
                throw new InvalidDataException("Conflicting descriptor for an existing document identity.");
            }

            return;
        }

        _ = Execute("""
                    INSERT INTO documents (id,codec,schema_version,blob,canonical,stored_length)
                    VALUES($id,$codec,$schema,$blob,$canonical,$length);
                    """, tx, ("$id", descriptor.Id.Value), ("$codec", (int)descriptor.Codec),
            ("$schema", descriptor.SchemaVersion), ("$blob", descriptor.Blob.Value),
            ("$canonical", descriptor.Canonical?.Value), ("$length", descriptor.StoredLength));
    }

    internal void Retain(int role, string name, DocumentId id, SqliteTransaction? tx = null) =>
        _ = Execute("""
                    INSERT INTO retention(role,name,document) VALUES($role,$name,$id)
                    ON CONFLICT(role,name) DO UPDATE SET document=excluded.document;
                    """, tx, ("$role", role), ("$name", name), ("$id", id.Value));

    internal void Archive(string name, DocumentId id, SqliteTransaction tx)
    {
        _ = Execute("""
                    INSERT INTO retention(role,name,document) VALUES(1,$name,$id) ON CONFLICT(role,name) DO NOTHING;
                    """, tx, ("$name", name), ("$id", id.Value));
        if (!ExistsInTransaction("SELECT 1 FROM retention WHERE role=1 AND name=$name AND document=$id;", tx,
                ("$name", name), ("$id", id.Value)))
        {
            throw new InvalidDataException("An archive reference already names a different document.");
        }
    }

    private bool ExistsInTransaction(string sql, SqliteTransaction tx, params (string Name, object? Value)[] values)
    {
        using SqliteCommand query = Command(sql, tx, values);
        return query.ExecuteScalar() is not null;
    }

    internal int Release(int role, string name, SqliteTransaction tx) =>
        Execute("DELETE FROM retention WHERE role=$role AND name=$name;", tx, ("$role", role), ("$name", name));

    internal DocumentDescriptor? Resolve(int role, string name)
    {
        using SqliteCommand command = Command("SELECT document FROM retention WHERE role=$role AND name=$name;", null,
            ("$role", role), ("$name", name));
        return command.ExecuteScalar() is string id
            ? Find(new(id)) ?? throw new InvalidDataException("A retention reference points to a missing document.")
            : null;
    }

    internal List<(string Name, DocumentId Id)> HistoricalOrdinalPage(string after, int limit)
    {
        using SqliteCommand command = Command("""
                                              SELECT name,document FROM retention
                                              WHERE role=1 AND name>=$first AND name>$after AND name<'numerical0' ORDER BY name LIMIT $limit;
                                              """, null, ("$first", "numerical/"), ("$after", after),
            ("$limit", limit));
        using SqliteDataReader rows = command.ExecuteReader();
        List<(string Name, DocumentId Id)> result = [];
        while (rows.Read())
        {
            result.Add((rows.GetString(0), new(rows.GetString(1))));
        }

        return result;
    }

    internal List<string> HistoricalBatchReferences(DocumentId id, int limit)
    {
        using SqliteCommand command = Command("""
                                              SELECT name FROM retention WHERE document=$id AND role=1
                                              AND name>'numerical/' AND name<'numerical0' ORDER BY name LIMIT $limit;
                                              """, null, ("$id", id.Value), ("$limit", limit));
        using SqliteDataReader rows = command.ExecuteReader();
        List<string> result = [];
        while (rows.Read())
        {
            result.Add(rows.GetString(0));
        }

        return result;
    }

    internal void Record(MigrationResult result, SqliteTransaction tx)
    {
        _ = Execute("""
                    INSERT INTO equivalence (legacy,binary,projection) VALUES($old,$new,$hash)
                    ON CONFLICT(legacy,binary) DO NOTHING;
                    """, tx, ("$old", result.Legacy.Id.Value), ("$new", result.Binary.Id.Value),
            ("$hash", result.NormalizedProjectionSha256));
        if (Equivalence(result.Legacy.Id, result.Binary.Id, tx) != result.NormalizedProjectionSha256)
        {
            throw new InvalidDataException("Conflicting migration equivalence.");
        }
    }

    internal string? Equivalence(DocumentId legacy, DocumentId binary, SqliteTransaction? tx = null)
    {
        using SqliteCommand query = Command("SELECT projection FROM equivalence WHERE legacy=$old AND binary=$new;",
            tx, ("$old", legacy.Value), ("$new", binary.Value));
        string? digest = query.ExecuteScalar() as string;
        return digest is null || (ArtifactStoreFiles.IsCanonicalHex(digest, 64)
                                  && Find(legacy, tx)?.Codec == DocumentCodec.WorkflowJson
                                  && Find(binary, tx)?.Codec is DocumentCodec.WorkflowCapnp
                                      or DocumentCodec.ProductionWorkflowCapnp)
            ? digest
            : throw new InvalidDataException("Invalid catalog migration equivalence.");
    }

    internal List<DocumentDescriptor> ReadRetained()
    {
        if (Exists("""
                   SELECT 1 FROM retention r LEFT JOIN documents d ON d.id=r.document
                   WHERE d.id IS NULL OR r.role NOT IN (1,2) OR length(r.name)=0;
                   """))
        {
            throw new InvalidDataException("Invalid document retention reference.");
        }

        List<DocumentDescriptor> retained = [];
        using SqliteCommand query =
            Command($"SELECT {Columns} FROM documents WHERE id IN (SELECT document FROM retention);");
        using SqliteDataReader rows = query.ExecuteReader();
        while (rows.Read())
        {
            string id = rows.GetString(0);
            if (!ArtifactStoreFiles.IsCanonicalHex(id, 64))
            {
                throw new InvalidDataException("Invalid retained document identity.");
            }

            retained.Add(ReadDescriptor(rows, new(id)));
        }

        return retained;
    }

    internal int Prune(string blob, SqliteTransaction tx) =>
        Execute("DELETE FROM documents WHERE blob=$blob;", tx, ("$blob", blob));

    internal int Delete(DocumentId id, SqliteTransaction tx) => Execute("""
                                                                        DELETE FROM documents WHERE id=$id AND NOT EXISTS(SELECT 1 FROM retention WHERE document=$id);
                                                                        """, tx, ("$id", id.Value));

    private bool Exists(string sql, params (string Name, object? Value)[] values)
    {
        using SqliteCommand command = Command(sql, null, values);
        return command.ExecuteScalar() is not null;
    }

    private int Execute(string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] values)
    {
        using SqliteCommand command = Command(sql, tx, values);
        return command.ExecuteNonQuery();
    }

    [SuppressMessage("Security", "CA2100", Justification =
        "All SQL text comes from fixed statements in Catalog. Identifiers and values flow through named parameters.")]
    private SqliteCommand Command(string sql, SqliteTransaction? tx = null,
        params (string Name, object? Value)[] values)
    {
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach ((string name, object? value) in values)
        {
            _ = command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    public void Dispose() => connection.Dispose();
}