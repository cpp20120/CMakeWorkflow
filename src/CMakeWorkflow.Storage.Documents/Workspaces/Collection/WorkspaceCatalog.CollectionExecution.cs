using System.Globalization;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents.Workspaces;

public sealed partial class WorkspaceCatalog
{
    private const string CollectionExecutionSchema = """
                                                     CREATE TABLE collection_executions(
                                                         operation TEXT PRIMARY KEY, plan TEXT NOT NULL UNIQUE REFERENCES collection_plans(sha),
                                                         intent BLOB NOT NULL CHECK(length(intent) BETWEEN 8 AND 2097152), intent_sha TEXT NOT NULL CHECK(length(intent_sha)=64),
                                                         progress BLOB NOT NULL CHECK(length(progress) BETWEEN 8 AND 1024), progress_sha TEXT NOT NULL CHECK(length(progress_sha)=64)
                                                     ) STRICT;
                                                     CREATE TABLE collection_execution_units(
                                                         operation TEXT NOT NULL REFERENCES collection_executions(operation), position INTEGER NOT NULL CHECK(position>=0),
                                                         intent BLOB NOT NULL CHECK(length(intent) BETWEEN 8 AND 1024), receipt BLOB CHECK(length(receipt) BETWEEN 8 AND 1024),
                                                         PRIMARY KEY(operation,position)
                                                     ) STRICT;
                                                     PRAGMA user_version=4;
                                                     """;

