using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Sources;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

public sealed partial class DurableAcceptanceStore
{
    // The value identifies the workflow evidence contract, including operations
    // originating before 11 whose canonical frames were carried into epoch 11.
    private const string IncrementalUpgradeSchema = """
                                                    CREATE TABLE IF NOT EXISTS deployment_workflow_evidence (
                                                        operation_id TEXT PRIMARY KEY NOT NULL REFERENCES operation_finalizations(operation_id),
                                                        evidence_epoch INTEGER NOT NULL CHECK(evidence_epoch IN (11,12))
                                                    ) STRICT, WITHOUT ROWID;
                                                    CREATE TRIGGER IF NOT EXISTS deployment_workflow_evidence_no_update BEFORE UPDATE ON deployment_workflow_evidence
                                                    BEGIN SELECT raise(ABORT,'Historical workflow evidence format is immutable'); END;
                                                    CREATE TRIGGER IF NOT EXISTS deployment_workflow_evidence_no_delete BEFORE DELETE ON deployment_workflow_evidence
                                                    BEGIN SELECT raise(ABORT,'Historical workflow evidence format is immutable'); END;
                                                    CREATE TABLE IF NOT EXISTS deployment_incremental_upgrades (
                                                        target_epoch INTEGER PRIMARY KEY CHECK(target_epoch IN (12,13)),
                                                        source_epoch INTEGER NOT NULL CHECK(source_epoch=target_epoch-1),
                                                        approval TEXT NOT NULL CHECK(length(approval)=64)
                                                    ) STRICT;
                                                    """;

    private bool hasWorkflowEvidenceEpochs;

    private int WorkflowEvidenceEpoch(string operationId, SqliteTransaction? tx = null)
    {
        if (!hasWorkflowEvidenceEpochs)
        {
            return binaryLedgerVersion;
        }

        using SqliteCommand sql = connection.CreateCommand();
        sql.Transaction = tx;
        sql.CommandText = "SELECT evidence_epoch FROM deployment_workflow_evidence WHERE operation_id=$operation;";
        _ = sql.Parameters.AddWithValue("$operation", operationId);
        return sql.ExecuteScalar() switch
        {
            null => binaryLedgerVersion,
            long epoch when epoch is 11 or 12 && epoch < binaryLedgerVersion => (int)epoch,
            _ => throw new InvalidDataException("Invalid historical workflow evidence format.")
        };
    }

    private bool UsesWorkflowReceipts(string operationId, SqliteTransaction? tx = null) =>
        UsesIncrementalDispatch && GetDomainKind(operationId, tx) == "workflow" &&
        WorkflowEvidenceEpoch(operationId, tx) == IncrementalDispatchLedgerVersion;

    // A terminal-only offline snapshot never copies an unresolved dispatch claim.
    internal async Task VerifyDeploymentAsync(CancellationToken ct, string? externalHistory = null,
        bool externalSources = false)
    {
        if (NativeFormatEpoch is not (NativeProfileLedgerVersion or NativeSelectionLedgerVersion
            or NativeJsonAdmissionLedgerVersion or IncrementalCheckpointLedgerVersion
            or IncrementalDispatchLedgerVersion))
        {
            throw new InvalidDataException(
                "Deployment lifecycle supports native operation ledger epochs 9 through 13.");
        }

        CheckDatabase(connection);
        List<string> operations = [];
        using (SqliteCommand query = connection.CreateCommand())
        {
            query.CommandText = """
                                SELECT a.operation_id, f.run_directory, h.database_path
                                FROM accepted_workflows a
                                LEFT JOIN operation_finalizations f ON a.operation_id=f.operation_id
                                LEFT JOIN workflow_history_intents h ON a.operation_id=h.operation_id ORDER BY a.operation_id;
                                """;
            using System.Data.Common.DbDataReader rows = await query.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                if (await rows.IsDBNullAsync(1, ct))
                {
                    throw new InvalidOperationException(
                        "Deployment contains an operation without a durable finalization.");
                }

                RequireDeploymentPath(rows.GetString(1));
                if (!await rows.IsDBNullAsync(2, ct))
                {
                    string history = rows.GetString(2);
                    if (externalHistory is null || !string.Equals(externalHistory, history, StringComparison.Ordinal))
                    {
                        RequireDeploymentPath(history);
                    }
                    else if (!File.Exists(history))
                    {
                        throw new InvalidDataException("External History database is missing.");
                    }
                }

                operations.Add(rows.GetString(0));
            }
        }

