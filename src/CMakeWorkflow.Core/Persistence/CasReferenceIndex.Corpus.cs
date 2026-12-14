using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;

namespace CMakeWorkflow.Core.Persistence;

internal sealed partial class CasReferenceIndex
{
    internal sealed record CorpusRoot(string Inventory, Dictionary<string, long> Payloads);

    // Only the dedicated run-local corpus namespace opts into v2. An older
    // collector rejects this index rather than collecting unfamiliar roots.
    internal void EnableCorpusRoots()
    {
        if (corpusEnabled)
        {
            return;
        }

        using SqliteTransaction tx = connection.BeginTransaction();
        using SqliteCommand existing = Command(static x => x.CommandText =
            "SELECT (SELECT COUNT(*) FROM action_results)+(SELECT COUNT(*) FROM artifact_operations);");
        existing.Transaction = tx;
        if (existing.ExecuteScalar() is not 0L)
        {
            throw new InvalidDataException("Corpus CAS requires a dedicated empty reference index.");
        }

        using SqliteCommand schema = Command(static x => x.CommandText = """
                                                                         CREATE TABLE corpus_root(
                                                                             singleton INTEGER PRIMARY KEY CHECK(singleton=1),
                                                                             inventory TEXT NOT NULL CHECK(length(inventory)=64),
                                                                             payload_count INTEGER NOT NULL CHECK(payload_count BETWEEN 0 AND 16384),
                                                                             payload_set_sha256 TEXT NOT NULL CHECK(length(payload_set_sha256)=64)
                                                                         ) STRICT;
                                                                         CREATE TABLE corpus_payloads(
                                                                             blob TEXT PRIMARY KEY CHECK(length(blob)=64),
                                                                             size INTEGER NOT NULL CHECK(size>=0)
                                                                         ) STRICT, WITHOUT ROWID;
                                                                         PRAGMA user_version=2;
                                                                         """);
        schema.Transaction = tx;
        _ = schema.ExecuteNonQuery();
        tx.Commit();
        corpusEnabled = true;
    }

    internal CorpusRoot? ReadCorpusRoot()
    {
        if (!corpusEnabled)
        {
            throw new InvalidDataException("Missing corpus CAS reference index format.");
        }

        string? inventory = null;
        long count = 0;
        string? setDigest = null;
        using (SqliteCommand header = Command(static x =>
                   x.CommandText = "SELECT singleton,inventory,payload_count,payload_set_sha256 FROM corpus_root;"))
        using (SqliteDataReader row = header.ExecuteReader())
        {
            if (row.Read())
            {
                inventory = row.GetString(1);
                count = row.GetInt64(2);
                setDigest = row.GetString(3);
                if (row.GetInt64(0) != 1 || !ArtifactStoreFiles.IsCanonicalHex(inventory, 64) ||
                    count is < 0 or > 16384 || !ArtifactStoreFiles.IsCanonicalHex(setDigest, 64) || row.Read())
                {
                    throw new InvalidDataException("Invalid corpus retention root.");
                }
            }
        }

        Dictionary<string, long> payloads = new(StringComparer.Ordinal);
        using SqliteCommand sql = Command(static x => x.CommandText = "SELECT blob,size FROM corpus_payloads;");
        using SqliteDataReader rows = sql.ExecuteReader();
        while (rows.Read())
        {
            string blob = rows.GetString(0);
            long size = rows.GetInt64(1);
            if (!ArtifactStoreFiles.IsCanonicalHex(blob, 64) || size < 0 || payloads.Count >= count ||
                !payloads.TryAdd(blob, size))
            {
                throw new InvalidDataException("Invalid corpus payload retention reference.");
            }
        }

        return payloads.Count != count || (inventory is not null && setDigest != PayloadSetDigest(inventory, payloads))
            ? throw new InvalidDataException("Incomplete corpus retention root.")
            : inventory is null
                ? null
                : new(inventory, payloads);
    }

    internal void PublishCorpusRoot(string inventory, Dictionary<string, long> payloads, CancellationToken ct)
    {
        if (!ArtifactStoreFiles.IsCanonicalHex(inventory, 64) || payloads.Count > 16384 || payloads.Any(entry =>
                !ArtifactStoreFiles.IsCanonicalHex(entry.Key, 64) || entry.Value < 0))
        {
            throw new InvalidDataException("Invalid corpus publication identity.");
        }

        if (ReadCorpusRoot() is { } existing)
        {
            if (existing.Inventory != inventory || existing.Payloads.Count != payloads.Count || payloads.Any(entry =>
                    !existing.Payloads.TryGetValue(entry.Key, out long size) || size != entry.Value))
            {
                throw new InvalidDataException("Corpus CAS already retains a different immutable inventory.");
            }

            return;
        }

        using SqliteTransaction tx = connection.BeginTransaction();
        using SqliteCommand header = Command(static x => x.CommandText =
            "INSERT INTO corpus_root(singleton,inventory,payload_count,payload_set_sha256) VALUES(1,$inventory,$count,$digest);");
        header.Transaction = tx;
        _ = header.Parameters.AddWithValue("$inventory", inventory);
        _ = header.Parameters.AddWithValue("$count", payloads.Count);
        _ = header.Parameters.AddWithValue("$digest", PayloadSetDigest(inventory, payloads));
        _ = header.ExecuteNonQuery();
        using SqliteCommand sql = Command(static x =>
            x.CommandText = "INSERT INTO corpus_payloads(blob,size) VALUES($blob,$size);");
        sql.Transaction = tx;
        SqliteParameter blob = sql.Parameters.Add("$blob", SqliteType.Text);
        SqliteParameter sizeParameter = sql.Parameters.Add("$size", SqliteType.Integer);
        foreach ((string digest, long size) in payloads)
        {
            ct.ThrowIfCancellationRequested();
            blob.Value = digest;
            sizeParameter.Value = size;
            _ = sql.ExecuteNonQuery();
        }

        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private static string PayloadSetDigest(string inventory, Dictionary<string, long> payloads)
    {
        using MemoryStream bytes = new();
        using (BinaryWriter writer = new(bytes, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("cmwf-corpus-payload-set-v1");
            writer.Write(inventory);
            writer.Write(payloads.Count);
            foreach ((string digest, long size) in payloads.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                writer.Write(digest);
                writer.Write(size);
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
    }
}