    public void UpgradeCollectionExecution(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using FileStream lease = OpenRetentionAuthorityLease();
        using SqliteConnection connection = Open(readOnly: false);
        using SqliteTransaction tx = connection.BeginTransaction(deferred: false);
        if (!HasCollectionSchema(connection, tx))
        {
            throw new InvalidOperationException(
                "Run the offline collection plan migration before the execution migration.");
        }

        if (!HasExecutionSchema(connection, tx))
        {
            using SqliteCommand schema = Command(connection, tx,
                static sql => sql.CommandText = CollectionExecutionSchema);
            _ = schema.ExecuteNonQuery();
        }

        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    public CollectionExecutionReceipt InspectCollectionExecution(CollectionExecutionId id) =>
        ReadCollectionExecution(id)?.Receipt ?? throw new KeyNotFoundException("Collection execution is not admitted.");

    public CollectionUnitReceipt InspectCollectionExecutionUnit(CollectionExecutionId id, int position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        using SqliteConnection connection = Open(readOnly: true);
        RequireExecutionSchema(connection, null);
        CollectionExecutionRecord execution = ReadExecution(connection, id) ??
                                              throw new KeyNotFoundException("Collection execution is not admitted.");
        if (position >= execution.Progress.Position)
        {
            throw new KeyNotFoundException("Collection unit has no completed receipt.");
        }

        using SqliteCommand command = Command(connection, null, static sql => sql.CommandText = """
            SELECT receipt FROM collection_execution_units WHERE operation=$operation AND position=$position;
            """, ("$operation", WorkspaceIdentity.Encode(id.Value)), ("$position", position));
        byte[] receipt = command.ExecuteScalar() as byte[] ??
                         throw new InvalidDataException("A completed collection unit receipt is absent.");
        CollectionExecutionProgress evidence =
            CollectionExecutionWire.DecodeProgress(receipt, execution.IntentSha256, execution.Plan.Effects.Length);
        return evidence.Position == position + 1 && evidence.Phase == CollectionUnitProgress.Pending &&
               evidence.State == CollectionExecutionState.Executing
            ? new(position, WorkspaceIdentity.Digest(receipt), execution.Plan.Effects[position].Unit)
            : throw new InvalidDataException("Collection unit receipt disagrees with the approved effect.");
    }

    internal CollectionExecutionRecord? ReadCollectionExecution(CollectionExecutionId id, bool recover = false)
    {
        using FileStream? lease = recover ? OpenRetentionAuthorityLease() : null;
        using SqliteConnection connection = Open(readOnly: !recover || !File.Exists(database + "-journal"));
        RequireExecutionSchema(connection, null);
        return ReadExecution(connection, id);
    }

    internal async Task<CollectionExecutionRecord> AdmitCollectionExecutionAsync(CollectionPlan plan,
        CollectionExecutionIntent intent,
        CancellationToken ct)
    {
        CollectionExecutionRequest request = intent.Request;
        byte[] frame = CollectionExecutionWire.Encode(intent);
        string intentSha = WorkspaceIdentity.Digest(frame);
        CollectionExecutionProgress progress = new(0, CollectionUnitProgress.Pending,
            CollectionExecutionState.Admitted);
        byte[] progressFrame = CollectionExecutionWire.Encode(intentSha, progress);
        string progressSha = WorkspaceIdentity.Digest(progressFrame);
        using SqliteConnection connection = Open(readOnly: false);
        RequireExecutionSchema(connection, null);
        await using SqliteTransaction tx =
            (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        CollectionReceipt? approval = FindCollectionReceipt(connection, tx, request.Approval.Operation);
        if (approval != request.Approval || approval.Principal is null || approval.PlanSha256 != request.PlanSha256 ||
            approval.Catalog != plan.Catalog || intent.Proof.Units.Length != plan.Effects.Length ||
            ReadCollectionFrame(connection, tx, request.PlanSha256) is not { } registered ||
            !registered.AsSpan().SequenceEqual(plan.Encode()))
        {
            throw new InvalidDataException("Execution requires the exact published plan and review approval.");
        }

        foreach (CollectionWorkspaceRevision workspace in plan.Workspaces)
        {
            RequireActiveLifecycle(connection, tx, workspace.Id);
            if (ReadWorkspace(connection, tx, workspace.Id).Revision != workspace.Revision)
            {
                throw new InvalidOperationException("Collection execution Workspace revision changed.");
            }
        }

        using SqliteCommand insert = Command(connection, tx, static sql => sql.CommandText = """
                INSERT INTO collection_executions(operation,plan,intent,intent_sha,progress,progress_sha)
                VALUES($operation,$plan,$intent,$intentSha,$progress,$progressSha)
                ON CONFLICT DO NOTHING;
                """, ("$operation", WorkspaceIdentity.Encode(request.Id.Value)), ("$plan", request.PlanSha256),
            ("$intent", frame), ("$intentSha", intentSha), ("$progress", progressFrame), ("$progressSha", progressSha));
        if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("The execution operation or reviewed plan is already admitted.");
        }

        await HitAsync("collection-execution-before-admission", ct).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await HitAsync("collection-execution-after-admission", ct).ConfigureAwait(false);
        return new(intent, intentSha, progress, progressSha, plan);
    }

    internal async Task<CollectionExecutionRecord> UpdateCollectionExecutionAsync(CollectionExecutionRecord current,
        CollectionExecutionProgress progress, string boundary, CancellationToken ct)
    {
        if (!current.Progress.CanTransitionTo(progress, current.Plan.Effects.Length))
        {
            throw new InvalidOperationException("The collection execution state transition is invalid.");
        }

        byte[] frame = CollectionExecutionWire.Encode(current.IntentSha256, progress);
        string sha = WorkspaceIdentity.Digest(frame);
        string operation = WorkspaceIdentity.Encode(current.Intent.Request.Id.Value);
        using SqliteConnection connection = Open(readOnly: false);
        await using SqliteTransaction tx =
            (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        using SqliteCommand update = Command(connection, tx, static sql => sql.CommandText = """
                UPDATE collection_executions SET progress=$progress,progress_sha=$sha
                WHERE operation=$operation AND intent_sha=$intent AND progress_sha=$previous;
                """, ("$progress", frame), ("$sha", sha), ("$operation", operation),
            ("$intent", current.IntentSha256), ("$previous", current.ProgressSha256));
        if (await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Collection execution progress changed while fenced.");
        }

        if (current.Progress.Phase == CollectionUnitProgress.Pending &&
            progress.Phase == CollectionUnitProgress.IntentCommitted)
        {
            using SqliteCommand unit = Command(connection, tx, static sql => sql.CommandText = """
                INSERT INTO collection_execution_units(operation,position,intent) VALUES($operation,$position,$frame);
                """, ("$operation", operation), ("$position", progress.Position), ("$frame", frame));
            _ = await unit.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else if (progress.Position != current.Progress.Position)
        {
            using SqliteCommand unit = Command(connection, tx, static sql => sql.CommandText = """
                UPDATE collection_execution_units SET receipt=$frame WHERE operation=$operation AND position=$position AND receipt IS NULL;
                """, ("$operation", operation), ("$position", current.Progress.Position), ("$frame", frame));
            if (await unit.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            {
                throw new InvalidDataException("Collection unit intent or receipt changed.");
            }
        }

        await HitAsync("collection-execution-before-" + boundary, ct).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        await HitAsync("collection-execution-after-" + boundary, ct).ConfigureAwait(false);
        return current with { Progress = progress, ProgressSha256 = sha };
    }

    internal Task HitCollectionExecutionAsync(string boundary, CancellationToken ct) =>
        HitAsync("collection-execution-" + boundary, ct);

    private static CollectionExecutionRecord? ReadExecution(SqliteConnection connection, CollectionExecutionId id)
    {
        using SqliteCommand command = Command(connection, null, static sql => sql.CommandText = """
            SELECT plan,intent,intent_sha,progress,progress_sha FROM collection_executions WHERE operation=$operation;
            """, ("$operation", WorkspaceIdentity.Encode(id.Value)));
        using SqliteDataReader row = command.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }

        string sha = WorkspaceIdentity.RequireDigest(row.GetString(0));
        byte[] intentFrame = (byte[])row.GetValue(1);
        string intentSha = WorkspaceIdentity.RequireDigest(row.GetString(2));
        byte[] progressFrame = (byte[])row.GetValue(3);
        string progressSha = WorkspaceIdentity.RequireDigest(row.GetString(4));
        row.Close();
        CollectionExecutionIntent intent = CollectionExecutionWire.DecodeIntent(intentFrame);
        CollectionReceipt? approval = FindCollectionReceipt(connection, null, intent.Request.Approval.Operation);
        if (intent.Request.Id != id || intent.Request.PlanSha256 != sha || approval != intent.Request.Approval ||
            WorkspaceIdentity.Digest(intentFrame) != intentSha ||
            WorkspaceIdentity.Digest(progressFrame) != progressSha)
        {
            throw new InvalidDataException("Collection execution authority evidence disagrees with the registry.");
        }

        CollectionPlan plan = CollectionPlan.Decode(ReadCollectionFrame(connection, null, sha) ??
                                                    throw new InvalidDataException(
                                                        "Approved collection plan is absent."));
        return intent.Proof.Units.Length == plan.Effects.Length && plan.Catalog == approval.Catalog
            ? new(intent, intentSha,
                CollectionExecutionWire.DecodeProgress(progressFrame, intentSha, plan.Effects.Length), progressSha,
                plan)
            : throw new InvalidDataException("Collection execution proof does not match the approved plan.");
    }

    private static bool HasExecutionSchema(SqliteConnection connection, SqliteTransaction? tx)
    {
        using SqliteCommand command = Command(connection, tx, static sql => sql.CommandText = "PRAGMA user_version;");
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) is 4 or 5;
    }

    private static void RequireExecutionSchema(SqliteConnection connection, SqliteTransaction? tx)
    {
        if (!HasExecutionSchema(connection, tx))
        {
            throw new InvalidOperationException(
                "Run 'workspace gc execution migrate --offline' before applying a collection plan.");
        }
    }
}