        string root = WorkflowLedgerPath.Documents(workspace);
        if (Directory.Exists(root))
        {
            await DocumentStore.VerifyProductionRetentionAsync(root, ct);
        }

        foreach (string operation in operations)
        {
            ct.ThrowIfCancellationRequested();
            string[] selection = GetWorkflowSelection(operation);
            if (GetHistoryIndexStatus(operation) is { State: HistoryIndexState.Indexed, DatabasePath: { } historyPath })
            {
                IReadOnlyList<IndexedRunIdentity> historyRuns = IndexedHistoryRuns(operation);
                using HistoryStore history = new(historyPath, readOnly: true);
                if (historyRuns.Count == 0 ||
                    historyRuns.Any(run => !history.ContainsIndexedRun(run.RunId, run.SourceHash)))
                {
                    throw new InvalidDataException("Indexed History provenance differs from its operation receipt.");
                }
            }

            if (GetDomainKind(operation) == "process")
            {
                Finalization finalized = GetFinalization(operation) ??
                                         throw new InvalidDataException("Missing process finalization.");
                _ = ReadProcessPlan(operation);
                _ = ReadProcessCheckpoint(operation, finalized.RunDirectory, terminal: true);
                _ = ReadProcessCheckpoint(operation, finalized.RunDirectory);
                continue;
            }

            if (GetDomainKind(operation) != "workflow")
            {
                throw new InvalidDataException("Unsupported deployment operation domain.");
            }

            AcceptedWorkflow accepted = Get(operation) ?? throw new InvalidDataException("Missing accepted operation.");
            BinaryWorkflowInput input = ReadBinaryInput(operation) ??
                                        throw new InvalidDataException("Missing native accepted workflow input.");
            if (!string.Equals(input.ManifestSha256, accepted.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Retained workflow input digest differs from admission.");
            }

            RequireDeploymentPath(input.ResultsDirectory, requirePresent: false);
            DocumentStore documents = DocumentStore.OpenExistingReportStore(root);
            using DocumentSession verified = await documents.OpenAsync(input.Document.Id, ct: ct);
            if (verified.Descriptor != input.Document)
            {
                throw new InvalidDataException("Retained workflow identity differs from the admission.");
            }

            if (GetSourceSnapshotId(operation) is { } snapshot)
            {
                if (externalSources)
                {
                    await ValidateBinarySourceAsync(new WorkspaceReadPaths(workspace), input.ManifestPath,
                        verified.Materialize(), selection, snapshot, ct);
                }
                else
                {
                    string sourceRoot = SourceStorePaths.ForWorkspace(workspace);
                    RequireDeploymentPath(sourceRoot);
                    _ = await new LoreSnapshotStore(sourceRoot).VerifyAsync(snapshot, ct);
                }
            }

            _ = GetDispatchRunDirectory(operation) ??
                throw new InvalidDataException("Missing finalized dispatch binding.");
            await VerifyStoredDispatchAsync(operation, ct);
            _ = ReadNativeCheckpoint(operation);
            if (UsesWorkflowReceipts(operation))
            {
                VerifyRetainedDispatchReceipts(operation);
            }

            if (ReadNativeReportReference(operation) is not { } reference)
            {
                throw new InvalidDataException("Missing finalized native workflow report.");
            }

            NativeExecutionReport report = await ReadNativeReportAsync(accepted, reference, ct);
            await OperationArtifactReader.VerifyTerminalArtifactsAsync(new WorkspaceReadPaths(workspace), report, ct);
        }
    }

