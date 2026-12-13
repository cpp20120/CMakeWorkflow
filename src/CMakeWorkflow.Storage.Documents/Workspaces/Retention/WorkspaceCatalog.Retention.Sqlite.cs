using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public sealed partial class WorkspaceCatalog
{
    private const string RetentionSchema = """
                                           CREATE TABLE retention_commands(
                                               operation TEXT PRIMARY KEY, workspace TEXT NOT NULL REFERENCES workspaces(id),
                                               intent BLOB NOT NULL CHECK(length(intent) BETWEEN 8 AND 262144), intent_sha TEXT NOT NULL CHECK(length(intent_sha)=64),
                                               receipt BLOB NOT NULL CHECK(length(receipt) BETWEEN 8 AND 262144), receipt_sha TEXT NOT NULL CHECK(length(receipt_sha)=64),
                                               complete INTEGER NOT NULL CHECK(complete IN (0,1))
                                           ) STRICT;
                                           CREATE TABLE retention_policies(
                                               workspace TEXT NOT NULL REFERENCES workspaces(id), policy TEXT NOT NULL,
                                               revision INTEGER NOT NULL CHECK(revision>0), operation TEXT NOT NULL UNIQUE REFERENCES retention_commands(operation),
                                               PRIMARY KEY(workspace,policy,revision)
                                           ) STRICT;
                                           CREATE TABLE retention_activations(
                                               workspace TEXT NOT NULL, policy TEXT NOT NULL, revision INTEGER NOT NULL,
                                               operation TEXT NOT NULL UNIQUE REFERENCES retention_commands(operation), PRIMARY KEY(workspace,policy),
                                               FOREIGN KEY(workspace,policy,revision) REFERENCES retention_policies(workspace,policy,revision)
                                           ) STRICT;
                                           CREATE TABLE retention_holds(
                                               workspace TEXT NOT NULL REFERENCES workspaces(id), kind INTEGER NOT NULL CHECK(kind IN (1,2)), id TEXT NOT NULL,
                                               origin TEXT NOT NULL UNIQUE REFERENCES retention_commands(operation), head TEXT NOT NULL UNIQUE REFERENCES retention_commands(operation),
                                               PRIMARY KEY(workspace,kind,id)
                                           ) STRICT;
                                           PRAGMA user_version=2;
                                           """;

    public void UpgradeRetention(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using FileStream lease = OpenRetentionAuthorityLease();
        using SqliteConnection connection = Open(readOnly: false);
        using SqliteTransaction tx = connection.BeginTransaction(deferred: false);
        if (!HasRetentionSchema(connection, tx))
        {
            using SqliteCommand schema = Command(connection, tx, static sql => sql.CommandText = RetentionSchema);
            _ = schema.ExecuteNonQuery();
        }

        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private FileStream OpenRetentionAuthorityLease() =>
        Core.Persistence.DeploymentStorageLease.Open(DirectoryPath, exclusive: true);

    private static bool HasRetentionSchema(SqliteConnection connection, SqliteTransaction? tx)
    {
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = "PRAGMA user_version;");
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) is 2 or 3
            or 4 or 5;
    }

    private static void RequireRetentionSchema(SqliteConnection connection)
    {
        if (!HasRetentionSchema(connection, null))
        {
            throw new InvalidOperationException(
                "Run 'workspace retention migrate --offline' to enable the Workspace retention authority.");
        }
    }

    private sealed record RetentionCommandRow(
        RetentionIntent Intent,
        string IntentSha,
        RetentionReceiptData Data,
        string ReceiptSha,
        bool Complete)
    {
        internal RetentionMutationReceipt Receipt => new(Intent.Operation, Intent.Scope.Workspace, Intent.Kind,
            Intent.Id, Data.State, Data.Revision,
            new(Data.ActiveRevision), new(IntentSha), new(ReceiptSha), Data.Detail);
    }

    private static RetentionCommandRow? FindRetentionCommand(SqliteConnection connection, SqliteTransaction? tx,
        RetentionMutationId operation)
    {
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = """
            SELECT operation,workspace,intent,intent_sha,receipt,receipt_sha,complete
            FROM retention_commands WHERE operation=$operation;
            """, ("$operation", WorkspaceIdentity.Encode(operation.Value)));
        return ReadRetentionCommand(command);
    }

    private static RetentionCommandRow? ReadRetentionCommand(SqliteCommand command)
    {
        using SqliteDataReader row = command.ExecuteReader();
        return row.Read() ? ReadRetentionCommand(row, 0) : null;
    }

    private static RetentionCommandRow ReadRetentionCommand(SqliteDataReader row, int i, Action<long>? consume = null)
    {
        consume?.Invoke(row.GetBytes(i + 2, 0, null, 0, 0) + row.GetBytes(i + 4, 0, null, 0, 0));
        byte[] frame = (byte[])row.GetValue(i + 2);
        byte[] receipt = (byte[])row.GetValue(i + 4);
        string intentSha = WorkspaceIdentity.RequireDigest(row.GetString(i + 3));
        string receiptSha = WorkspaceIdentity.RequireDigest(row.GetString(i + 5));
        if (WorkspaceIdentity.Digest(frame) != intentSha || WorkspaceIdentity.Digest(receipt) != receiptSha)
        {
            throw new InvalidDataException("Workspace retention evidence failed its SHA-256 check.");
        }

        RetentionIntent intent = WorkspaceRetentionWire.ReadIntent(frame);
        if (WorkspaceIdentity.Encode(intent.Operation.Value) != row.GetString(i) ||
            WorkspaceIdentity.Encode(intent.Scope.Workspace.Value) != row.GetString(i + 1))
        {
            throw new InvalidDataException("Workspace retention intent differs from the authority's row identity.");
        }

        RetentionReceiptData data = WorkspaceRetentionWire.ReadReceipt(receipt, intentSha);
        bool complete = row.GetBoolean(i + 6);
        return complete == (data.State is RetentionObligationState.Effective or RetentionObligationState.Released
            or RetentionObligationState.Published or RetentionObligationState.Activated)
            ? new(intent, intentSha, data, receiptSha, complete)
            : throw new InvalidDataException(
                "Workspace retention receipt disagrees with the recorded completion phase.");
    }

    private static RetentionCommandRow InsertRetentionCommand(SqliteConnection connection, SqliteTransaction tx,
        RetentionIntent intent,
        byte[] frame, RetentionReceiptData receipt, bool complete)
    {
        string sha = WorkspaceIdentity.Digest(frame);
        byte[] receiptFrame = WorkspaceRetentionWire.EncodeReceipt(sha, receipt);
        string receiptSha = WorkspaceIdentity.Digest(receiptFrame);
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = """
                INSERT INTO retention_commands(operation,workspace,intent,intent_sha,receipt,receipt_sha,complete)
                VALUES($operation,$workspace,$intent,$sha,$receipt,$receiptSha,$complete);
                """, ("$operation", WorkspaceIdentity.Encode(intent.Operation.Value)),
            ("$workspace", WorkspaceIdentity.Encode(intent.Scope.Workspace.Value)),
            ("$intent", frame), ("$sha", sha), ("$receipt", receiptFrame), ("$receiptSha", receiptSha),
            ("$complete", complete));
        _ = command.ExecuteNonQuery();
        return new(intent, sha, receipt, receiptSha, complete);
    }

    private static RetentionCommandRow FinishRetentionCommand(SqliteConnection connection, SqliteTransaction tx,
        RetentionCommandRow row,
        RetentionReceiptData receipt, bool complete)
    {
        byte[] frame = WorkspaceRetentionWire.EncodeReceipt(row.IntentSha, receipt);
        string sha = WorkspaceIdentity.Digest(frame);
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = """
                UPDATE retention_commands SET receipt=$receipt,receipt_sha=$sha,complete=$complete
                WHERE operation=$operation AND intent_sha=$intent AND complete=0;
                """, ("$receipt", frame), ("$sha", sha), ("$complete", complete),
            ("$operation", WorkspaceIdentity.Encode(row.Intent.Operation.Value)), ("$intent", row.IntentSha));
        return command.ExecuteNonQuery() == 1
            ? row with { Data = receipt, ReceiptSha = sha, Complete = complete }
            : throw new InvalidOperationException("The retention command phase changed during reconciliation.");
    }

    private static (long Latest, long Active) ReadPolicyHead(SqliteConnection connection, SqliteTransaction tx,
        WorkspaceId workspace, Guid id)
    {
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = """
            SELECT COALESCE((SELECT MAX(revision) FROM retention_policies WHERE workspace=$workspace AND policy=$policy),0),
                   COALESCE((SELECT revision FROM retention_activations WHERE workspace=$workspace AND policy=$policy),0);
            """, ("$workspace", WorkspaceIdentity.Encode(workspace.Value)), ("$policy", WorkspaceIdentity.Encode(id)));
        using SqliteDataReader row = command.ExecuteReader();
        _ = row.Read();
        return (row.GetInt64(0), row.GetInt64(1));
    }

    private static void WritePolicyHead(SqliteConnection connection, SqliteTransaction tx, RetentionCommandRow row)
    {
        using SqliteCommand command = Command(connection, tx, sql =>
            {
                sql.CommandText = """
                                  INSERT INTO retention_policies(workspace,policy,revision,operation) VALUES($workspace,$policy,$revision,$operation);
                                  """;
                if (row.Intent.Kind == RetentionMutationKind.ActivatePolicy)
                {
                    sql.CommandText = """
                                      INSERT INTO retention_activations(workspace,policy,revision,operation) VALUES($workspace,$policy,$revision,$operation)
                                      ON CONFLICT(workspace,policy) DO UPDATE SET revision=excluded.revision,operation=excluded.operation;
                                      """;
                }
            }, ("$workspace", WorkspaceIdentity.Encode(row.Intent.Scope.Workspace.Value)),
            ("$policy", WorkspaceIdentity.Encode(row.Intent.Id)),
            ("$revision", row.Data.Revision), ("$operation", WorkspaceIdentity.Encode(row.Intent.Operation.Value)));
        _ = command.ExecuteNonQuery();
    }

    private static (RetentionCommandRow Origin, RetentionCommandRow Head)? ReadHold(SqliteConnection connection,
        SqliteTransaction? tx,
        WorkspaceId workspace, Guid id, int kind)
    {
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = """
                SELECT o.operation,o.workspace,o.intent,o.intent_sha,o.receipt,o.receipt_sha,o.complete,
                       h.operation,h.workspace,h.intent,h.intent_sha,h.receipt,h.receipt_sha,h.complete
                FROM retention_holds r JOIN retention_commands o ON o.operation=r.origin JOIN retention_commands h ON h.operation=r.head
                WHERE r.workspace=$workspace AND r.kind=$kind AND r.id=$id;
                """, ("$workspace", WorkspaceIdentity.Encode(workspace.Value)), ("$kind", kind),
            ("$id", WorkspaceIdentity.Encode(id)));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? ReadHoldRows(reader, workspace, kind, id) : null;
    }

    private static (RetentionCommandRow Origin, RetentionCommandRow Head) ReadHoldRows(SqliteDataReader reader,
        WorkspaceId workspace, int kind,
        Guid id, Action<long>? consume = null)
    {
        RetentionCommandRow origin = ReadRetentionCommand(reader, 0, consume);
        RetentionCommandRow head = ReadRetentionCommand(reader, 7, consume);
        return origin.Intent.Scope.Workspace == workspace && head.Intent.Scope.Workspace == workspace &&
               origin.Intent.Id == id && head.Intent.Id == id && head.Data.Acquisition == origin.Intent.Operation &&
               origin.Intent.Kind == (kind == 1 ? RetentionMutationKind.AddPin : RetentionMutationKind.AcquireLease) &&
               HoldKind(head.Intent.Kind) == kind && origin.Intent.Owner == head.Intent.Owner
            ? (origin, head)
            : throw new InvalidDataException("Retention hold index differs from its canonical evidence.");
    }

    private static void WriteHoldHead(SqliteConnection connection, SqliteTransaction tx, RetentionCommandRow row)
    {
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = """
                INSERT INTO retention_holds(workspace,kind,id,origin,head) VALUES($workspace,$kind,$id,$origin,$head)
                ON CONFLICT(workspace,kind,id) DO UPDATE SET head=excluded.head;
                """, ("$workspace", WorkspaceIdentity.Encode(row.Intent.Scope.Workspace.Value)),
            ("$kind", HoldKind(row.Intent.Kind)),
            ("$id", WorkspaceIdentity.Encode(row.Intent.Id)),
            ("$origin", WorkspaceIdentity.Encode(row.Data.Acquisition.Value)),
            ("$head", WorkspaceIdentity.Encode(row.Intent.Operation.Value)));
        _ = command.ExecuteNonQuery();
    }

    private static WorkspaceStorageDomain FindBoundRetentionDomain(SqliteConnection connection, SqliteTransaction? tx,
        WorkspaceId workspace, StorageDomainId id)
    {
        return ReadBindings(connection, tx, workspace).FirstOrDefault(binding => binding.Domain.Id == id)?.Domain ??
               throw new InvalidOperationException(
                   "The resource domain is outside the Workspace's registered storage scope.");
    }
}