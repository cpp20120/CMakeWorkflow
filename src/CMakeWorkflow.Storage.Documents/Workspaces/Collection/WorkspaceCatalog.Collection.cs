using System.Globalization;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public sealed record CollectionReceipt(
    Guid Operation,
    string PlanSha256,
    Guid Catalog,
    PrincipalId? Principal,
    string ReceiptSha256);

public sealed partial class WorkspaceCatalog
{
    private const string CollectionSchema = """
                                            CREATE TABLE collection_plans(
                                                sha TEXT PRIMARY KEY CHECK(length(sha)=64),
                                                frame BLOB NOT NULL CHECK(length(frame) BETWEEN 8 AND 16777216)
                                            ) STRICT;
                                            CREATE TABLE collection_receipts(
                                                operation TEXT PRIMARY KEY, sha TEXT NOT NULL REFERENCES collection_plans(sha),
                                                principal TEXT, receipt BLOB NOT NULL CHECK(length(receipt) BETWEEN 8 AND 1024)
                                            ) STRICT;
                                            CREATE INDEX collection_receipts_plan ON collection_receipts(sha,principal,operation);
                                            PRAGMA user_version=3;
                                            """;

    public void UpgradeCollection(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using FileStream lease = OpenRetentionAuthorityLease();
        using SqliteConnection connection = Open(readOnly: false);
        using SqliteTransaction tx = connection.BeginTransaction(deferred: false);
        if (!HasRetentionSchema(connection, tx))
        {
            throw new InvalidOperationException(
                "Run the offline Workspace retention migration before the collection migration.");
        }

        if (!HasCollectionSchema(connection, tx))
        {
            using SqliteCommand schema = Command(connection, tx, static sql => sql.CommandText = CollectionSchema);
            _ = schema.ExecuteNonQuery();
        }

        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private static bool HasCollectionSchema(SqliteConnection connection, SqliteTransaction? tx)
    {
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = "PRAGMA user_version;");
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) is 3 or 4 or 5;
    }

    private static void RequireCollectionSchema(SqliteConnection connection, SqliteTransaction? tx)
    {
        if (!HasCollectionSchema(connection, tx))
        {
            throw new InvalidOperationException(
                "Run 'workspace gc migrate --offline' to enable the collection plan registry.");
        }
    }

    public Task<CollectionReceipt> PublishCollectionPlanAsync(ReadOnlyMemory<byte> frame, Guid operation,
        CancellationToken ct = default) =>
        RecordCollectionAsync(frame, WorkspaceIdentity.Digest(frame.Span), operation, null, ct);

    public Task<CollectionReceipt> ApproveCollectionPlanAsync(ReadOnlyMemory<byte> frame, string expectedSha256,
        Guid operation,
        PrincipalId principal, CancellationToken ct = default) =>
        RecordCollectionAsync(frame, WorkspaceIdentity.RequireDigest(expectedSha256), operation, principal, ct);

    public byte[] ReadCollectionPlan(string sha256)
    {
        using SqliteConnection connection = Open(readOnly: true);
        RequireCollectionSchema(connection, null);
        return ReadCollectionFrame(connection, null, WorkspaceIdentity.RequireDigest(sha256)) ??
               throw new KeyNotFoundException("Collection plan is not published.");
    }

    public CollectionReceipt? FindCollectionReceipt(Guid operation)
    {
        using SqliteConnection connection = Open(readOnly: true);
        RequireCollectionSchema(connection, null);
        return FindCollectionReceipt(connection, null, operation);
    }

    internal CollectionReceipt? FindCollectionPublicationForReplay(Guid operation)
    {
        using FileStream lease = OpenRetentionAuthorityLease();
        // An interrupted registry write may require SQLite's normal rollback-journal recovery.
        using SqliteConnection connection = Open(readOnly: !File.Exists(database + "-journal"));
        RequireCollectionSchema(connection, null);
        return FindCollectionReceipt(connection, null, operation);
    }

    public CollectionReceipt? FindCollectionApproval(string sha256)
    {
        using SqliteConnection connection = Open(readOnly: true);
        RequireCollectionSchema(connection, null);
        using SqliteCommand command = Command(connection, null, static sql => sql.CommandText =
                "SELECT operation FROM collection_receipts WHERE sha=$sha AND principal IS NOT NULL ORDER BY operation LIMIT 1;",
            ("$sha", WorkspaceIdentity.RequireDigest(sha256)));
        return command.ExecuteScalar() is string operation
            ? FindCollectionReceipt(connection, null, WorkspaceIdentity.Parse(operation))
            : null;
    }

    internal async Task WithCollectionExportBoundaryAsync(string path, Func<Task> export)
    {
        using FileStream lease = OpenRetentionAuthorityLease();
        CheckCollectionExportPath(path);
        await export().ConfigureAwait(false);
    }

    private void CheckCollectionExportPath(string path)
    {
        if (!Directory.Exists(Path.GetDirectoryName(path)) || ContainsPath(DirectoryPath, path))
        {
            throw new IOException(
                "Collection plan export requires an existing directory outside Workspace authorities.");
        }

        using SqliteConnection connection = Open(readOnly: true);
        using SqliteCommand command = Command(connection, null, static sql => sql.CommandText =
            "SELECT location FROM domains UNION SELECT location FROM deployments;");
        using SqliteDataReader row = command.ExecuteReader();
        while (row.Read())
        {
            if (ContainsPath(row.GetString(0), path))
            {
                throw new IOException("Collection plan export must be outside registered target storage.");
            }
        }

        static bool ContainsPath(string directory, string output)
        {
            string relative = Path.GetRelativePath(directory, output);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                   !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }

    private async Task<CollectionReceipt> RecordCollectionAsync(ReadOnlyMemory<byte> frame, string expectedSha,
        Guid operation,
        PrincipalId? principal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Length is < 8 or > CollectionPlan.MaximumBytes)
        {
            throw new InvalidDataException("Collection plan exceeds the frame budget or is empty.");
        }

        byte[] immutableFrame = frame.ToArray();
        if (WorkspaceIdentity.Digest(immutableFrame) != expectedSha)
        {
            throw new InvalidDataException("Exact collection plan digest mismatch.");
        }

        CollectionPlan plan = CollectionPlan.Decode(immutableFrame);
        byte[] receipt = CollectionPlan.EncodeReceipt(operation, expectedSha, plan.Catalog, principal?.Value);
        string phase = principal is null ? "collection-publication" : "collection-approval";
        using FileStream lease = OpenRetentionAuthorityLease();
        using SqliteConnection connection = Open(readOnly: false);
        await using SqliteTransaction tx =
            (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        RequireCollectionSchema(connection, tx);
        if (ReadCatalogIdentity(connection, tx) != plan.Catalog)
        {
            throw new InvalidDataException("Collection plan belongs to another catalog.");
        }

        CollectionReceipt? previous = FindCollectionReceipt(connection, tx, operation);
        if (previous is not null)
        {
            return previous.PlanSha256 == expectedSha && previous.Principal == principal
                ? previous
                : throw new InvalidOperationException(
                    "Collection operation identity already records a different request.");
        }

        foreach (CollectionWorkspaceRevision workspace in plan.Workspaces)
        {
            RequireActiveLifecycle(connection, tx, workspace.Id);
            if (ReadWorkspace(connection, tx, workspace.Id).Revision != workspace.Revision)
            {
                throw new InvalidOperationException("Collection plan Workspace revision changed.");
            }
        }

        await HitAsync(phase + "-before-evidence", ct).ConfigureAwait(false);
        byte[]? published = ReadCollectionFrame(connection, tx, expectedSha);
        if (published is null)
        {
            if (principal is not null)
            {
                throw new InvalidOperationException("Publish the exact collection plan before approving it.");
            }

            using SqliteCommand publish = Command(connection, tx, static sql => sql.CommandText =
                    "INSERT INTO collection_plans(sha,frame) VALUES($sha,$frame);", ("$sha", expectedSha),
                ("$frame", immutableFrame));
            _ = await publish.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else if (!published.AsSpan().SequenceEqual(immutableFrame))
        {
            throw new InvalidDataException("Collection plan bytes disagree with the immutable registry.");
        }

        using SqliteCommand register = Command(connection, tx, static sql => sql.CommandText =
                "INSERT INTO collection_receipts(operation,sha,principal,receipt) VALUES($operation,$sha,$principal,$receipt);",
            ("$operation", WorkspaceIdentity.Encode(operation)), ("$sha", expectedSha),
            ("$principal", principal is null ? DBNull.Value : WorkspaceIdentity.Encode(principal.Value.Value)),
            ("$receipt", receipt));
        _ = await register.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await HitAsync(phase + "-after-evidence", ct).ConfigureAwait(false);
        await HitAsync(phase + "-before-commit", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await HitAsync(phase + "-after-commit", ct).ConfigureAwait(false);
        return new(operation, expectedSha, plan.Catalog, principal, WorkspaceIdentity.Digest(receipt));
    }

    private static byte[]? ReadCollectionFrame(SqliteConnection connection, SqliteTransaction? tx, string sha)
    {
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText =
                "SELECT frame FROM collection_plans WHERE sha=$sha AND length(frame) BETWEEN 8 AND 16777216;",
            ("$sha", sha));
        return command.ExecuteScalar() switch
        {
            byte[] bytes when WorkspaceIdentity.Digest(bytes) == sha => bytes,
            byte[] => throw new InvalidDataException("Stored collection plan digest mismatch."),
            _ => null
        };
    }

    private static CollectionReceipt? FindCollectionReceipt(SqliteConnection connection, SqliteTransaction? tx,
        Guid operation)
    {
        Guid catalog = ReadCatalogIdentity(connection, tx);
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText =
                "SELECT sha,principal,receipt FROM collection_receipts WHERE operation=$operation AND length(receipt) BETWEEN 8 AND 1024;",
            ("$operation", WorkspaceIdentity.Encode(operation)));
        using SqliteDataReader row = command.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }

        string sha = WorkspaceIdentity.RequireDigest(row.GetString(0));
        PrincipalId? principal = row.IsDBNull(1) ? null : new(WorkspaceIdentity.Parse(row.GetString(1)));
        byte[] bytes = (byte[])row.GetValue(2);
        return bytes.AsSpan().SequenceEqual(CollectionPlan.EncodeReceipt(operation, sha, catalog, principal?.Value))
            ? new(operation, sha, catalog, principal, WorkspaceIdentity.Digest(bytes))
            : throw new InvalidDataException("Stored collection receipt is not canonical.");
    }
}