    internal static void VerifyDeploymentLedger(string snapshot, string id, string format)
    {
        using DurableAcceptanceStore ledger = new(snapshot, readOnly: true);
        if (ledger.WorkspaceId != id || ledger.NativeFormatEpoch is not { } epoch ||
            !string.Equals(FormattableString.Invariant($"binary-{epoch}"), format, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Snapshot ledger identity differs from the approved manifest.");
        }

        CheckDatabase(ledger.connection);
    }

    private void RequireDeploymentPath(string path, bool requirePresent = true)
    {
        WorkspaceReadPaths paths = new(workspace);
        if (!paths.Contains(path))
        {
            throw new InvalidOperationException(
                "Deployment evidence outside the workspace requires separate storage coordination: " + path);
        }

        if (requirePresent && !Path.Exists(path))
        {
            throw new InvalidDataException("Finalized deployment evidence is missing: " + path);
        }
    }

    private static void CheckDatabase(SqliteConnection database)
    {
        using SqliteCommand check = database.CreateCommand();
        check.CommandText = "PRAGMA integrity_check;";
        if (check.ExecuteScalar() is not "ok")
        {
            throw new InvalidDataException("Operation ledger failed SQLite integrity verification.");
        }

        check.CommandText = "PRAGMA foreign_key_check;";
        if (check.ExecuteScalar() is not null)
        {
            throw new InvalidDataException("Operation ledger contains a dangling foreign key.");
        }
    }

    internal string? ReadDeploymentUpgradeApproval(int targetEpoch = NativeSelectionLedgerVersion)
    {
        using SqliteCommand query = connection.CreateCommand();
        string table = targetEpoch switch
        {
            NativeSelectionLedgerVersion => "deployment_upgrade",
            NativeJsonAdmissionLedgerVersion => "deployment_json_upgrade",
            IncrementalCheckpointLedgerVersion or IncrementalDispatchLedgerVersion => "deployment_incremental_upgrades",
            _ => throw new ArgumentOutOfRangeException(nameof(targetEpoch))
        };
        query.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name=$table;";
        _ = query.Parameters.AddWithValue("$table", table);
        if (query.ExecuteScalar() is null)
        {
            return null;
        }

        using SqliteCommand receipt = targetEpoch switch
        {
            NativeSelectionLedgerVersion => new SqliteCommand(
                "SELECT approval FROM deployment_upgrade WHERE source_epoch=9 AND target_epoch=10;", connection),
            NativeJsonAdmissionLedgerVersion => new SqliteCommand(
                "SELECT approval FROM deployment_json_upgrade WHERE source_epoch=10 AND target_epoch=11;", connection),
            _ => new SqliteCommand(
                "SELECT approval FROM deployment_incremental_upgrades WHERE target_epoch=$target AND source_epoch=$target-1;",
                connection)
        };
        _ = receipt.Parameters.AddWithValue("$target", targetEpoch);
        return receipt.ExecuteScalar() is string approval && ArtifactStoreFiles.IsCanonicalHex(approval, 64)
            ? approval
            : throw new InvalidDataException("Deployment upgrade receipt is missing or invalid.");
    }

    internal static void RecoverInterruptedDeploymentUpgrade(string workspace)
    {
        WorkspaceReadPaths paths = new(workspace);
        string ledger = WorkflowLedgerPath.Resolve(workspace);
        _ = paths.Database(ledger);
        using SqliteConnection database = OpenDeploymentConnection(ledger);
        database.Open();
        // SQLite resolves any hot rollback journal before the first read.
        CheckDatabase(database);
    }

    private static SqliteConnection OpenDeploymentConnection(string ledger) => new(new SqliteConnectionStringBuilder
    {
        DataSource = ledger,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false,
        ForeignKeys = true,
        DefaultTimeout = 1
    }.ToString());

    internal static async Task UpgradeDeploymentEpochAsync(string workspace, string workspaceId, string approval,
        int targetEpoch, CancellationToken ct)
    {
        if (targetEpoch is < NativeSelectionLedgerVersion or > IncrementalDispatchLedgerVersion)
        {
            throw new ArgumentOutOfRangeException(nameof(targetEpoch));
        }

        using SqliteConnection database = OpenDeploymentConnection(WorkflowLedgerPath.Resolve(workspace));
        await database.OpenAsync(ct);
        using SqliteCommand sql = database.CreateCommand();
        sql.CommandText = "PRAGMA synchronous=FULL;";
        _ = await sql.ExecuteNonQueryAsync(ct);
        await using SqliteTransaction transaction = (SqliteTransaction)await database.BeginTransactionAsync(ct);
        sql.Transaction = transaction;
        sql.CommandText = """
                          SELECT user_version FROM pragma_user_version
                          WHERE (SELECT application_id FROM pragma_application_id) IN ($native,$migrated);
                          """;
        _ = sql.Parameters.AddWithValue("$native", BinaryApplicationId);
        _ = sql.Parameters.AddWithValue("$migrated", targetEpoch == IncrementalDispatchLedgerVersion
            ? MigratedBinaryApplicationId
            : BinaryApplicationId);
        if (await sql.ExecuteScalarAsync(ct) is not long sourceEpoch || sourceEpoch != targetEpoch - 1)
        {
            throw new InvalidDataException("Approved upgrade source epoch changed.");
        }

        sql.CommandText = "SELECT id FROM workspace_identity;";
        if (await sql.ExecuteScalarAsync(ct) is not string id || id != workspaceId)
        {
            throw new InvalidDataException("Approved upgrade workspace identity changed.");
        }

        sql.CommandText = """
                          SELECT 1 FROM accepted_workflows a LEFT JOIN operation_finalizations f ON a.operation_id=f.operation_id
                          WHERE f.operation_id IS NULL LIMIT 1;
                          """;
        if (await sql.ExecuteScalarAsync(ct) is not null)
        {
            throw new InvalidOperationException("Deployment gained an unfinalized operation.");
        }

        if (targetEpoch >= IncrementalCheckpointLedgerVersion)
        {
            // Only the execution ledger changes. Verified documents and companion
            // stores retain their original bytes, references and identities.
            sql.CommandText = IncrementalUpgradeSchema +
                              (targetEpoch == IncrementalCheckpointLedgerVersion
                                  ? IncrementalCheckpointRows.Schema
                                  : WorkflowDispatchReceipts.Schema + WorkflowDispatchBindingSchema) + """
                                  INSERT INTO deployment_workflow_evidence(operation_id,evidence_epoch)
                                  SELECT b.operation_id,$source FROM workflow_binary_inputs b
                                  WHERE NOT EXISTS (SELECT 1 FROM deployment_workflow_evidence e WHERE e.operation_id=b.operation_id);
                                  INSERT INTO deployment_incremental_upgrades VALUES($target,$source,$approval);
                                  PRAGMA application_id=0x434D574D;
                                  """ + (targetEpoch == IncrementalCheckpointLedgerVersion
                                  ? "PRAGMA user_version=12;"
                                  : "PRAGMA user_version=13;");
            _ = sql.Parameters.AddWithValue("$source", sourceEpoch);
            _ = sql.Parameters.AddWithValue("$target", targetEpoch);
            _ = sql.Parameters.AddWithValue("$approval", ArtifactStoreFiles.NormalizeDigest(approval));
            _ = await sql.ExecuteNonQueryAsync(ct);
            await RecoveryFaults.HitAsync("deployment-upgrade-before-commit", null, ct);
            await transaction.CommitAsync(CancellationToken.None);
            return;
        }

        if (targetEpoch == NativeJsonAdmissionLedgerVersion)
        {
            // Existing native inputs are exact binary submissions; they have no
            // JSON-origin row. Never migrate a legacy authoritative snapshot by inference.
            sql.CommandText = """
                              SELECT 1 FROM accepted_workflows a
                              LEFT JOIN operation_domains d ON d.operation_id=a.operation_id
                              LEFT JOIN workflow_binary_inputs b ON b.operation_id=a.operation_id
                              WHERE COALESCE(d.domain_kind,'workflow')='workflow' AND b.operation_id IS NULL LIMIT 1;
                              """;
            if (await sql.ExecuteScalarAsync(ct) is not null)
            {
                throw new InvalidDataException(
                    "Epoch 10 contains legacy workflow authority; JSON admission upgrade is unsupported.");
            }

            sql.CommandText = NativeJsonAdmissionSchema + NativeProcessInputSchema + """
                INSERT INTO process_admitted_inputs(operation_id,format)
                SELECT operation_id,0 FROM operation_domains WHERE domain_kind='process';
                CREATE TABLE deployment_json_upgrade (
                    source_epoch INTEGER PRIMARY KEY CHECK(source_epoch=10),
                    target_epoch INTEGER NOT NULL CHECK(target_epoch=11),
                    approval TEXT NOT NULL CHECK(length(approval)=64)
                ) STRICT;
                INSERT INTO deployment_json_upgrade VALUES(10,11,$approval);
                PRAGMA user_version=11;
                """;
            _ = sql.Parameters.AddWithValue("$approval", ArtifactStoreFiles.NormalizeDigest(approval));
            _ = await sql.ExecuteNonQueryAsync(ct);
            await RecoveryFaults.HitAsync("deployment-upgrade-before-commit", null, ct);
            await transaction.CommitAsync(CancellationToken.None);
            return;
        }

        // Epoch 9 stores normalized selection arrays. Copy their order verbatim
        // so request digests and exact-replay semantics survive the epoch change.
        sql.CommandText = NativeSelectionSchema + """
                                                  INSERT INTO native_workflow_selections(operation_id,node_count)
                                                  SELECT a.operation_id, COALESCE(json_array_length(s.node_ids), 0)
                                                  FROM accepted_workflows a LEFT JOIN workflow_selections s ON a.operation_id=s.operation_id;
                                                  INSERT INTO native_workflow_selection_nodes(operation_id,ordinal,node_id)
                                                  SELECT s.operation_id, n.key, n.value FROM workflow_selections s, json_each(s.node_ids) n;
                                                  CREATE TABLE deployment_upgrade (
                                                      source_epoch INTEGER PRIMARY KEY CHECK(source_epoch=9),
                                                      target_epoch INTEGER NOT NULL CHECK(target_epoch=10),
                                                      approval TEXT NOT NULL CHECK(length(approval)=64)
                                                  ) STRICT;
                                                  INSERT INTO deployment_upgrade VALUES(9,10,$approval);
                                                  PRAGMA user_version=10;
                                                  """;
        _ = sql.Parameters.AddWithValue("$approval", ArtifactStoreFiles.NormalizeDigest(approval));
        _ = await sql.ExecuteNonQueryAsync(ct);
        sql.CommandText = """
                          SELECT 1 FROM native_workflow_selections s
                          WHERE s.node_count != (
                              SELECT count(*) FROM native_workflow_selection_nodes n WHERE n.operation_id=s.operation_id
                          );
                          """;
        if (await sql.ExecuteScalarAsync(ct) is not null)
        {
            throw new InvalidDataException("Epoch 10 selections failed migration verification.");
        }

        await RecoveryFaults.HitAsync("deployment-upgrade-before-commit", null, ct);
        await transaction.CommitAsync(CancellationToken.None);
    }
}