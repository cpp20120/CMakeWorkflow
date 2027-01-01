using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Host.History;
using CMakeWorkflow.Contracts.History;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

/// <summary>Transactional workspace ledger for immutable acceptance, dispatch evidence and recovery.</summary>
/// <remarks>
/// The caller must authorize the workspace and own/dispose this store connection; do not share it concurrently.
/// Acceptance commits exact snapshot bytes and request identity. Dispatch authorization is a separate one-way boundary.
/// Only a verified runner checkpoint binds possible external effects; authorization alone does not prove launch.
/// Results reservations and uncertain attempts survive failure. This store does not launch processes, prove quiescence or clean run files.
/// </remarks>
public sealed partial class DurableAcceptanceStore : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly IOperationCheckpointEvidenceCodec checkpointCodec;
    private readonly string workspace;
    private readonly FileStream? deploymentLease;

    /// <summary>Persistent ledger workspace identity used to scope operation ownership.</summary>
    public string WorkspaceId { get; }

    /// <summary>Opens the workspace ledger, creating/migrating it only when writable.</summary>
    /// <param name="workspaceDirectory">Existing absolute authorized workspace directory.</param>
    /// <param name="readOnly">Open an existing ledger without schema mutation; a missing ledger fails.</param>
    public DurableAcceptanceStore(string workspaceDirectory, bool readOnly = false)
        : this(workspaceDirectory, readOnly, CMakeWorkflowCheckpointEvidenceCodec.Instance)
    {
    }

    internal DurableAcceptanceStore(string workspaceDirectory, bool readOnly,
        IOperationCheckpointEvidenceCodec checkpointCodec)
    {
        this.checkpointCodec = checkpointCodec ?? throw new ArgumentNullException(nameof(checkpointCodec));
        if (!Path.IsPathFullyQualified(workspaceDirectory) || !Directory.Exists(workspaceDirectory))
        {
            throw new ArgumentException("An existing absolute workspace directory is required.",
                nameof(workspaceDirectory));
        }

        workspace = new WorkspaceReadPaths(workspaceDirectory).WorkspaceDirectory;
        WorkspaceReadPaths paths = new(workspace);
        string storeDirectory = paths.Require(Path.Combine(workspace, ".cmakeworkflow"));
        string database = WorkflowLedgerPath.Resolve(workspace);
        BinaryLedger = WorkflowLedgerPath.IsBinary(workspace, database);
        if (BinaryLedger)
        {
            _ = paths.DatabaseForWrite(database);
            if (!WorkflowPlanner.PathComparer.Equals(paths.Require(database), database))
            {
                throw new InvalidDataException("Binary operation database is redirected.");
            }
        }

        _ = paths.Require(database);
        foreach (string? suffix in new[] { "-journal", "-wal", "-shm" })
        {
            _ = paths.Require(database + suffix);
        }

        if (!readOnly)
        {
            _ = Directory.CreateDirectory(storeDirectory);
        }

        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString());
        try
        {
            deploymentLease = readOnly ? null : WorkspaceDeploymentLease.Open(workspace, exclusive: false);
            connection.Open();
            if (BinaryLedger)
            {
                OpenBinaryLedgerEpoch(readOnly);
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = "PRAGMA journal_mode=DELETE;");
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = "PRAGMA synchronous=FULL;");
            }

            Execute(static command => command.CommandText = "PRAGMA busy_timeout=30000;");
            if (!readOnly)
            {
                Execute(static command => command.CommandText =
                    "CREATE TABLE IF NOT EXISTS workspace_identity (id TEXT NOT NULL PRIMARY KEY);");
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS accepted_workflows (
                                                                  request_id TEXT NOT NULL PRIMARY KEY,
                                                                  operation_id TEXT NOT NULL UNIQUE,
                                                                  request_digest TEXT NOT NULL,
                                                                  manifest_sha256 TEXT NOT NULL,
                                                                  manifest_base_directory TEXT NOT NULL,
                                                                  snapshot BLOB NOT NULL,
                                                                  state TEXT NOT NULL CHECK(state IN ('accepted_not_dispatched', 'dispatch_authorized'))
                                                                );
                                                                """);
            }

            // Additive migration. Old accepted_workflows remain unmodified and
            // mean 'workflow'; new non-CMake operations carry a durable domain tag.
            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS operation_domains (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  domain_kind TEXT NOT NULL,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS dispatch_checkpoints (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  run_directory TEXT NOT NULL,
                                                                  checkpoint_sha256 TEXT NOT NULL,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS operation_results_reservations (
                                                                  run_directory TEXT NOT NULL PRIMARY KEY,
                                                                  operation_id TEXT NOT NULL UNIQUE,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS operation_finalizations (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  run_directory TEXT NOT NULL,
                                                                  report_sha256 TEXT NOT NULL,
                                                                  terminal_state TEXT NOT NULL CHECK(terminal_state IN ('succeeded','failed','canceled')),
                                                                  exit_code INTEGER NOT NULL,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS operation_cancellations (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  revision INTEGER NOT NULL CHECK(revision = 1),
                                                                  requested_at TEXT NOT NULL,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS operation_reconciliations (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  revision INTEGER NOT NULL CHECK(revision = 1),
                                                                  decision TEXT NOT NULL CHECK(decision IN ('needs_attention','outcome_unknown')),
                                                                  note TEXT NOT NULL,
                                                                  decided_at TEXT NOT NULL,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS operation_resume_admissions (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  reconciliation_revision INTEGER NOT NULL,
                                                                  revision INTEGER NOT NULL CHECK(revision = 2),
                                                                  admitted_at TEXT NOT NULL,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS operation_resume_attempts (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  attempt_id TEXT NOT NULL UNIQUE,
                                                                  checkpoint_sha256 TEXT NOT NULL,
                                                                  started_at TEXT NOT NULL,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            // Keep the exact bound process checkpoint as recovery evidence. Old rows
            // remain readable; missing evidence cannot authorize process resume.
            if (!readOnly)
            {
                using SqliteTransaction migration = connection.BeginTransaction();
                using SqliteCommand columns = connection.CreateCommand();
                columns.Transaction = migration;
                columns.CommandText = "PRAGMA table_info(dispatch_checkpoints);";
                bool hasBytes;
                using (SqliteDataReader reader = columns.ExecuteReader())
                {
                    hasBytes = false;
                    while (reader.Read())
                    {
                        hasBytes |= reader.GetString(1) == "checkpoint_bytes";
                    }
                }

                if (!hasBytes)
                {
                    columns.CommandText = "ALTER TABLE dispatch_checkpoints ADD COLUMN checkpoint_bytes BLOB;";
                    _ = columns.ExecuteNonQuery();
                }

                migration.Commit();
            }

            // Upgrade the original acceptance-only schema in place, without dropping
            // accepted requests or immutable snapshots. Schema change is transactional.
            if (!readOnly)
            {
                MigrateAcceptanceStateConstraint();
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS workflow_selections (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  node_ids TEXT NOT NULL,
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            if (!readOnly)
            {
                CreateHistoryIntentTable();
            }

            if (!readOnly)
            {
                Execute(static command => command.CommandText = """
                                                                CREATE TABLE IF NOT EXISTS operation_source_snapshots (
                                                                  operation_id TEXT NOT NULL PRIMARY KEY,
                                                                  snapshot_id TEXT NOT NULL CHECK(length(snapshot_id) = 64),
                                                                  FOREIGN KEY(operation_id) REFERENCES accepted_workflows(operation_id)
                                                                );
                                                                """);
            }

            using SqliteTransaction? transaction = readOnly ? null : connection.BeginTransaction();
            if (!readOnly)
            {
                using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT OR IGNORE INTO workspace_identity(id) VALUES ($id);";
                _ = insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                _ = insert.ExecuteNonQuery();
            }

            using (SqliteCommand read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = "SELECT id FROM workspace_identity LIMIT 1;";
                WorkspaceId = (string?)read.ExecuteScalar() ??
                              throw new InvalidDataException("Workspace identity missing.");
            }

            transaction?.Commit();
        }
        catch
        {
            connection.Dispose();
            deploymentLease?.Dispose();
            throw;
        }
    }

    // A Host reconnect may arrive immediately after SIGKILL, before the background
    // maintenance sweep opens the ledger. A read-only SQLite connection cannot
    // roll back a hot journal (SQLITE_READONLY_ROLLBACK).
    internal static void RecoverInterruptedJournal(string workspaceDirectory)
    {
        WorkspaceReadPaths paths = new(workspaceDirectory);
        string database = WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory);
        if (!File.Exists(database) || !File.Exists(database + "-journal"))
        {
            return;
        }

        _ = paths.Database(database);
        try
        {
            ReadSchema(database, SqliteOpenMode.ReadOnly);
            return;
        }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == 776) // SQLITE_READONLY_ROLLBACK
        {
            // Recover only an existing ledger, under the same deployment fence
            // as other writers. SQLite performs physical rollback on the read.
        }

        using FileStream lease = WorkspaceDeploymentLease.Open(paths.WorkspaceDirectory, exclusive: false);
        _ = paths.Database(database);
        ReadSchema(database, SqliteOpenMode.ReadWrite);

        static void ReadSchema(string path, SqliteOpenMode mode)
        {
            using SqliteConnection probe = new(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = mode,
                Pooling = false,
                DefaultTimeout = 30
            }.ToString());
            probe.Open();
            using SqliteCommand query = probe.CreateCommand();
            query.CommandText = "SELECT count(*) FROM sqlite_schema;";
            _ = query.ExecuteScalar();
        }
    }

    private void MigrateAcceptanceStateConstraint()
    {
        using SqliteCommand inspect = connection.CreateCommand();
        inspect.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='accepted_workflows';";
        string definition = (string?)inspect.ExecuteScalar() ??
                            throw new InvalidDataException("Missing acceptance table.");
        if (definition.Contains("'dispatch_authorized'", StringComparison.Ordinal))
        {
            return;
        }

        if (!definition.Contains("CHECK(state = 'accepted_not_dispatched')", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Unknown accepted_workflows schema; migration refused.");
        }

        using SqliteTransaction tx = connection.BeginTransaction();
        using SqliteCommand migrate = connection.CreateCommand();
        migrate.Transaction = tx;
        migrate.CommandText = """
                              CREATE TABLE accepted_workflows_next (
                                request_id TEXT NOT NULL PRIMARY KEY,
                                operation_id TEXT NOT NULL UNIQUE,
                                request_digest TEXT NOT NULL,
                                manifest_sha256 TEXT NOT NULL,
                                manifest_base_directory TEXT NOT NULL,
                                snapshot BLOB NOT NULL,
                                state TEXT NOT NULL CHECK(state IN ('accepted_not_dispatched', 'dispatch_authorized'))
                              );
                              INSERT INTO accepted_workflows_next SELECT * FROM accepted_workflows;
                              DROP TABLE accepted_workflows;
                              ALTER TABLE accepted_workflows_next RENAME TO accepted_workflows;
                              """;
        _ = migrate.ExecuteNonQuery();
        tx.Commit();
    }

    // Caller must have authorized the workspace. Digest is derived entirely from the
    // original typed request, never from current manifest contents on a retry.
    // Legacy CMake admission adapter: retain the exact v1 digest and path semantics.
    // The storage layer below accepts a caller-derived immutable request identity.
    /// <summary>Commits a request identity and immutable manifest snapshot, or returns matching prior acceptance.</summary>
    /// <remarks>
    /// The caller must authorize the workspace before admission. Paths are canonicalized inside that workspace.
    /// Existing request identity is compared before rereading manifest bytes: a matching retry retains the original snapshot.
    /// Changed identity under the same ID fails with request_id_conflict; new acceptance verifies the supplied SHA-256.
    /// A returned acceptance does not authorize dispatch and cancellation of an outer RPC cannot undo this commit.
    /// </remarks>
    /// <param name="clientRequestId">Nonempty request identity, at most 128 characters.</param>
    /// <param name="manifestPath">Absolute Host manifest path.</param>
    /// <param name="expectedManifestSha256">Expected exact-byte SHA-256, as 64 hexadecimal characters.</param>
    /// <param name="jobs">Positive maximum workflow node parallelism; part of request identity.</param>
    /// <param name="resultsDirectory">Absolute Host results path; part of request identity, reserved separately.</param>
    public AcceptedWorkflow Accept(string clientRequestId, string manifestPath, string expectedManifestSha256,
        int jobs, string resultsDirectory) =>
        Accept(new WorkflowStartRequest(clientRequestId, manifestPath, expectedManifestSha256, jobs, resultsDirectory));

    internal AcceptedWorkflow Accept(WorkflowStartRequest request)
    {
        DurableImmutableRequest normalized = NormalizeWorkflowRequest(request);
        return UsesNativeJsonAdmission && Find(normalized.ClientRequestId) is null
            ? throw new InvalidOperationException("native_json_admission_requires_async_entry_point")
            : AcceptImmutableCanonical(normalized);
    }

    internal DurableImmutableRequest NormalizeWorkflowRequest(WorkflowStartRequest request)
    {
        (string clientRequestId, string manifestPath, string expectedManifestSha256, int jobs,
            string resultsDirectory) = request;
        ArgumentNullException.ThrowIfNull(expectedManifestSha256);
        if (string.IsNullOrWhiteSpace(clientRequestId) || clientRequestId.Length > 128 || jobs < 1
            || !Path.IsPathFullyQualified(manifestPath) || !Path.IsPathFullyQualified(resultsDirectory)
            || !IsSha256(expectedManifestSha256) ||
            (request.SourceSnapshotId is not null && !IsSha256(request.SourceSnapshotId)))
        {
            throw new ArgumentException("Invalid workflow admission request.");
        }

        WorkspaceReadPaths paths = new(workspace);
        string source = paths.Require(manifestPath);
        string result = paths.Require(resultsDirectory);
        if (NativeWorkflowPreparation.Contains(workspace, source) ||
            NativeWorkflowPreparation.Contains(workspace, result))
        {
            throw new InvalidOperationException("native_preparation_requires_binary_admission");
        }

        string[] selection = WorkflowNodeSelection.Normalize(request.Only);
        string? selectionJson = selection.Length == 0
            ? null
            : JsonSerializer.Serialize(selection, OperationLedgerJson.Default.StringArray);
        string identity = string.Join("\n", "workflow/start:v1", source,
            expectedManifestSha256.ToUpperInvariant(), jobs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            result);
        string digest = Hex(Encoding.UTF8.GetBytes(identity));
        if (selectionJson is not null)
        {
            digest = Hex(Encoding.UTF8.GetBytes($"workflow/start:selection:v1\n{digest}\n{selectionJson}"));
        }

        (HistoryPolicyMode historyMode, string? historyDatabase) =
            WorkflowHistoryPolicy.Normalize(request.HistoryPolicy, paths);
        if (historyDatabase is not null)
        {
            digest = Hex(
                Encoding.UTF8.GetBytes($"workflow/start:history:v1\n{digest}\n{historyMode}\n{historyDatabase}"));
        }

        if (request.SourceSnapshotId is { } sourceSnapshotId)
        {
            // Extend rather than change the legacy digest: existing unsourced retries
            // retain their exact request identity and on-disk compatibility.
            digest = Hex(
                Encoding.UTF8.GetBytes($"workflow/start:source:v1\n{digest}\n{sourceSnapshotId.ToUpperInvariant()}"));
        }

        // Do not resolve paths again between digest derivation and admission.
        return new DurableImmutableRequest(clientRequestId, source,
            expectedManifestSha256, result, digest, WorkflowSelection: selectionJson, HistoryDatabase: historyDatabase,
            HistoryMode: historyMode, SourceSnapshotId: request.SourceSnapshotId?.ToUpperInvariant());
    }

    // Neutral immutable admission: the trusted domain adapter owns the request digest.
    // Idempotent retries compare the digest BEFORE reading potentially changed bytes.
    /// <summary>Admits domain-neutral immutable bytes under a trusted adapter-derived digest.</summary>
    /// <remarks>
    /// The domain adapter owns canonical request identity and domain validation. Matching retries compare the digest
    /// before rereading snapshot bytes; conflicting ID reuse fails. Workspace path authorization still occurs here.
    /// </remarks>
    internal AcceptedWorkflow AcceptImmutable(DurableImmutableRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ClientRequestId) || request.ClientRequestId.Length > 128 ||
            !Path.IsPathFullyQualified(request.SnapshotPath) ||
            !Path.IsPathFullyQualified(request.ResultsDirectory) ||
            !IsSha256(request.SnapshotSha256) || !IsSha256(request.RequestDigest) ||
            string.IsNullOrWhiteSpace(request.DomainKind) || request.DomainKind.Length > 64 ||
            (request.SourceSnapshotId is not null && !IsSha256(request.SourceSnapshotId)))
        {
            throw new ArgumentException("Invalid immutable operation admission request.");
        }

        WorkspaceReadPaths paths = new(workspace);
        string source = paths.Require(request.SnapshotPath);
        string result = paths.Require(request.ResultsDirectory);
        AcceptedWorkflow accepted =
            AcceptImmutableCanonical(request with { SnapshotPath = source, ResultsDirectory = result });
        if (UsesNativeJsonAdmission && request.DomainKind == "process")
        {
            _ = ReadProcessPlan(accepted.OperationId);
        }

        return accepted;
    }

    internal const string NativeAdmissionRequired = "native_admission_requires_epoch_11";

    internal void RequireNativeAdmission()
    {
        if (!UsesNativeJsonAdmission)
        {
            throw new InvalidOperationException(NativeAdmissionRequired);
        }
    }

    private AcceptedWorkflow AcceptImmutableCanonical(DurableImmutableRequest request,
        BinaryWorkflowInput? binary = null)
    {
        string source = request.SnapshotPath;
        _ = request.ResultsDirectory;
        string baseDirectory = Path.GetDirectoryName(source)!;
        string clientRequestId = request.ClientRequestId;
        string expectedManifestSha256 = request.SnapshotSha256;
        string digest = request.RequestDigest;
        // BEGIN IMMEDIATE serialization prevents two writers accepting the same ID.
        using SqliteTransaction transaction = connection.BeginTransaction();
        using (SqliteCommand find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText =
                "SELECT a.operation_id,a.request_digest,a.manifest_sha256,a.manifest_base_directory,COALESCE(f.terminal_state, CASE WHEN c.operation_id IS NOT NULL THEN 'cancel_requested' ELSE a.state END),a.state FROM accepted_workflows a LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id LEFT JOIN operation_cancellations c ON c.operation_id=a.operation_id WHERE a.request_id=$id;";
            _ = find.Parameters.AddWithValue("$id", clientRequestId);
            using SqliteDataReader reader = find.ExecuteReader();
            if (reader.Read())
            {
                if (!string.Equals(reader.GetString(1), digest, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("request_id_conflict");
                }

                AcceptedWorkflow existing = new(WorkspaceId, reader.GetString(0), clientRequestId,
                    reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4))
                {
                    CanceledBeforeDispatch = reader.GetString(4) == "cancel_requested" &&
                                             reader.GetString(5) == "accepted_not_dispatched"
                };
                return existing;
            }
        }

        // Historical operations may finish under their original contracts, but a
        // new request can never create historical authority. Keep this fence in
        // the same transaction as the request lookup and insertion.
        RequireNativeAdmission();
        if (request.DomainKind == "workflow" && binary is null)
        {
            throw new InvalidOperationException("native_workflow_document_required");
        }

        byte[]? processFrame = null;
        if (binary is null)
        {
            if (request.DomainKind != "process")
            {
                throw new InvalidOperationException("unsupported_native_admission_domain");
            }

            byte[] snapshot = ReadProcessSubmission(source);
            if (!string.Equals(Hex(snapshot), expectedManifestSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("stale_manifest");
            }

            ProcessWorkflowManifest process = ProcessWorkflowDomain.ReadPlan(snapshot, new(workspace));
            if (request.HistoryDatabase is not null && process.Nodes[0] is { Node: null, DotNet: null, Docker: null, CMakeBuildDirectory: null })
            {
                throw new InvalidDataException("Process History requires a typed provider workflow.");
            }

            processFrame = NativeProcessInput.Encode(process,
                Convert.ToHexString(Convert.FromHexString(expectedManifestSha256)));
        }

        string operationId = Guid.NewGuid().ToString("N");
        using (SqliteCommand insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                                 INSERT INTO accepted_workflows(request_id, operation_id, request_digest, manifest_sha256,
                                   manifest_base_directory, snapshot, state)
                                 VALUES ($request,$operation,$digest,$sha,$base,$snapshot,'accepted_not_dispatched');
                                 """;
            _ = insert.Parameters.AddWithValue("$request", clientRequestId);
            _ = insert.Parameters.AddWithValue("$operation", operationId);
            _ = insert.Parameters.AddWithValue("$digest", digest);
            _ = insert.Parameters.AddWithValue("$sha", expectedManifestSha256.ToUpperInvariant());
            _ = insert.Parameters.AddWithValue("$base", baseDirectory);
            insert.Parameters.Add("$snapshot", SqliteType.Blob).Value = Array.Empty<byte>();
            _ = insert.ExecuteNonQuery();
        }

        if (processFrame is not null)
        {
            InsertProcessInput(operationId, processFrame, transaction);
        }

        if (binary is not null)
        {
            InsertBinaryInput(transaction, operationId, binary);
        }

        InsertNativeSelection(transaction, operationId, request.WorkflowSelection);

        if (request.SourceSnapshotId is { } sourceSnapshotId)
        {
            using SqliteCommand insertSource = connection.CreateCommand();
            insertSource.Transaction = transaction;
            insertSource.CommandText =
                "INSERT INTO operation_source_snapshots(operation_id,snapshot_id) VALUES($id,$snapshot);";
            _ = insertSource.Parameters.AddWithValue("$id", operationId);
            _ = insertSource.Parameters.AddWithValue("$snapshot", sourceSnapshotId.ToUpperInvariant());
            _ = insertSource.ExecuteNonQuery();
        }

        if (request.HistoryDatabase is { } historyDatabase)
        {
            InsertHistoryIntent(transaction, operationId, historyDatabase, request.HistoryMode);
        }

        if (request.DomainKind != "workflow")
        {
            using SqliteCommand tag = connection.CreateCommand();
            tag.Transaction = transaction;
            tag.CommandText =
                "INSERT INTO operation_domains(operation_id,domain_kind) VALUES($id,$kind);";
            _ = tag.Parameters.AddWithValue("$id", operationId);
            _ = tag.Parameters.AddWithValue("$kind", request.DomainKind);
            _ = tag.ExecuteNonQuery();
        }

        transaction.Commit();
        return new(WorkspaceId, operationId, clientRequestId, digest, expectedManifestSha256.ToUpperInvariant(),
            baseDirectory, "accepted_not_dispatched");
    }

    /// <summary>Read the independently persisted source identity for an accepted operation, if present.</summary>
    public string? GetSourceSnapshotId(string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        // The read-only ledger may predate the additive source-binding schema.
        using SqliteCommand table = connection.CreateCommand();
        table.CommandText =
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='operation_source_snapshots';";
        if (table.ExecuteScalar() is null)
        {
            return null;
        }

        using SqliteCommand read = connection.CreateCommand();
        read.CommandText = "SELECT snapshot_id FROM operation_source_snapshots WHERE operation_id=$id;";
        _ = read.Parameters.AddWithValue("$id", operationId);
        return read.ExecuteScalar() as string;
    }

    // An old database may not have operation_domains. Such operations always
    // belong to the original CMake workflow domain.
    public string GetDomainKind(string operationId) => GetDomainKind(operationId, null);

    private string GetDomainKind(string operationId, SqliteTransaction? transaction)
    {
        using SqliteCommand table = connection.CreateCommand();
        table.Transaction = transaction;
        table.CommandText =
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='operation_domains';";
        if (table.ExecuteScalar() is null)
        {
            return "workflow";
        }

        using SqliteCommand read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT domain_kind FROM operation_domains WHERE operation_id=$id;";
        _ = read.Parameters.AddWithValue("$id", operationId);
        return (string?)read.ExecuteScalar() ?? "workflow";
    }

    internal static void ValidateListQuery(OperationListRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Limit is < 1 or > 200 ||
            (request.State is not null && request.State is not
                ("accepted_not_dispatched" or "dispatch_authorized" or "cancel_requested" or
                "succeeded" or "failed" or "canceled")) ||
            (request.Domain is not null && (request.Domain.Length is < 1 or > 64 ||
                                            request.Domain.Any(c =>
                                                !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))) ||
            (request.Cursor is not null && request.Cursor.Length is < 1 or > 512))
        {
            throw new ArgumentException("Invalid operation list query.");
        }
    }

    /// <summary>Read-only keyset traversal of admitted operations, ordered by SQLite rowid descending.</summary>
    /// <remarks>The first cursor captures an admission high-water mark, not a snapshot of mutable states.
    /// Cursor tokens are tied to the workspace and exact filters, but are not authorization tokens.</remarks>
    public OperationListPage ListOperations(OperationListRequest request, CancellationToken ct = default)
    {
        ValidateListQuery(request);
        ct.ThrowIfCancellationRequested();
        long watermark, before;
        if (request.Cursor is not null)
        {
            (watermark, before) = DecodeOperationCursor(request.Cursor, request.State, request.Domain);
        }
        else
        {
            using SqliteCommand max = connection.CreateCommand();
            max.CommandText = "SELECT COALESCE(MAX(rowid), 0) FROM accepted_workflows;";
            watermark = (long)max.ExecuteScalar()!;
            before = long.MaxValue;
        }

        if (watermark == 0)
        {
            return new(1, [], null);
        }

        // Legacy databases may not have operation_domains; all their operations are CMake workflows.
        using SqliteCommand check = connection.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='operation_domains';";
        bool hasDomains = check.ExecuteScalar() is not null;
        const string effectiveState =
            "COALESCE(f.terminal_state, CASE WHEN c.operation_id IS NOT NULL THEN 'cancel_requested' ELSE a.state END)";
        string domain = hasDomains ? "COALESCE(d.domain_kind, 'workflow')" : "'workflow'";
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = $"""
                           SELECT a.rowid, a.operation_id, a.request_id, a.manifest_sha256,
                                  a.manifest_base_directory, {effectiveState}, {domain}
                           FROM accepted_workflows a
                           LEFT JOIN operation_finalizations f ON f.operation_id = a.operation_id
                           LEFT JOIN operation_cancellations c ON c.operation_id = a.operation_id
                           {(hasDomains ? "LEFT JOIN operation_domains d ON d.operation_id = a.operation_id" : "")}
                           WHERE a.rowid <= $watermark AND a.rowid < $before
                             AND ($state IS NULL OR {effectiveState} = $state)
                             AND ($domain IS NULL OR {domain} = $domain)
                           ORDER BY a.rowid DESC
                           LIMIT $limit;
                           """;
        _ = cmd.Parameters.AddWithValue("$watermark", watermark);
        _ = cmd.Parameters.AddWithValue("$before", before);
        _ = cmd.Parameters.AddWithValue("$state", (object?)request.State ?? DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$domain", (object?)request.Domain ?? DBNull.Value);
        _ = cmd.Parameters.AddWithValue("$limit", request.Limit + 1);
        List<OperationReference> items = new(request.Limit);
        long lastRowId = 0;
        bool hasMore = false;
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (items.Count == request.Limit)
                {
                    hasMore = true;
                    break;
                }

                lastRowId = reader.GetInt64(0);
                items.Add(new OperationReference(WorkspaceId, reader.GetString(1), reader.GetString(2),
                    reader.GetString(6), reader.GetString(5), reader.GetString(3), reader.GetString(4)));
            }
        }

        return new(1, items, hasMore
            ? EncodeOperationCursor(watermark, lastRowId, request.State, request.Domain)
            : null);
    }

    private string EncodeOperationCursor(long watermark, long before, string? state, string? domain)
    {
        string value = string.Join("|", "v1", WorkspaceId,
            watermark.ToString(System.Globalization.CultureInfo.InvariantCulture),
            before.ToString(System.Globalization.CultureInfo.InvariantCulture), state ?? "", domain ?? "");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_');
    }

    private (long Watermark, long Before) DecodeOperationCursor(string cursor, string? state, string? domain)
    {
        try
        {
            if (cursor.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            {
                throw new FormatException();
            }

            string encoded = cursor.Replace('-', '+').Replace('_', '/');
            int padding = (4 - (encoded.Length % 4)) % 4;
            string[] fields = Encoding.UTF8.GetString(Convert.FromBase64String(encoded + new string('=', padding)))
                .Split('|');
            return fields.Length != 6 || fields[0] != "v1" || fields[1] != WorkspaceId ||
                   fields[4] != (state ?? "") || fields[5] != (domain ?? "") ||
                   !long.TryParse(fields[2], System.Globalization.NumberStyles.None,
                       System.Globalization.CultureInfo.InvariantCulture, out long watermark) ||
                   !long.TryParse(fields[3], System.Globalization.NumberStyles.None,
                       System.Globalization.CultureInfo.InvariantCulture, out long before) ||
                   watermark < 1 || before < 1 || before > watermark
                ? throw new FormatException()
                : ((long Watermark, long Before))(watermark, before);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or DecoderFallbackException)
        {
            throw new ArgumentException("Invalid or mismatched operation list cursor.", nameof(cursor), e);
        }
    }

    /// <summary>Finds acceptance by caller request ID; null means no row is present at this read.</summary>
    public AcceptedWorkflow? Find(string clientRequestId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT a.operation_id,a.request_digest,a.manifest_sha256,a.manifest_base_directory,COALESCE(f.terminal_state, CASE WHEN c.operation_id IS NOT NULL THEN 'cancel_requested' ELSE a.state END),a.state FROM accepted_workflows a LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id LEFT JOIN operation_cancellations c ON c.operation_id=a.operation_id WHERE a.request_id=$id;";
        _ = command.Parameters.AddWithValue("$id", clientRequestId);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read()
            ? new(WorkspaceId, reader.GetString(0), clientRequestId, reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4))
            {
                CanceledBeforeDispatch = reader.GetString(4) == "cancel_requested" &&
                                         reader.GetString(5) == "accepted_not_dispatched"
            }
            : null;
    }

    /// <summary>Reads durable state by operation ID; null means no row is present at this read.</summary>
    public AcceptedWorkflow? Get(string operationId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT a.request_id,a.request_digest,a.manifest_sha256,a.manifest_base_directory,COALESCE(f.terminal_state, CASE WHEN c.operation_id IS NOT NULL THEN 'cancel_requested' ELSE a.state END),a.state FROM accepted_workflows a LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id LEFT JOIN operation_cancellations c ON c.operation_id=a.operation_id WHERE a.operation_id=$id;";
        _ = command.Parameters.AddWithValue("$id", operationId);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read()
            ? new(WorkspaceId, operationId, reader.GetString(0), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4))
            {
                CanceledBeforeDispatch = reader.GetString(4) == "cancel_requested" &&
                                         reader.GetString(5) == "accepted_not_dispatched"
            }
            : null;
    }

    // Inspection does not read mutable run.json or infer whether a process is alive.
    // A dispatch authorization is not proof of a completed external effect.
    [SuppressMessage("Design", "CA1034",
        Justification =
            "Store-scoped projection joining acceptance, dispatch binding and reconciliation; RecoveryView maps it to the separate Host RPC DTO.")]
    public sealed record RecoveryInspection(
        string OperationId,
        string AcceptanceState,
        string? TerminalState,
        bool CancellationRequested,
        string? RunDirectory,
        string? CheckpointSha256,
        string? Decision,
        long Revision,
        string? Note)
    {
        public string? DispatchReceiptSha256 { get; init; }
    }

    public RecoveryInspection InspectRecovery(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128)
        {
            throw new ArgumentException("Invalid operation ID.", nameof(operationId));
        }

        using SqliteTransaction? tx = UsesIncrementalDispatch ? connection.BeginTransaction(deferred: true) : null;
        // Old stores opened read-only may not have the reconciliation table yet.
        using SqliteCommand schema = connection.CreateCommand();
        schema.Transaction = tx;
        schema.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='operation_reconciliations';";
        bool hasDecisions = schema.ExecuteScalar() is not null;
        schema.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='operation_resume_admissions';";
        bool hasResume = schema.ExecuteScalar() is not null;
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = tx;

        // Preserve the legacy projection for read-only stores without reconciliation tables.
        // Each assignment is a literal SQL statement, never constructed from input.
        cmd.CommandText = """
                          SELECT a.state, f.terminal_state, c.operation_id, d.run_directory,
                          d.checkpoint_sha256, NULL, NULL, NULL
                          FROM accepted_workflows a
                          LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id
                          LEFT JOIN operation_cancellations c ON c.operation_id=a.operation_id
                          LEFT JOIN dispatch_checkpoints d ON d.operation_id=a.operation_id
                          WHERE a.operation_id=$id;
                          """;
        if (hasDecisions)
        {
            cmd.CommandText = """
                              SELECT a.state, f.terminal_state, c.operation_id, d.run_directory,
                              d.checkpoint_sha256, r.decision, r.revision, r.note
                              FROM accepted_workflows a
                              LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id
                              LEFT JOIN operation_cancellations c ON c.operation_id=a.operation_id
                              LEFT JOIN dispatch_checkpoints d ON d.operation_id=a.operation_id
                              LEFT JOIN operation_reconciliations r ON r.operation_id=a.operation_id
                              WHERE a.operation_id=$id;
                              """;
        }

        if (hasDecisions && hasResume)
        {
            cmd.CommandText = """
                              SELECT a.state, f.terminal_state, c.operation_id, d.run_directory,
                              d.checkpoint_sha256, r.decision, COALESCE(x.revision,r.revision), r.note
                              FROM accepted_workflows a
                              LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id
                              LEFT JOIN operation_cancellations c ON c.operation_id=a.operation_id
                              LEFT JOIN dispatch_checkpoints d ON d.operation_id=a.operation_id
                              LEFT JOIN operation_reconciliations r ON r.operation_id=a.operation_id
                              LEFT JOIN operation_resume_admissions x ON x.operation_id=a.operation_id
                              WHERE a.operation_id=$id;
                              """;
        }

        _ = cmd.Parameters.AddWithValue("$id", operationId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            throw new KeyNotFoundException("Unknown operation.");
        }

        RecoveryInspection result = new(operationId, reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            !reader.IsDBNull(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? 0 : reader.GetInt64(6),
            reader.IsDBNull(7) ? null : reader.GetString(7));
        reader.Close();
        if (tx is not null && UsesWorkflowReceipts(operationId, tx))
        {
            result = ProjectReceiptRecovery(result, tx);
        }

        tx?.Commit();
        return result;
    }

    // Deliberately does NOT authorize dispatch, alter acceptance, or release results ownership.
    // Requires an operator-supplied nonempty rationale; a decision is immutable in this stage.
    /// <summary>Commits an immutable operator decision without authorizing execution.</summary>
    /// <remarks>
    /// The caller must establish inactivity and external quiescence and hold the execution lease.
    /// Requires dispatch authorization and no finalization. Revision 0 becomes 1; identical retries use current revision 1.
    /// Only needs_attention or outcome_unknown and a nonempty note up to 4096 characters are accepted.
    /// This does not release results ownership or resolve uncertain external side effects.
    /// </remarks>
    public RecoveryInspection Reconcile(string operationId, long expectedRevision, string decision, string note) =>
        Reconcile(operationId, expectedRevision, decision, note, null);

    internal RecoveryInspection Reconcile(string operationId, long expectedRevision, string decision, string note,
        (WorkflowReport Report, string CheckpointDigest)? checkpoint)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 || expectedRevision < 0 ||
            decision is not ("needs_attention" or "outcome_unknown") ||
            string.IsNullOrWhiteSpace(note) || note.Length > 4096)
        {
            throw new ArgumentException("Invalid reconciliation decision.");
        }

        using SqliteTransaction tx = connection.BeginTransaction();
        string acceptance;
        bool terminal;
        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                              SELECT a.state, f.operation_id FROM accepted_workflows a
                              LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id
                              WHERE a.operation_id=$id;
                              """;
            _ = cmd.Parameters.AddWithValue("$id", operationId);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                throw new KeyNotFoundException("Unknown operation.");
            }

            acceptance = reader.GetString(0);
            terminal = !reader.IsDBNull(1);
        }

        if (terminal)
        {
            throw new InvalidOperationException("operation_already_terminal");
        }

        if (acceptance != "dispatch_authorized")
        {
            throw new InvalidOperationException("operation_not_dispatch_authorized");
        }

        using (SqliteCommand existing = connection.CreateCommand())
        {
            existing.Transaction = tx;
            existing.CommandText =
                "SELECT revision,decision,note FROM operation_reconciliations WHERE operation_id=$id;";
            _ = existing.Parameters.AddWithValue("$id", operationId);
            using SqliteDataReader reader = existing.ExecuteReader();
            if (reader.Read())
            {
                long revision = reader.GetInt64(0);
                if (expectedRevision == revision && reader.GetString(1) == decision && reader.GetString(2) == note)
                {
                    tx.Commit();
                    return InspectRecovery(operationId);
                }

                throw new InvalidOperationException("operation_revision_conflict");
            }
        }

        if (expectedRevision != 0)
        {
            throw new InvalidOperationException("operation_revision_conflict");
        }

        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                              INSERT INTO operation_reconciliations(operation_id,revision,decision,note,decided_at)
                              VALUES($id,1,$decision,$note,$at);
                              """;
            _ = cmd.Parameters.AddWithValue("$id", operationId);
            _ = cmd.Parameters.AddWithValue("$decision", decision);
            _ = cmd.Parameters.AddWithValue("$note", note);
            _ = cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            _ = cmd.ExecuteNonQuery();
        }

        if (checkpoint is { } native)
        {
            if (UsesWorkflowReceipts(operationId, tx))
            {
                BindReceiptRecoverySource(operationId, native.Report, native.CheckpointDigest, tx);
            }

            _ = WriteNativeCheckpoint(operationId, native.Report, native.CheckpointDigest, tx);
        }

        tx.Commit();
        return InspectRecovery(operationId);
    }

    // Resume admission is deliberately NOT external dispatch. The runner must later
    // validate each pending node against its durable checkpoint before execution.
    // Once admitted, a repeated RPC is idempotent; the reconciliation decision stays immutable.
    /// <summary>Commits resume admission without launching external work.</summary>
    /// <remarks>
    /// The caller must ensure inactivity and quiescence. Requires a needs_attention reconciliation, no cancellation and no finalization.
    /// Recovery revision 1 becomes 2; an admitted retry must supply current revision 2.
    /// A runner must still validate checkpoint evidence and claim its single attempt before mutation.
    /// </remarks>
    public RecoveryInspection AdmitResume(string operationId, long expectedRevision)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 || expectedRevision < 0)
        {
            throw new ArgumentException("Invalid resume request.");
        }

        using SqliteTransaction tx = connection.BeginTransaction();
        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                              SELECT r.revision,r.decision,a.state,f.operation_id,c.operation_id,
                                     x.revision
                              FROM accepted_workflows a
                              LEFT JOIN operation_reconciliations r ON r.operation_id=a.operation_id
                              LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id
                              LEFT JOIN operation_cancellations c ON c.operation_id=a.operation_id
                              LEFT JOIN operation_resume_admissions x ON x.operation_id=a.operation_id
                              WHERE a.operation_id=$id;
                              """;
            _ = cmd.Parameters.AddWithValue("$id", operationId);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                throw new KeyNotFoundException("Unknown operation.");
            }

            if (!reader.IsDBNull(3) || !reader.IsDBNull(4))
            {
                throw new InvalidOperationException("operation_terminal_or_cancel_requested");
            }

            if (reader.GetString(2) != "dispatch_authorized" || reader.IsDBNull(0))
            {
                throw new InvalidOperationException("operation_not_reconciled");
            }

            long revision = reader.GetInt64(0);
            if (!reader.IsDBNull(5))
            {
                if (expectedRevision != reader.GetInt64(5))
                {
                    throw new InvalidOperationException("operation_revision_conflict");
                }

                tx.Commit();
                return InspectRecovery(operationId);
            }

            if (reader.GetString(1) == "outcome_unknown")
            {
                throw new InvalidOperationException("outcome_unknown_requires_resolution");
            }

            if (expectedRevision != revision)
            {
                throw new InvalidOperationException("operation_revision_conflict");
            }
        }

        using (SqliteCommand cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                              INSERT INTO operation_resume_admissions(operation_id,reconciliation_revision,revision,admitted_at)
                              VALUES($id,$expected,2,$at);
                              """;
            _ = cmd.Parameters.AddWithValue("$id", operationId);
            _ = cmd.Parameters.AddWithValue("$expected", expectedRevision);
            _ = cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            _ = cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return InspectRecovery(operationId);
    }

    // One-way, non-retryable claim. A crash after this commit cannot implicitly
    // start another runner, even if no process was launched yet.
    /// <summary>Permanently claims the one allowed resume attempt against verified checkpoint bytes.</summary>
    /// <remarks>
    /// The caller must hold the execution lease. Commit occurs before runner mutation or dispatch.
    /// A crash or exception after commit does not make this claim retryable; inspect and reconcile the remaining uncertainty.
    /// </remarks>
    public string ClaimResumeAttempt(string operationId, string runDirectory, string? expectedCheckpointSha256 = null)
    {
        string directory = new WorkspaceReadPaths(workspace).Require(runDirectory);
        bool native = UsesNativeCheckpoint(operationId);
        using SqliteTransaction tx = connection.BeginTransaction();
        string hash;
        OperationCheckpointEvidence evidence;
        if (native)
        {
            BoundNativeCheckpoint checkpoint = ReadNativeCheckpoint(operationId, tx);
            hash = checkpoint.Digest;
            WorkflowReport report = checkpoint.State.Report;
            string source = report.Reconciliations.LastOrDefault()?.CheckpointSha256
                            ?? throw new InvalidDataException(
                                "Native resume requires a recorded checkpoint reconciliation.");
            evidence = CMakeWorkflowCheckpointEvidenceCodec.ResumeEvidence(report, source);
        }
        else
        {
            bool process = IsNativeProcess(operationId, tx);
            if (process && UsesNativeJsonAdmission)
            {
                _ = ReadProcessPlan(operationId, transaction: tx);
            }

            byte[] bytes = process
                ? ReadProcessCheckpoint(operationId, directory, tx)
                : File.ReadAllBytes(new WorkspaceReadPaths(workspace).Require(Path.Combine(directory, "run.json")));
            IOperationCheckpointEvidenceCodec codec = process ? ProcessEvidenceCodec : checkpointCodec;
            hash = Hex(bytes);
            evidence = codec.ForResume(bytes);
        }

        if (expectedCheckpointSha256 is not null &&
            !string.Equals(hash, expectedCheckpointSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("resume_checkpoint_changed");
        }

        ReceiptDispatchBinding? receiptBinding = native && UsesWorkflowReceipts(operationId, tx)
            ? ReadReceiptBinding(operationId, tx) ?? throw new InvalidOperationException("resume_receipt_missing")
            : null;
        string? receiptSource = receiptBinding is null
            ? null
            : ReadReceiptRecoverySource(operationId, receiptBinding, tx)
              ?? throw new InvalidOperationException("resume_receipt_reconciliation_missing");
        using (SqliteCommand verify = connection.CreateCommand())
        {
            verify.Transaction = tx;
            verify.CommandText = """
                                 SELECT a.state,a.manifest_sha256,d.run_directory,r.decision,x.revision,
                                        f.operation_id,c.operation_id,d.checkpoint_sha256,s.snapshot_id
                                 FROM accepted_workflows a
                                 LEFT JOIN dispatch_checkpoints d ON d.operation_id=a.operation_id
                                 LEFT JOIN operation_reconciliations r ON r.operation_id=a.operation_id
                                 LEFT JOIN operation_resume_admissions x ON x.operation_id=a.operation_id
                                 LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id
                                 LEFT JOIN operation_cancellations c ON c.operation_id=a.operation_id
                                 LEFT JOIN operation_source_snapshots s ON s.operation_id=a.operation_id
                                 WHERE a.operation_id=$id;
                                 """;
            _ = verify.Parameters.AddWithValue("$id", operationId);
            using SqliteDataReader reader = verify.ExecuteReader();
            if (!reader.Read())
            {
                throw new KeyNotFoundException("Unknown operation.");
            }

            string? dispatchDirectory = receiptBinding?.Directory ?? (reader.IsDBNull(2) ? null : reader.GetString(2));
            string? dispatchSource = receiptSource ?? (reader.IsDBNull(7) ? null : reader.GetString(7));
            if (reader.GetString(0) != "dispatch_authorized" ||
                !string.Equals(reader.GetString(1), evidence.SnapshotSha256, StringComparison.OrdinalIgnoreCase) ||
                dispatchDirectory is null || !PathComparer.Equals(dispatchDirectory, directory) ||
                reader.IsDBNull(3) || reader.GetString(3) != "needs_attention" ||
                reader.IsDBNull(4) || reader.GetInt64(4) != 2 ||
                !reader.IsDBNull(5) || !reader.IsDBNull(6) || dispatchSource is null ||
                !string.Equals(evidence.SourceSnapshotId, reader.IsDBNull(8) ? null : reader.GetString(8),
                    StringComparison.Ordinal) ||
                (evidence.ResumeSourceCheckpointSha256 is { } source &&
                 !string.Equals(source, dispatchSource, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("resume_not_admitted_or_bound");
            }
        }

        // This insert is deliberately NOT an upsert. Existing attempt = no redispatch.
        string id = Guid.NewGuid().ToString("N");
        using (SqliteCommand insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                                 INSERT INTO operation_resume_attempts(operation_id,attempt_id,checkpoint_sha256,started_at)
                                 VALUES($id,$attempt,$hash,$at);
                                 """;
            _ = insert.Parameters.AddWithValue("$id", operationId);
            _ = insert.Parameters.AddWithValue("$attempt", id);
            _ = insert.Parameters.AddWithValue("$hash", hash);
            _ = insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            try
            {
                _ = insert.ExecuteNonQuery();
            }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                throw new InvalidOperationException("resume_attempt_already_claimed", e);
            }
        }

        tx.Commit();
        return id;
    }

    [SuppressMessage("Design", "CA1034",
        Justification =
            "Store-scoped result of the cancellation-intent CAS; session code maps it to OperationCancelResult rather than exposing the store projection.")]
    public sealed record CancellationDecision(string OperationId, string State, long Revision, bool Requested);

    // ExpectedRevision is a CAS against the cancellation-intent revision (0 -> 1).
    // This is a request to stop, never proof that an external process has stopped.
    /// <summary>Commits stop intent with a cancellation-specific compare-and-swap revision.</summary>
    /// <remarks>
    /// Revision 0 becomes 1; a repeated nonterminal request must supply revision 1. Terminal operations return Requested=false.
    /// This commit does not stop processes itself. The coordinator signals the Host-owned token after persistence.
    /// The receipt is not proof of quiescence; cancellation revision is independent of recovery revision.
    /// </remarks>
    public CancellationDecision RequestCancellation(string operationId, long expectedRevision)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 || expectedRevision < 0)
        {
            throw new ArgumentException("Invalid cancellation request.");
        }

        using SqliteTransaction tx = connection.BeginTransaction();
        string state;
        using (SqliteCommand read = connection.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                               SELECT COALESCE(f.terminal_state,a.state)
                               FROM accepted_workflows a LEFT JOIN operation_finalizations f ON f.operation_id=a.operation_id
                               WHERE a.operation_id=$id;
                               """;
            _ = read.Parameters.AddWithValue("$id", operationId);
            state = (string?)read.ExecuteScalar() ?? throw new KeyNotFoundException("Unknown operation.");
        }

        long revision;
        using (SqliteCommand read = connection.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT revision FROM operation_cancellations WHERE operation_id=$id;";
            _ = read.Parameters.AddWithValue("$id", operationId);
            revision = (long?)read.ExecuteScalar() ?? 0;
        }

        if (state is "succeeded" or "failed" or "canceled")
        {
            tx.Commit();
            return new(operationId, state, revision, false);
        }

        if (expectedRevision != revision)
        {
            throw new InvalidOperationException("operation_revision_conflict");
        }

        if (revision == 0)
        {
            using SqliteCommand write = connection.CreateCommand();
            write.Transaction = tx;
            write.CommandText =
                "INSERT INTO operation_cancellations(operation_id,revision,requested_at) VALUES($id,1,$at);";
            _ = write.Parameters.AddWithValue("$id", operationId);
            _ = write.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            _ = write.ExecuteNonQuery();
            revision = 1;
        }

        tx.Commit();
        return new(operationId, "cancel_requested", revision, true);
    }

    // An operation owns its results directory durably, across processes and restarts.
    // The reservation is deliberately NOT released on a failed or interrupted run:
    // reconciliation must decide whether the external effect occurred first.
    /// <summary>Durably assigns exclusive results-tree ownership to an operation.</summary>
    /// <remarks>
    /// The caller reserves before dispatch authorization. Reservations survive crashes, failure and interruption.
    /// Cleanup must not release ownership or reuse the tree while external outcome remains unresolved.
    /// </remarks>
    public void ReserveResultsDirectory(string operationId, string resultsDirectory)
    {
        if (string.IsNullOrWhiteSpace(operationId) || !Path.IsPathFullyQualified(resultsDirectory))
        {
            throw new ArgumentException("Invalid results reservation.");
        }

        string canonical = new WorkspaceReadPaths(workspace).Require(resultsDirectory);
        if (OperatingSystem.IsWindows())
        {
            canonical = canonical.ToUpperInvariant();
        }

        using SqliteTransaction transaction = connection.BeginTransaction();
        using (SqliteCommand existing = connection.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText = "SELECT run_directory FROM operation_results_reservations WHERE operation_id=$id;";
            _ = existing.Parameters.AddWithValue("$id", operationId);
            string? previous = (string?)existing.ExecuteScalar();
            if (previous is not null)
            {
                if (!string.Equals(previous, canonical, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("operation_results_directory_changed");
                }

                transaction.Commit();
                return;
            }
        }

        using (SqliteCommand valid = connection.CreateCommand())
        {
            valid.Transaction = transaction;
            valid.CommandText = "SELECT COUNT(*) FROM accepted_workflows WHERE operation_id=$id;";
            _ = valid.Parameters.AddWithValue("$id", operationId);
            if ((long)valid.ExecuteScalar()! != 1L)
            {
                throw new KeyNotFoundException("Unknown operation.");
            }
        }

        using (SqliteCommand collision = connection.CreateCommand())
        {
            collision.Transaction = transaction;
            collision.CommandText = "SELECT operation_id FROM operation_results_reservations WHERE run_directory=$dir;";
            _ = collision.Parameters.AddWithValue("$dir", canonical);
            if (collision.ExecuteScalar() is not null)
            {
                throw new InvalidOperationException("results_directory_reserved");
            }
        }

        using (SqliteCommand insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                "INSERT INTO operation_results_reservations(run_directory,operation_id) VALUES($dir,$id);";
            _ = insert.Parameters.AddWithValue("$dir", canonical);
            _ = insert.Parameters.AddWithValue("$id", operationId);
            try
            {
                _ = insert.ExecuteNonQuery();
            }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                throw new InvalidOperationException("results_directory_reserved", e);
            }
        }

        transaction.Commit();
    }

    // Admission-only transition: this method does NOT invoke WorkflowRunner or any external process.
    // It must never be confused with the runner's write-ahead dispatch checkpoint.
    // For an existing SQLite store built before this transition, the CHECK constraint
    // must be migrated explicitly rather than silently bypassed.
    /// <summary>Commits one-way permission to enter the runner, before its write-ahead checkpoint.</summary>
    /// <remarks>
    /// Requires accepted_not_dispatched. The caller must hold the operation execution lease and reserve results first.
    /// After commit, a crash must not cause implicit second execution. This state is not evidence a process started.
    /// </remarks>
    public AcceptedWorkflow AuthorizeDispatch(string operationId) => AuthorizeDispatch(operationId, null, null);

    internal AcceptedWorkflow AuthorizeDispatch(string operationId, BinaryWorkflowInput? verifiedBinary,
        byte[]? planBinding,
        StoredPlanAuthorization? planAuthorization = null)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128)
        {
            throw new ArgumentException("Invalid operation ID.", nameof(operationId));
        }

        // BeginTransaction uses BEGIN IMMEDIATE by default in Microsoft.Data.Sqlite;
        // serialize authorization across independent connections/processes.
        using SqliteTransaction transaction = connection.BeginTransaction();
        string requestId, digest, sha, baseDirectory, state;
        using (SqliteCommand find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText =
                "SELECT request_id,request_digest,manifest_sha256,manifest_base_directory,state FROM accepted_workflows WHERE operation_id=$id;";
            _ = find.Parameters.AddWithValue("$id", operationId);
            using SqliteDataReader reader = find.ExecuteReader();
            if (!reader.Read())
            {
                throw new KeyNotFoundException("Unknown operation.");
            }

            requestId = reader.GetString(0);
            digest = reader.GetString(1);
            sha = reader.GetString(2);
            baseDirectory = reader.GetString(3);
            state = reader.GetString(4);
        }

        if (state is not "accepted_not_dispatched" and not "dispatch_authorized")
        {
            throw new InvalidDataException("Unexpected acceptance state.");
        }

        // Bind the dispatch to the exact admitted representation.
        BinaryWorkflowInput? binary = ReadBinaryInput(operationId, transaction);
        if (binary != verifiedBinary || (binary is not null &&
                                         !string.Equals(binary.ManifestSha256, sha,
                                             StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Verified execution input does not match admission.");
        }

        if (UsesNativeJsonAdmission && binary is null && GetDomainKind(operationId, transaction) == "process")
        {
            _ = ReadProcessPlan(operationId, transaction: transaction);
        }
        else if (binary is null)
        {
            VerifyLegacyDispatch(operationId, sha, transaction);
        }
        else
        {
            BindBinaryDispatch(transaction, operationId,
                planBinding ?? throw new InvalidDataException("Binary dispatch requires an authorized plan binding."),
                planAuthorization,
                initial: state == "accepted_not_dispatched");
        }

        if (state == "accepted_not_dispatched")
        {
            using (SqliteCommand canceled = connection.CreateCommand())
            {
                canceled.Transaction = transaction;
                canceled.CommandText = "SELECT 1 FROM operation_cancellations WHERE operation_id=$id;";
                _ = canceled.Parameters.AddWithValue("$id", operationId);
                if (canceled.ExecuteScalar() is not null)
                {
                    throw new InvalidOperationException("operation_cancel_requested");
                }
            }

            using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                "UPDATE accepted_workflows SET state='dispatch_authorized' WHERE operation_id=$id AND state='accepted_not_dispatched';";
            _ = update.Parameters.AddWithValue("$id", operationId);
            if (update.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("dispatch_authorization_conflict");
            }
        }

        transaction.Commit();
        return new(WorkspaceId, operationId, requestId, digest, sha, baseDirectory, "dispatch_authorized");
    }

    // Called by the host-owned runner's beforeExternalDispatch gate, AFTER its
    // durable write-ahead checkpoint but BEFORE starting external processes.
    // This method never authorizes an operation or starts a runner by itself.
    /// <summary>Binds verified write-ahead checkpoint bytes to an authorized operation.</summary>
    /// <remarks>
    /// Called after durable runner persistence and before external dispatch. The caller holds the runner/execution leases.
    /// The binding confirms possible dispatch intent, not successful launch or completion; a crash still requires recovery.
    /// This method does not acquire leases, schedule work or replace immutable accepted bytes.
    /// </remarks>
    /// <returns>SHA-256 of the bound checkpoint bytes.</returns>
    public string ConfirmRunnerCheckpoint(string operationId, string runDirectory) =>
        ConfirmRunnerCheckpoint(operationId, runDirectory, null);

    internal string ConfirmRunnerCheckpoint(string operationId, string runDirectory,
        StoredPlanAuthorization? planAuthorization,
        WorkflowDispatchBatch? batch = null, IReadOnlyList<string>? planNodeIds = null)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 ||
            !Path.IsPathFullyQualified(runDirectory))
        {
            throw new ArgumentException("Invalid dispatch checkpoint binding.");
        }

        string directory = new WorkspaceReadPaths(workspace).Require(runDirectory);
        bool native = UsesNativeCheckpoint(operationId);
        bool processDomain = GetDomainKind(operationId) == "process";
        using SqliteTransaction transaction = connection.BeginTransaction();
        if (native && UsesWorkflowReceipts(operationId, transaction))
        {
            string receipt = ConfirmIncrementalDispatch(operationId, directory, batch, planAuthorization, planNodeIds,
                transaction);
            transaction.Commit();
            return receipt;
        }

        OperationCheckpointEvidence evidence;
        string hash;
        byte[]? bytes = null;
        if (batch is not null)
        {
            if (!native || !UsesIncrementalWorkflowCheckpoints)
            {
                throw new InvalidOperationException("Dispatch batch requires incremental workflow checkpoints.");
            }

            IncrementalCheckpointRows.Head head =
                IncrementalCheckpointRows.ReadHead(connection, transaction, operationId) ??
                throw new InvalidOperationException("native_checkpoint_missing");
            if (head.Identity != batch.Revision || batch.Nodes.Count == 0 || batch.Nodes.Count > head.Count)
            {
                throw new InvalidDataException("Dispatch batch revision or selection changed.");
            }
        }

        if (native)
        {
            BoundNativeCheckpoint checkpoint = ReadNativeCheckpoint(operationId, transaction);
            if (batch is not null)
            {
                // Epoch 12 still binds the canonical full frame. Validate the new
                // selection against that verified state before using the old gate.
                VerifyDispatchSelection(batch, checkpoint.State.Report);
            }

            evidence = CMakeWorkflowCheckpointEvidenceCodec.DispatchEvidence(checkpoint.State.Report);
            hash = checkpoint.Digest;
        }
        else if (processDomain && UsesNativeProcessCheckpoints)
        {
            bytes = ReadProcessCheckpoint(operationId, directory, transaction);
            evidence = ProcessEvidenceCodec.ForDispatch(bytes);
            hash = Hex(bytes);
        }
        else
        {
            // The runner owns the run lease while its compatibility file is read.
            string path = new WorkspaceReadPaths(workspace).Require(Path.Combine(directory, "run.json"));
            bytes = File.ReadAllBytes(path);
            evidence = checkpointCodec.ForDispatch(bytes);
            hash = Hex(bytes);
        }

        BinaryWorkflowInput? binary = ReadBinaryInput(operationId, transaction);
        if (binary is not null)
        {
            RequireBinaryDispatch(operationId, null, planAuthorization, transaction);
        }

        bool nativeProcessInput = processDomain && UsesNativeJsonAdmission;
        if (nativeProcessInput)
        {
            _ = ReadProcessPlan(operationId, transaction: transaction);
        }

        using (SqliteCommand verify = connection.CreateCommand())
        {
            verify.Transaction = transaction;
            verify.CommandText =
                """
                SELECT a.manifest_sha256,a.state,a.snapshot,s.snapshot_id
                FROM accepted_workflows a
                LEFT JOIN operation_source_snapshots s ON s.operation_id=a.operation_id
                WHERE a.operation_id=$id;
                """;
            _ = verify.Parameters.AddWithValue("$id", operationId);
            using SqliteDataReader reader = verify.ExecuteReader();
            if (!reader.Read())
            {
                throw new KeyNotFoundException("Unknown operation.");
            }

            if (reader.GetString(1) != "dispatch_authorized" ||
                !string.Equals(reader.GetString(0), evidence.SnapshotSha256, StringComparison.OrdinalIgnoreCase) ||
                (!nativeProcessInput &&
                 !string.Equals(binary?.ManifestSha256 ?? Hex((byte[])reader.GetValue(2)), reader.GetString(0),
                     StringComparison.OrdinalIgnoreCase)) ||
                (binary is not null && !PathComparer.Equals(binary.ResultsDirectory, directory)))
            {
                throw new InvalidOperationException("dispatch_checkpoint_mismatch");
            }

            if (!string.Equals(evidence.SourceSnapshotId, reader.IsDBNull(3) ? null : reader.GetString(3),
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException("source_snapshot_dispatch_binding_mismatch");
            }
        }

        using (SqliteCommand prior = connection.CreateCommand())
        {
            prior.Transaction = transaction;
            prior.CommandText = "SELECT run_directory FROM dispatch_checkpoints WHERE operation_id=$id;";
            _ = prior.Parameters.AddWithValue("$id", operationId);
            string? existing = (string?)prior.ExecuteScalar();
            if (existing is not null && !PathComparer.Equals(existing, directory))
            {
                throw new InvalidOperationException("dispatch_run_directory_conflict");
            }
        }

        using (SqliteCommand bind = connection.CreateCommand())
        {
            bind.Transaction = transaction;
            bind.CommandText = """
                               INSERT INTO dispatch_checkpoints(operation_id,run_directory,checkpoint_sha256,checkpoint_bytes)
                               VALUES ($id,$dir,$hash,$bytes)
                               ON CONFLICT(operation_id) DO UPDATE SET checkpoint_sha256=excluded.checkpoint_sha256,
                                   checkpoint_bytes=excluded.checkpoint_bytes;
                               """;
            _ = bind.Parameters.AddWithValue("$id", operationId);
            _ = bind.Parameters.AddWithValue("$dir", directory);
            _ = bind.Parameters.AddWithValue("$hash", hash);
            _ = bind.Parameters.AddWithValue("$bytes", processDomain ? bytes : DBNull.Value);
            _ = bind.ExecuteNonQuery();
        }

        if (processDomain && UsesNativeProcessCheckpoints)
        {
            BindProcessLaunchIntents(operationId, hash, ProcessEvidenceCodec.Read(bytes!), transaction);
        }

        transaction.Commit();
        return hash;
    }

    [SuppressMessage("Design", "CA1034",
        Justification =
            "Store-scoped terminal ledger row containing the verified report digest; it is consumed by durable execution and read-side verification.")]
    public sealed record Finalization(string RunDirectory, string ReportSha256, string State, int ExitCode);

    public Finalization? GetFinalization(string operationId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT run_directory,report_sha256,terminal_state,exit_code FROM operation_finalizations WHERE operation_id=$id;";
        _ = command.Parameters.AddWithValue("$id", operationId);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read()
            ? new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3))
            : null;
    }

    // Only a normal runner return and a durable terminal report can finalize.
    /// <summary>Commits terminal state only from verified runner report bytes bound to this operation.</summary>
    /// <remarks>
    /// The caller must hold execution ownership and provide the final run report after worker cleanup.
    /// Only exit codes 0, 1 and 130 finalize succeeded, failed or canceled evidence.
    /// Do not call from a generic catch/finally to guess an interrupted outcome; leave uncertain work recoverable.
    /// </remarks>
    public Finalization FinalizeExecution(string operationId, string runDirectory, int exitCode)
    {
        if (UsesNativeWorkflowReports && ReadBinaryInput(operationId) is not null)
        {
            throw new InvalidOperationException("Native execution requires retained terminal report evidence.");
        }

        WorkspaceReadPaths paths = new(workspace);
        string directory = paths.Require(runDirectory);
        if (IsNativeProcess(operationId))
        {
            byte[] frame = ReadProcessCheckpoint(operationId, directory);
            OperationCheckpointEvidence terminal = ProcessEvidenceCodec.ForFinalization(frame, exitCode);
            ProcessOperationReport report = ProcessEvidenceCodec.Read(frame);
            ProcessArtifactReader.VerifyOutputs(paths, directory, report);
            return CommitFinalization(operationId, directory, exitCode, terminal,
                Hex(ProjectProcessReport(report)), processTerminal: frame);
        }

        byte[] bytes = File.ReadAllBytes(paths.Require(Path.Combine(directory, "run.json")));
        OperationCheckpointEvidence evidence = checkpointCodec.ForFinalization(bytes, exitCode);
        return CommitFinalization(operationId, directory, exitCode, evidence, Hex(bytes));
    }

    private Finalization CommitFinalization(string operationId, string directory, int exitCode,
        OperationCheckpointEvidence evidence, string hash, NativeReportReference? native = null,
        byte[]? processTerminal = null)
    {
        string terminalState = evidence.TerminalState ??
                               throw new InvalidDataException("Missing terminal operation evidence.");
        using SqliteTransaction tx = connection.BeginTransaction();
        ReceiptDispatchBinding? receipt = UsesWorkflowReceipts(operationId, tx)
            ? ReadReceiptBinding(operationId, tx) ?? throw new InvalidOperationException("finalization_receipt_missing")
            : null;
        using (SqliteCommand check = connection.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = """
                                SELECT a.state,a.manifest_sha256,r.run_directory,d.run_directory
                                FROM accepted_workflows a
                                LEFT JOIN operation_results_reservations r ON r.operation_id=a.operation_id
                                LEFT JOIN dispatch_checkpoints d ON d.operation_id=a.operation_id
                                WHERE a.operation_id=$id;
                                """;
            _ = check.Parameters.AddWithValue("$id", operationId);
            using SqliteDataReader reader = check.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(2) || (receipt is null && reader.IsDBNull(3)) ||
                reader.GetString(0) != "dispatch_authorized" ||
                !string.Equals(reader.GetString(1), evidence.SnapshotSha256, StringComparison.OrdinalIgnoreCase) ||
                !PathComparer.Equals(reader.GetString(2), directory) ||
                !PathComparer.Equals(receipt?.Directory ?? reader.GetString(3), directory) ||
                (receipt is not null && receipt.Receipt.Attempt > evidence.ResumeCount))
            {
                throw new InvalidOperationException("operation_report_binding_mismatch");
            }
        }

        using (SqliteCommand decision = connection.CreateCommand())
        {
            decision.Transaction = tx;
            decision.CommandText = "SELECT 1 FROM operation_reconciliations WHERE operation_id=$id;";
            _ = decision.Parameters.AddWithValue("$id", operationId);
            if (decision.ExecuteScalar() is not null)
            {
                using SqliteCommand attempt = connection.CreateCommand();
                attempt.Transaction = tx;
                attempt.CommandText = "SELECT 1 FROM operation_resume_attempts WHERE operation_id=$id;";
                _ = attempt.Parameters.AddWithValue("$id", operationId);
                if (attempt.ExecuteScalar() is null || evidence.ResumeCount < 1)
                {
                    throw new InvalidOperationException("operation_reconciliation_conflict");
                }
            }
        }

        using (SqliteCommand prior = connection.CreateCommand())
        {
            prior.Transaction = tx;
            prior.CommandText =
                "SELECT run_directory,report_sha256,terminal_state,exit_code FROM operation_finalizations WHERE operation_id=$id;";
            _ = prior.Parameters.AddWithValue("$id", operationId);
            using SqliteDataReader reader = prior.ExecuteReader();
            if (reader.Read())
            {
                if (!PathComparer.Equals(reader.GetString(0), directory) ||
                    reader.GetString(1) != hash || reader.GetString(2) != terminalState ||
                    reader.GetInt32(3) != exitCode)
                {
                    throw new InvalidOperationException("operation_finalization_conflict");
                }

                reader.Close();
                if (native != ReadNativeReportReference(operationId, tx))
                {
                    throw new InvalidOperationException("operation_native_report_conflict");
                }

                if (processTerminal is not null &&
                    !ReadProcessCheckpoint(operationId, directory, tx, terminal: true).AsSpan()
                        .SequenceEqual(processTerminal))
                {
                    throw new InvalidOperationException("operation_native_report_conflict");
                }

                tx.Commit();
                return new(directory, hash, terminalState, exitCode);
            }
        }

        using (SqliteCommand insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText =
                "INSERT INTO operation_finalizations(operation_id,run_directory,report_sha256,terminal_state,exit_code) VALUES($id,$dir,$hash,$status,$exit);";
            _ = insert.Parameters.AddWithValue("$id", operationId);
            _ = insert.Parameters.AddWithValue("$dir", directory);
            _ = insert.Parameters.AddWithValue("$hash", hash);
            _ = insert.Parameters.AddWithValue("$status", terminalState);
            _ = insert.Parameters.AddWithValue("$exit", exitCode);
            _ = insert.ExecuteNonQuery();
        }

        if (native is not null)
        {
            InsertNativeReportReference(operationId, native, tx);
        }

        if (processTerminal is not null)
        {
            InsertProcessTerminal(operationId, processTerminal, tx);
        }

        // Eligibility joins the intent saved at admission to this finalization.
        // Both become visible together at this commit.
        ActivateHistoryOnFinalization(tx, operationId);
        tx.Commit();
        return new(directory, hash, terminalState, exitCode);
    }

    /// <summary>Returns the canonical dispatch checkpoint hash when available, never a receipt hash.</summary>
    /// <remarks>Epoch 13 may retain only a historical receipt once its checkpoint revision changes.</remarks>
    public (string RunDirectory, string CheckpointSha256)? GetDispatchCheckpoint(string operationId)
    {
        if (UsesWorkflowReceipts(operationId))
        {
            RecoveryInspection inspected = InspectRecovery(operationId);
            return inspected.RunDirectory is { } directory && inspected.CheckpointSha256 is { } hash
                ? (directory, hash)
                : null;
        }

        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT run_directory,checkpoint_sha256 FROM dispatch_checkpoints WHERE operation_id=$id;";
        _ = command.Parameters.AddWithValue("$id", operationId);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    /// <summary>Returns exact retained dispatch bytes only after verifying their stored SHA-256.</summary>
    /// <remarks>
    /// Used to distinguish never-admitted process nodes from uncertain effects during recovery. Missing bytes
    /// in legacy rows cannot authorize resume. The returned array is detached from SQLite storage.
    /// </remarks>
    internal byte[] GetProcessDispatchCheckpointBytes(string operationId)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT checkpoint_bytes,checkpoint_sha256 FROM dispatch_checkpoints WHERE operation_id=$id;";
        _ = cmd.Parameters.AddWithValue("$id", operationId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0))
        {
            throw new InvalidOperationException("process_recovery_evidence_missing");
        }

        byte[] bytes = (byte[])reader.GetValue(0);
        return !string.Equals(Hex(bytes), reader.GetString(1), StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidDataException("Process dispatch evidence changed.")
            : bytes;
    }

    // All execution paths open a writable ledger, which creates this additive table for older workspaces.
    internal string[] GetWorkflowSelection(string operationId)
    {
        if (UsesNativeSelections)
        {
            return ReadNativeSelection(operationId);
        }

        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT node_ids FROM workflow_selections WHERE operation_id=$id;";
        _ = command.Parameters.AddWithValue("$id", operationId);
        return command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize(json, OperationLedgerJson.Default.StringArray)
              ?? throw new InvalidDataException("Missing accepted workflow selection.")
            : [];
    }

    /// <summary>Returns the immutable accepted snapshot bytes, independent of the current manifest file.</summary>
    public byte[] GetSnapshot(string operationId) => ReadSnapshot(operationId, int.MaxValue);

    private void VerifyLegacyDispatch(string operationId, string sha, SqliteTransaction transaction)
    {
        using SqliteCommand verify = connection.CreateCommand();
        verify.Transaction = transaction;
        verify.CommandText = "SELECT snapshot FROM accepted_workflows WHERE operation_id=$id;";
        _ = verify.Parameters.AddWithValue("$id", operationId);
        byte[] snapshot = (byte[]?)verify.ExecuteScalar() ??
                          throw new InvalidDataException("Missing manifest snapshot.");
        if (!string.Equals(Hex(snapshot), sha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Admission snapshot integrity failure.");
        }
    }

    internal byte[] ReadSnapshot(string operationId, int maximumBytes)
    {
        if (ReadBinaryInput(operationId) is not null)
        {
            throw new InvalidOperationException("Native binary workflows have no legacy snapshot.");
        }

        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT length(snapshot),manifest_sha256,snapshot FROM accepted_workflows WHERE operation_id=$id;";
        _ = command.Parameters.AddWithValue("$id", operationId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new KeyNotFoundException("Unknown operation.");
        }

        if (reader.GetInt64(0) > maximumBytes)
        {
            throw new InvalidDataException("Accepted snapshot exceeds the requested size limit.");
        }

        byte[] bytes = (byte[])reader.GetValue(2);
        return !string.Equals(Hex(bytes), reader.GetString(1), StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidDataException("Admission snapshot integrity failure.")
            : bytes;
    }

    private void Execute(Action<SqliteCommand> configure)
    {
        using SqliteCommand command = connection.CreateCommand();

        // Keep schema statements literal at their call sites, separate from bound query values.
        configure(command);

        _ = command.ExecuteNonQuery();
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    /// <summary>Closes this ledger connection; does not delete durable records or cancel execution.</summary>
    public void Dispose()
    {
        try
        {
            connection.Dispose();
        }
        finally
        {
            deploymentLease?.Dispose();
        }
    }
}