using System.Collections.Immutable;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using Microsoft.Data.Sqlite;
using Wire = Capnp.Generated.WorkspaceLifecycle;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public enum WorkspaceLifecycleState
{
    Active,
    Retired
}

public enum WorkspaceLifecycleKind
{
    None,
    Archive,
    Restore,
    Retirement
}

public sealed record WorkspaceLifecycleStatus(
    WorkspaceDescriptor Workspace,
    WorkspaceLifecycleState State,
    Guid? PendingOperation,
    string? RetirementArchiveSha256);

public sealed record WorkspaceLifecycleReceipt(
    Guid Operation,
    WorkspaceId Workspace,
    WorkspaceLifecycleKind Kind,
    string PlanSha256,
    WorkspaceRevision Revision,
    WorkspaceLifecycleState State,
    string ReceiptSha256);

internal sealed record WorkspaceLifecycleIntent(
    Guid Operation,
    Guid Catalog,
    WorkspaceId Workspace,
    WorkspaceRevision Revision,
    WorkspaceLifecycleState State,
    WorkspaceLifecycleKind Kind,
    string ArchiveSha256,
    string PlanSha256);

internal sealed record WorkspaceLifecycleRecord(
    WorkspaceLifecycleIntent Intent,
    byte[] Frame,
    WorkspaceLifecycleReceipt? Receipt);

internal sealed record WorkspaceLifecycleEvidence(string Document, string Blob, long Length);

public sealed partial class WorkspaceCatalog
{
    internal const int MaximumLifecycleFrame = 16 * 1024 * 1024;

    private const string LifecycleSchema = """
                                           CREATE TABLE workspace_lifecycle(
                                               operation TEXT PRIMARY KEY, workspace TEXT NOT NULL REFERENCES workspaces(id),
                                               kind INTEGER NOT NULL CHECK(kind BETWEEN 1 AND 3), expected INTEGER NOT NULL CHECK(expected>0),
                                               state INTEGER NOT NULL CHECK(state IN (0,1)), archive TEXT NOT NULL CHECK(length(archive)=64),
                                               sha TEXT NOT NULL CHECK(length(sha)=64), frame BLOB NOT NULL CHECK(length(frame) BETWEEN 8 AND 16777216),
                                               result_revision INTEGER, receipt BLOB CHECK(length(receipt) BETWEEN 8 AND 1024),
                                               CHECK((result_revision IS NULL)=(receipt IS NULL))
                                           ) STRICT;
                                           CREATE UNIQUE INDEX workspace_lifecycle_pending ON workspace_lifecycle(workspace) WHERE receipt IS NULL;
                                           CREATE UNIQUE INDEX workspace_lifecycle_revision ON workspace_lifecycle(workspace,result_revision) WHERE kind<>1;
                                           PRAGMA user_version=5;
                                           """;

