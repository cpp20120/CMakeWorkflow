using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Core.Persistence;

internal static class IndexedArtifactStoreInitialization
{
    internal static void Initialize(ArtifactStoreFiles files)
    {
        string path = Path.Combine(files.Root, ArtifactStoreFiles.DocumentCatalogName);
        foreach (string candidate in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
        {
            ArtifactStoreFiles.RequireUnredirected(candidate);
        }

        SQLitePCL.Batteries.Init();
        using SqliteConnection database = new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        database.Open();
        using SqliteCommand sql = database.CreateCommand();
        sql.CommandText = "PRAGMA synchronous=FULL;";
        _ = sql.ExecuteNonQuery();
        sql.CommandText = "PRAGMA journal_mode=WAL;";
        if (sql.ExecuteScalar() is not string mode || !string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Document catalog requires SQLite WAL.");
        }

        sql.CommandText = "SELECT application_id, user_version FROM pragma_application_id, pragma_user_version;";
        long application;
        long version;
        using (SqliteDataReader row = sql.ExecuteReader())
        {
            _ = row.Read();
            application = row.GetInt64(0);
            version = row.GetInt64(1);
        }

        if (application != 0x434D5744 || version != 3)
        {
            sql.CommandText = "SELECT 1 FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' LIMIT 1;";
            if (application != 0 || version != 0 || sql.ExecuteScalar() is not null)
            {
                throw new InvalidDataException("Unrecognized document catalog during indexed CAS initialization.");
            }
            using SqliteTransaction transaction = database.BeginTransaction();
            sql.Transaction = transaction;
            sql.CommandText = DocumentCatalogSchema.Execution;
            _ = sql.ExecuteNonQuery();
            transaction.Commit();
        }

        using CasReferenceIndex index = new(files, initialize: true);
    }
}