    public void UpgradeLifecycle(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using FileStream lease = OpenRetentionAuthorityLease();
        using SqliteConnection connection = Open(readOnly: false);
        using SqliteTransaction tx = connection.BeginTransaction(deferred: false);
        if (!HasExecutionSchema(connection, tx))
        {
            throw new InvalidOperationException(
                "Run the offline collection execution migration before the Workspace lifecycle migration.");
        }

        if (!HasLifecycleSchema(connection, tx))
        {
            using SqliteCommand schema = Command(connection, tx, static sql => sql.CommandText = LifecycleSchema);
            _ = schema.ExecuteNonQuery();
        }

        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    public WorkspaceLifecycleStatus InspectLifecycle(WorkspaceId workspace)
    {
        using SqliteConnection connection = Open(readOnly: true);
        using SqliteTransaction tx = BeginRead(connection);
        return ReadLifecycleStatus(connection, tx, workspace);
    }

    public WorkspaceLifecycleReceipt InspectLifecycleReceipt(Guid operation) =>
        ReadLifecycleOperation(operation)?.Receipt ??
        throw new KeyNotFoundException("Workspace lifecycle operation has no terminal receipt.");

    internal WorkspaceLifecycleRecord? ReadLifecycleOperation(Guid operation, bool recover = false)
    {
        using FileStream? lease = recover ? OpenRetentionAuthorityLease() : null;
        using SqliteConnection connection = Open(readOnly: !recover || !File.Exists(database + "-journal"));
        return ReadLifecycleOperation(connection, null, operation);
    }

    internal void RequireLifecycleExternalPath(string path)
    {
        if (WorkspaceStorageProbe.Overlaps(DirectoryPath, path))
        {
            throw new InvalidOperationException("Lifecycle artifacts must be outside the Workspace Catalog.");
        }

        using SqliteConnection connection = Open(readOnly: true);
        using SqliteCommand query = Command(connection, null,
            static sql => sql.CommandText = "SELECT location FROM domains UNION SELECT location FROM deployments;");
        using SqliteDataReader row = query.ExecuteReader();
        while (row.Read())
        {
            if (WorkspaceStorageProbe.Overlaps(row.GetString(0), path))
            {
                throw new InvalidOperationException("Lifecycle artifacts overlap registered native storage.");
            }
        }
    }

    internal bool IsPublishedArchive(WorkspaceId workspace, string sha)
    {
        using SqliteConnection connection = Open(readOnly: true);
        RequireLifecycleSchema(connection, null);
        using SqliteCommand query = Command(connection, null, static sql => sql.CommandText = """
                SELECT operation FROM workspace_lifecycle WHERE workspace=$workspace AND kind=1 AND sha=$sha AND receipt IS NOT NULL LIMIT 1;
                """, ("$workspace", WorkspaceIdentity.Encode(workspace.Value)),
            ("$sha", WorkspaceIdentity.RequireDigest(sha)));
        return query.ExecuteScalar() is string operation &&
               ReadLifecycleOperation(connection, null, WorkspaceIdentity.Parse(operation))?.Receipt is not null;
    }

    internal async Task<WorkspaceLifecycleRecord> AdmitLifecycleAsync(WorkspaceLifecycleIntent intent, byte[] frame,
        CancellationToken ct)
    {
        using SqliteConnection connection = Open(readOnly: false);
        RequireLifecycleSchema(connection, null);
        await using SqliteTransaction tx =
            (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        WorkspaceLifecycleStatus current = ReadLifecycleStatus(connection, tx, intent.Workspace);
        if (ReadCatalogIdentity(connection, tx) != intent.Catalog || current.Workspace.Revision != intent.Revision ||
            current.State != intent.State ||
            current.PendingOperation is not null || WorkspaceIdentity.Digest(frame) != intent.PlanSha256 ||
            FindReceipt(connection, tx, WorkspaceIdentity.Encode(intent.Operation)) is not null)
        {
            throw new InvalidOperationException(
                "Workspace lifecycle plan is stale or another authority operation is pending.");
        }

        using SqliteCommand insert = Command(connection, tx, static sql => sql.CommandText = """
                INSERT INTO workspace_lifecycle(operation,workspace,kind,expected,state,archive,sha,frame)
                VALUES($operation,$workspace,$kind,$revision,$state,$archive,$sha,$frame);
                """, ("$operation", WorkspaceIdentity.Encode(intent.Operation)),
            ("$workspace", WorkspaceIdentity.Encode(intent.Workspace.Value)),
            ("$kind", (int)intent.Kind), ("$revision", intent.Revision.Value), ("$state", (int)intent.State),
            ("$archive", WorkspaceIdentity.RequireDigest(intent.ArchiveSha256)), ("$sha", intent.PlanSha256),
            ("$frame", frame));
        _ = await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await HitLifecycleAsync("before-intent", ct).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await HitLifecycleAsync("after-intent", ct).ConfigureAwait(false);
        return new(intent, frame, null);
    }

    internal async Task<WorkspaceLifecycleReceipt> CompleteLifecycleAsync(WorkspaceLifecycleRecord record,
        CancellationToken ct)
    {
        WorkspaceLifecycleIntent intent = record.Intent;
        using SqliteConnection connection = Open(readOnly: false);
        await using SqliteTransaction tx =
            (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        WorkspaceLifecycleStatus before = ReadLifecycleStatus(connection, tx, intent.Workspace);
        if (before.PendingOperation != intent.Operation || before.Workspace.Revision != intent.Revision ||
            before.State != intent.State)
        {
            throw new InvalidOperationException("Workspace lifecycle admission changed while fenced.");
        }

        WorkspaceLifecycleReceipt receipt = LifecycleOutcome(intent);
        byte[] frame = EncodeLifecycleReceipt(receipt);
        if (intent.Kind != WorkspaceLifecycleKind.Archive)
        {
            using SqliteCommand update = Command(connection, tx, static sql => sql.CommandText = """
                    UPDATE workspaces SET revision=$revision WHERE id=$workspace AND revision=$expected;
                    """, ("$workspace", WorkspaceIdentity.Encode(intent.Workspace.Value)),
                ("$revision", receipt.Revision.Value),
                ("$expected", intent.Revision.Value));
            if (await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            {
                throw new InvalidOperationException("Workspace lifetime revision changed.");
            }
        }

        using SqliteCommand complete = Command(connection, tx, static sql => sql.CommandText = """
                UPDATE workspace_lifecycle SET result_revision=$revision,receipt=$frame WHERE operation=$operation AND receipt IS NULL;
                """, ("$revision", receipt.Revision.Value), ("$frame", frame),
            ("$operation", WorkspaceIdentity.Encode(intent.Operation)));
        if (await complete.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Workspace lifecycle receipt was already written.");
        }

        await HitLifecycleAsync("before-receipt", ct).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await HitLifecycleAsync("after-receipt", ct).ConfigureAwait(false);
        return receipt with { ReceiptSha256 = WorkspaceIdentity.Digest(frame) };
    }

    internal Task HitLifecycleAsync(string stage, CancellationToken ct) => HitAsync("workspace-lifecycle-" + stage, ct);

    internal void RequireNoPendingCollection(WorkspaceId workspace)
    {
        using SqliteConnection connection = Open(readOnly: true);
        using SqliteCommand query = Command(connection, null,
            static sql => sql.CommandText = "SELECT operation FROM collection_executions LIMIT 8193;");
        using SqliteDataReader row = query.ExecuteReader();
        List<CollectionExecutionId> ids = [];
        while (row.Read())
        {
            ids.Add(new(WorkspaceIdentity.Parse(row.GetString(0))));
        }

        row.Close();
        if (ids.Count > 8192 || ids.Any(id => ReadExecution(connection, id) is { } execution &&
                                              execution.Receipt.RecoveryRequired &&
                                              execution.Plan.Scope.Workspaces.Contains(workspace)))
        {
            throw new InvalidOperationException("Workspace has unresolved collection execution authority.");
        }
    }

    internal ImmutableArray<WorkspaceLifecycleEvidence> ReadLifecycleEvidence(WorkspaceId workspace,
        CancellationToken ct)
    {
        using SqliteConnection connection = Open(readOnly: true);
        using SqliteCommand query = Command(connection, null, static sql => sql.CommandText = """
            SELECT descriptor FROM mutations WHERE workspace=$workspace
            UNION SELECT plan FROM mutations WHERE workspace=$workspace AND plan IS NOT NULL
            UNION SELECT receipt FROM mutations WHERE workspace=$workspace ORDER BY 1 LIMIT 16385;
            """, ("$workspace", WorkspaceIdentity.Encode(workspace.Value)));
        using SqliteDataReader row = query.ExecuteReader();
        using Catalog documents = new(Path.Combine(evidence, "documents.sqlite"), Catalog.WorkspaceEvidenceVersion,
            graphReadOnly: true);
        ImmutableArray<WorkspaceLifecycleEvidence>.Builder result =
            ImmutableArray.CreateBuilder<WorkspaceLifecycleEvidence>();
        while (row.Read())
        {
            ct.ThrowIfCancellationRequested();
            DocumentId id = new(WorkspaceIdentity.RequireDigest(row.GetString(0)));
            if (result.Count == 16_384 || documents.Find(id) is not { } descriptor)
            {
                throw new InvalidDataException("Workspace has incomplete or excessive historical evidence.");
            }

            result.Add(new(id.Value, descriptor.Blob.Value, descriptor.StoredLength));
        }

        return result.ToImmutable();
    }

    internal string LifecycleHistoryDigest(WorkspaceId workspace, CancellationToken ct)
    {
        using SqliteConnection connection = Open(readOnly: true);
        using SqliteCommand query = Command(connection, null, static sql => sql.CommandText = """
            SELECT operation,revision,intent,descriptor,coalesce(plan,''),receipt FROM mutations WHERE workspace=$workspace ORDER BY revision;
            """, ("$workspace", WorkspaceIdentity.Encode(workspace.Value)));
        using SqliteDataReader row = query.ExecuteReader();
        using ReferenceObservationIdentity.CanonicalHash hash = new(ct);
        hash.Text("cmwf-workspace-lifecycle-history-v1");
        while (row.Read())
        {
            ct.ThrowIfCancellationRequested();
            hash.Text(row.GetString(0));
            hash.Number(row.GetInt64(1));
            hash.Text(row.GetString(2));
            hash.Text(row.GetString(3));
            hash.Text(row.GetString(4));
            hash.Text(row.GetString(5));
        }

        return Convert.ToHexStringLower(hash.Finish());
    }

    private static WorkspaceLifecycleStatus ReadLifecycleStatus(SqliteConnection connection, SqliteTransaction? tx,
        WorkspaceId id)
    {
        WorkspaceDescriptor descriptor = ReadWorkspace(connection, tx, id);
        if (!HasLifecycleSchema(connection, tx))
        {
            return new(descriptor, WorkspaceLifecycleState.Active, null, null);
        }

        using SqliteCommand query = Command(connection, tx, static sql => sql.CommandText = """
            SELECT operation,kind,archive,receipt IS NULL FROM workspace_lifecycle WHERE workspace=$workspace
            AND (receipt IS NULL OR kind<>1) ORDER BY result_revision IS NOT NULL,result_revision DESC LIMIT 2;
            """, ("$workspace", WorkspaceIdentity.Encode(id.Value)));
        using SqliteDataReader row = query.ExecuteReader();
        Guid? pending = null;
        bool available = row.Read();
        if (available && row.GetBoolean(3))
        {
            pending = WorkspaceIdentity.Parse(row.GetString(0));
            available = row.Read();
        }

        string? retired = available ? TryReadRetirement(row) : null;
        return new(descriptor, retired is null ? WorkspaceLifecycleState.Active : WorkspaceLifecycleState.Retired,
            pending, retired);

        static string? TryReadRetirement(SqliteDataReader row) =>
            row.GetInt32(1) == (int)WorkspaceLifecycleKind.Retirement && !row.GetBoolean(3)
                ? WorkspaceIdentity.RequireDigest(row.GetString(2))
                : null;
    }

    private static WorkspaceLifecycleRecord? ReadLifecycleOperation(SqliteConnection connection, SqliteTransaction? tx,
        Guid operation)
    {
        RequireLifecycleSchema(connection, tx);
        Guid catalog = ReadCatalogIdentity(connection, tx);
        using SqliteCommand query = Command(connection, tx, static sql => sql.CommandText = """
            SELECT workspace,kind,expected,state,archive,sha,frame,result_revision,receipt FROM workspace_lifecycle WHERE operation=$operation;
            """, ("$operation", WorkspaceIdentity.Encode(operation)));
        using SqliteDataReader row = query.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }

        WorkspaceLifecycleIntent intent = new(operation, catalog, new(WorkspaceIdentity.Parse(row.GetString(0))),
            new(row.GetInt64(2)), (WorkspaceLifecycleState)row.GetInt32(3), (WorkspaceLifecycleKind)row.GetInt32(1),
            WorkspaceIdentity.RequireDigest(row.GetString(4)), WorkspaceIdentity.RequireDigest(row.GetString(5)));
        byte[] frame = (byte[])row.GetValue(6);
        if (WorkspaceIdentity.Digest(frame) != intent.PlanSha256)
        {
            throw new InvalidDataException("Workspace lifecycle intent integrity failed.");
        }

        if (row.IsDBNull(8))
        {
            return new(intent, frame, null);
        }

        WorkspaceLifecycleReceipt receipt = LifecycleOutcome(intent);
        byte[] bytes = (byte[])row.GetValue(8);
        return row.GetInt64(7) == receipt.Revision.Value &&
               bytes.AsSpan().SequenceEqual(EncodeLifecycleReceipt(receipt))
            ? new(intent, frame, receipt with { ReceiptSha256 = WorkspaceIdentity.Digest(bytes) })
            : throw new InvalidDataException("Workspace lifecycle receipt integrity failed.");
    }

    private static WorkspaceLifecycleReceipt LifecycleOutcome(WorkspaceLifecycleIntent intent)
    {
        WorkspaceRevision revised = intent.Kind == WorkspaceLifecycleKind.Archive
            ? intent.Revision
            : new(checked(intent.Revision.Value + 1));
        WorkspaceLifecycleState state = intent.Kind == WorkspaceLifecycleKind.Retirement
            ? WorkspaceLifecycleState.Retired
            : WorkspaceLifecycleState.Active;
        return new(intent.Operation, intent.Workspace, intent.Kind, intent.PlanSha256, revised, state, "");
    }

    private static byte[] EncodeLifecycleReceipt(WorkspaceLifecycleReceipt receipt)
    {
        MessageBuilder message = new(MessageLimits.Default);
        Wire.LifecycleReceipt.Builder root = Wire.LifecycleReceipt.InitRoot(message);
        root.SetVersion(1);
        root.SetOperation(WorkspaceIdentity.Encode(receipt.Operation));
        root.SetWorkspace(WorkspaceIdentity.Encode(receipt.Workspace.Value));
        root.SetPlan(receipt.PlanSha256);
        root.SetRevision(receipt.Revision.Value);
        root.SetKind((ushort)receipt.Kind);
        root.SetState((ushort)receipt.State);
        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    private static bool HasLifecycleSchema(SqliteConnection connection, SqliteTransaction? tx)
    {
        using SqliteCommand query = Command(connection, tx, static sql => sql.CommandText = "PRAGMA user_version;");
        return query.ExecuteScalar() is 5L;
    }

    private static void RequireLifecycleSchema(SqliteConnection connection, SqliteTransaction? tx)
    {
        if (!HasLifecycleSchema(connection, tx))
        {
            throw new InvalidOperationException("Run 'workspace lifecycle migrate --offline' first.");
        }
    }

    private static void RequireActiveLifecycle(SqliteConnection connection, SqliteTransaction tx, WorkspaceId id)
    {
        WorkspaceLifecycleStatus state = ReadLifecycleStatus(connection, tx, id);
        if (state.State != WorkspaceLifecycleState.Active || state.PendingOperation is not null)
        {
            throw new InvalidOperationException("Workspace is retired or has a pending lifecycle operation.");
        }
    }

    private static ImmutableArray<long> ReadLifecycleRevisions(SqliteConnection connection, SqliteTransaction tx,
        WorkspaceId id)
    {
        if (!HasLifecycleSchema(connection, tx))
        {
            return [];
        }

        using SqliteCommand query = Command(connection, tx, static sql => sql.CommandText = """
            SELECT operation FROM workspace_lifecycle WHERE workspace=$workspace AND kind<>1 AND receipt IS NOT NULL ORDER BY result_revision;
            """, ("$workspace", WorkspaceIdentity.Encode(id.Value)));
        using SqliteDataReader row = query.ExecuteReader();
        List<Guid> ids = [];
        while (row.Read())
        {
            ids.Add(WorkspaceIdentity.Parse(row.GetString(0)));
        }

        row.Close();
        return [.. ids.Select(operation => ReadLifecycleOperation(connection, tx, operation)!.Receipt!.Revision.Value)];
    }
}