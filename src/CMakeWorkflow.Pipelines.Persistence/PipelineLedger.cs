using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Pipelines.Persistence;

/// <summary>Local SQLite journal of immutable pipeline admissions and stage transitions.</summary>
/// <remarks>
/// This store does not execute, validate external evidence, or contact remote providers. Only a trusted
/// Host adapter should record outcomes after checking their authoritative source. One ledger instance
/// is not safe for concurrent method calls; separate connections coordinate via SQLite transactions.
/// Before reconciling interrupted dispatches, the caller must establish exclusive Host ownership.
/// </remarks>
public sealed partial class PipelineLedger : IDisposable
{
    private const int MaxManifestBytes = 1024 * 1024;
    private readonly SqliteConnection db;
    private readonly FileStream? deployment;
    private readonly DocumentStore? documents;

    private const int NativeVersion = 5;
    private const int ApplicationId = 0x434d5750;

    private const string ManifestReferences = """
                                              CREATE TABLE pipeline_manifests (
                                                  operation_id TEXT PRIMARY KEY REFERENCES pipeline_runs(operation_id),
                                                  document_id TEXT NOT NULL CHECK(length(document_id)=64),
                                                  blob_id TEXT NOT NULL CHECK(length(blob_id)=64),
                                                  canonical_sha256 TEXT NOT NULL CHECK(length(canonical_sha256)=64),
                                                  stored_length INTEGER NOT NULL CHECK(stored_length BETWEEN 16 AND 16777224)
                                              ) STRICT, WITHOUT ROWID;
                                              """;

    private const string StateSchema = """
                                       CREATE TABLE IF NOT EXISTS pipeline_runs (
                                           operation_id TEXT NOT NULL PRIMARY KEY,
                                           client_request_id TEXT NOT NULL UNIQUE,
                                           manifest_sha256 TEXT NOT NULL,
                                           name TEXT NOT NULL,
                                           revision INTEGER NOT NULL CHECK (revision >= 0),
                                           created_at TEXT NOT NULL
                                       );
                                       CREATE TABLE IF NOT EXISTS pipeline_stages (
                                           operation_id TEXT NOT NULL,
                                           stage_id TEXT NOT NULL,
                                           kind TEXT NOT NULL,
                                           status TEXT NOT NULL CHECK (status IN (
                                               'pending', 'dispatch_intent', 'waiting_external', 'succeeded',
                                               'failed', 'outcome_unknown')),
                                           revision INTEGER NOT NULL CHECK (revision >= 0),
                                           child_request_id TEXT,
                                           child_operation_id TEXT,
                                           evidence_reference TEXT,
                                           PRIMARY KEY (operation_id, stage_id),
                                           FOREIGN KEY (operation_id) REFERENCES pipeline_runs(operation_id)
                                       );
                                       CREATE TABLE IF NOT EXISTS pipeline_events (
                                           operation_id TEXT NOT NULL,
                                           revision INTEGER NOT NULL CHECK (revision >= 0),
                                           stage_id TEXT,
                                           event_kind TEXT NOT NULL,
                                           recorded_at TEXT NOT NULL,
                                           detail TEXT,
                                           PRIMARY KEY (operation_id, revision),
                                           FOREIGN KEY (operation_id) REFERENCES pipeline_runs(operation_id)
                                       );
                                       CREATE TABLE IF NOT EXISTS pipeline_child_launches (
                                           operation_id TEXT NOT NULL,
                                           stage_id TEXT NOT NULL,
                                           child_request_id TEXT NOT NULL,
                                           workspace_directory TEXT NOT NULL,
                                           manifest TEXT NOT NULL,
                                           manifest_sha256 TEXT NOT NULL,
                                           jobs INTEGER NOT NULL CHECK (jobs > 0),
                                           results_directory TEXT NOT NULL,
                                           PRIMARY KEY (operation_id, stage_id),
                                           FOREIGN KEY (operation_id, stage_id)
                                               REFERENCES pipeline_stages(operation_id, stage_id)
                                       );
                                       """;

    private const string NativeMarker = "PRAGMA application_id=1129142096; PRAGMA user_version=5;";

    public PipelineLedger(string databasePath) : this(databasePath, readOnly: false)
    {
    }

    internal static PipelineLedger OpenReadOnly(string databasePath) => new(databasePath, readOnly: true);

    internal static PipelineLedger OpenGraphReadOnly(string databasePath) =>
        new(databasePath, readOnly: true, graphReadOnly: true);

    private PipelineLedger(string databasePath, bool readOnly, bool graphReadOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        SQLitePCL.Batteries.Init();
        string absolutePath = Path.GetFullPath(databasePath);
        string directory = Path.GetDirectoryName(absolutePath)!;
        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = graphReadOnly ? new Uri(absolutePath).AbsoluteUri + "?immutable=1" : absolutePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        try
        {
            // Experiment pipelines share the controller lease. Standalone pipelines own their ledger lease.
            if (!readOnly)
            {
                deployment = DeploymentStorageLease.Open(ExperimentStorageRoot(absolutePath) ?? absolutePath);
            }

            if (!readOnly)
            {
                _ = Directory.CreateDirectory(directory);
            }

            db.Open();
            using SqliteCommand version =
                Command("SELECT user_version,application_id FROM pragma_user_version,pragma_application_id;");
            long schema;
            long application;
            using (SqliteDataReader format = version.ExecuteReader())
            {
                _ = format.Read();
                schema = format.GetInt64(0);
                application = format.GetInt64(1);
            }

            if (schema == NativeVersion && application == ApplicationId)
            {
                documents = DocumentStore.OpenExistingPipelineStore(DocumentPath(absolutePath));
                if (readOnly)
                {
                    return;
                }
            }
            else if (schema is >= 1 and <= 4 && application == 0)
            {
                if (readOnly)
                {
                    return;
                }

                throw new InvalidDataException(
                    "Historical pipeline ledger requires explicit pipeline storage migration.");
            }
            else if (schema != 0 || application != 0 || readOnly)
            {
                throw new InvalidDataException("Unsupported pipeline ledger format.");
            }

            Execute("PRAGMA busy_timeout=5000;");
            Execute("PRAGMA foreign_keys=ON;");
            using (SqliteCommand journal = Command("PRAGMA journal_mode=WAL;"))
            {
                if (!string.Equals(journal.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Pipeline ledger requires SQLite WAL mode.");
                }
            }

            Execute("PRAGMA synchronous=FULL;");
            if (schema == NativeVersion)
            {
                return;
            }

            using SqliteTransaction tx = db.BeginTransaction();
            // The write lock also serializes first opening from concurrent callers.
            using (SqliteCommand current =
                   Command("SELECT user_version,application_id FROM pragma_user_version,pragma_application_id;", tx))
            using (SqliteDataReader format = current.ExecuteReader())
            {
                _ = format.Read();
                schema = format.GetInt64(0);
                application = format.GetInt64(1);
            }

            if (schema == NativeVersion && application == ApplicationId)
            {
                documents = DocumentStore.OpenExistingPipelineStore(DocumentPath(absolutePath));
                tx.Commit();
                return;
            }

            using (SqliteCommand existing = Command(
                       "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';", tx))
            {
                if (schema != 0 || application != 0 || existing.ExecuteScalar() is not 0L)
                {
                    throw new InvalidDataException("Refusing to claim an existing SQLite database.");
                }
            }

            documents = DocumentStore.InitializePipelineStoreAsync(DocumentPath(absolutePath), CancellationToken.None)
                .GetAwaiter().GetResult();
            Execute(StateSchema + ProviderSchema, tx);
            Execute(ManifestReferences + ResultSchema + ReportDocumentSchema + ResultWriterFence + NativeMarker, tx);

            tx.Commit();
        }
        catch
        {
            db.Dispose();
            deployment?.Dispose();
            throw;
        }
    }

    private static string? ExperimentStorageRoot(string database)
    {
        string directory = Path.GetDirectoryName(database)!;
        return Path.GetFileName(database) == "pipeline.db" &&
               Path.GetFileName(directory) is { Length: 64 } id && id.All(char.IsAsciiHexDigitUpper)
            ? Path.GetDirectoryName(directory)
            : null;
    }

    /// <summary>Atomically accepts one immutable validated manifest; identical request retries return the original run.</summary>
    /// <remarks>A reused clientRequestId with any different serialized manifest is refused; it never creates another run.</remarks>
    public PipelineRunSnapshot Accept(string clientRequestId, PipelineDocument document)
    {
        Identifier(clientRequestId, nameof(clientRequestId));
        ArgumentNullException.ThrowIfNull(document);
        byte[] frame = PipelineNativeManifest.Encode(document);
        PipelineDocument frozen = PipelineNativeManifest.Decode(frame);
        PipelinePlan plan = PipelinePlanner.Plan(frozen);
        // Keep the exact public admission digest contract at the boundary.
        byte[] publicBytes = Encoding.UTF8.GetBytes(PipelineManifest.ToJson(frozen));
        if (publicBytes.Length > MaxManifestBytes)
        {
            throw new ArgumentException("Pipeline manifest exceeds 1 MiB.", nameof(document));
        }

        string hash = Convert.ToHexString(SHA256.HashData(publicBytes));

        using SqliteTransaction tx = db.BeginTransaction();
        string? previousId = FindOperationId(clientRequestId, tx);
        if (previousId is not null)
        {
            PipelineRunSnapshot previous = Read(previousId, tx);
            if (previous.ManifestSha256 != hash ||
                previous.ManifestDocument?.Canonical?.Value != CanonicalManifestHash(frame))
            {
                throw new InvalidOperationException(
                    "clientRequestId already bound to another immutable pipeline manifest.");
            }

            tx.Commit();
            return previous;
        }

        string operationId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        DocumentDescriptor descriptor = PublishManifest(documents!, operationId, hash, frame, CancellationToken.None);
        using (SqliteCommand cmd = Command("""
                                           INSERT INTO pipeline_runs
                                             (operation_id,client_request_id,manifest_sha256,name,revision,created_at)
                                           VALUES ($op,$client,$sha,$name,0,$created);
                                           """, tx))
        {
            Add(cmd, "$op", operationId);
            Add(cmd, "$client", clientRequestId);
            Add(cmd, "$sha", hash);
            Add(cmd, "$name", plan.Name);
            Add(cmd, "$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            _ = cmd.ExecuteNonQuery();
        }

        InsertManifestReference(operationId, descriptor, tx);

        foreach (PipelinePlanStage stage in plan.Stages)
        {
            using SqliteCommand cmd = Command("""
                                              INSERT INTO pipeline_stages (operation_id,stage_id,kind,status,revision)
                                              VALUES ($op,$stage,$kind,'pending',0);
                                              """, tx);
            Add(cmd, "$op", operationId);
            Add(cmd, "$stage", stage.Id);
            Add(cmd, "$kind", stage.Kind);
            _ = cmd.ExecuteNonQuery();
        }

        AppendEvent(operationId, 0, null, "accepted", hash, tx);
        PipelineRunSnapshot created = Read(operationId, tx);
        tx.Commit();
        return created;
    }

    /// <summary>Find the accepted operation by request identity, including after a lost response or restart.</summary>
    public PipelineRunSnapshot? Find(string clientRequestId)
    {
        Identifier(clientRequestId, nameof(clientRequestId));
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        string? id = FindOperationId(clientRequestId, tx);
        PipelineRunSnapshot? snapshot = id is null ? null : Read(id, tx);
        tx.Commit();
        return snapshot;
    }

    /// <summary>Read the immutable manifest, stage states and monotonic revision as one consistent snapshot.</summary>
    public PipelineRunSnapshot Get(string operationId)
    {
        Identifier(operationId, nameof(operationId));
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        PipelineRunSnapshot result = Read(operationId, tx);
        tx.Commit();
        return result;
    }

    /// <summary>Durably reserve a workflow child request *before* any external dispatch is attempted.</summary>
    /// <remarks>After a crash this intent is uncertain; lookup by ChildRequestId, never dispatch again blindly.</remarks>
    public PipelineRunSnapshot ReserveWorkflow(string operationId, string stageId, long expectedRevision) =>
        Transition(operationId, stageId, expectedRevision, "workflow", PipelineStageStates.Pending,
            PipelineStageStates.DispatchIntent, "reserved", childRequestId: ChildRequestId(operationId, stageId));

    /// <summary>Atomically reserve a launch specification and child request ID before invoking Host RPC.</summary>
    /// <remarks>
    /// The old three-argument reservation remains for P2a/manual recovery, but it is not authorized for
    /// coordinator dispatch. This overload pins the exact Host-side admission inputs in the same SQLite transaction.
    /// </remarks>
    public PipelineRunSnapshot ReserveWorkflow(string operationId, string stageId, long expectedRevision,
        PipelineChildLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ValidateLaunch(launch);
        return Transition(operationId, stageId, expectedRevision, "workflow", PipelineStageStates.Pending,
            PipelineStageStates.DispatchIntent, "reserved", childRequestId: ChildRequestId(operationId, stageId),
            launch: launch with { ManifestSha256 = launch.ManifestSha256.ToUpperInvariant() });
    }

    /// <summary>Read the immutable Host-side request parameters bound to a workflow dispatch intent.</summary>
    public PipelineChildLaunch? GetChildLaunch(string operationId, string stageId)
    {
        Identifier(operationId, nameof(operationId));
        Identifier(stageId, nameof(stageId));
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        PipelineRunSnapshot snapshot = Read(operationId, tx);
        PipelineStageSnapshot stage = snapshot.Stages.SingleOrDefault(s => s.Id == stageId)
                                      ?? throw new ArgumentException("Unknown pipeline stage.", nameof(stageId));
        using SqliteCommand cmd = Command("""
                                          SELECT child_request_id,workspace_directory,manifest,manifest_sha256,jobs,results_directory
                                          FROM pipeline_child_launches WHERE operation_id=$op AND stage_id=$stage;
                                          """, tx);
        Add(cmd, "$op", operationId);
        Add(cmd, "$stage", stageId);
        PipelineChildLaunch? launch;
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            if (!reader.Read())
            {
                launch = null;
            }
            else
            {
                if (stage.ChildRequestId != reader.GetString(0))
                {
                    throw new InvalidDataException("Child launch request identity differs from stage intent.");
                }

                launch = new(reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetInt32(4), reader.GetString(5));
                ValidateLaunch(launch);
                ValidateLaunchAgainstManifest(snapshot.ReadManifest(), stageId, launch);
            }
        }

        tx.Commit();
        return launch;
    }

    /// <summary>Bind an already accepted child operation by ID; only a reserved workflow stage may bind.</summary>
    public PipelineRunSnapshot BindChild(string operationId, string stageId, long expectedRevision,
        string childOperationId)
    {
        Identifier(childOperationId, nameof(childOperationId));
        return Transition(operationId, stageId, expectedRevision, "workflow", PipelineStageStates.DispatchIntent,
            PipelineStageStates.WaitingExternal, "child_bound", childOperationId: childOperationId);
    }

    /// <summary>Record the pinned identity of a pre-existing GitHub run to watch; no dispatch or lookup is performed.</summary>
    public PipelineRunSnapshot WatchExistingGitHub(string operationId, string stageId, long expectedRevision)
    {
        Identifier(operationId, nameof(operationId));
        Identifier(stageId, nameof(stageId));
        // The binding is derived only from the exact admitted snapshot, never mutable caller options.
        PipelineRunSnapshot snapshot = Get(operationId);
        PipelineDocument frozen = snapshot.ReadManifest();
        PipelineGitHubActionsStage github = frozen.Stages.Single(s => s.Id == stageId).GitHubActions
                                            ?? throw new InvalidOperationException(
                                                "Stage is not a GitHub Actions attachment.");
        return github.Mode == "attach"
            ? Transition(operationId, stageId, expectedRevision, "github.actions", PipelineStageStates.Pending,
                PipelineStageStates.WaitingExternal, "github_watch_recorded",
                providerAttempt: new(github.RunId, github.RunAttempt))
            : throw new InvalidOperationException("not_a_github_attach_stage");
    }

    /// <summary>Persist GitHub dispatch intent before issuing the one permitted provider POST.</summary>
    /// <remarks>Every subsequent exception or restart must be reconciled by GET, never by another POST.</remarks>
    public PipelineRunSnapshot ReserveGitHubDispatch(string operationId, string stageId, long expectedRevision)
    {
        PipelineRunSnapshot snapshot = Get(operationId);
        PipelineDocument frozen = snapshot.ReadManifest();
        PipelineGitHubActionsStage options = frozen.Stages.Single(s => s.Id == stageId).GitHubActions
                                             ?? throw new InvalidOperationException("not_a_github_dispatch_stage");
        return options.Mode == "dispatch"
            ? Transition(operationId, stageId, expectedRevision, "github.actions", PipelineStageStates.Pending,
                PipelineStageStates.DispatchIntent, "github_dispatch_reserved",
                childRequestId: ChildRequestId(operationId, stageId))
            : throw new InvalidOperationException("not_a_github_dispatch_stage");
    }

    /// <summary>Bind a run ID returned by the provider (or independently correlated via a verified read).</summary>
    /// <remarks>Caller must validate external identity; CAS prevents rebinding or multiple dispatch attempts.</remarks>
    public PipelineRunSnapshot BindGitHubDispatch(string operationId, string stageId, long expectedRevision,
        long runId, int runAttempt)
    {
        if (runId <= 0 || runAttempt != 1)
        {
            throw new ArgumentOutOfRangeException(nameof(runId), "A new dispatch must bind attempt 1.");
        }

        PipelineRunSnapshot snapshot = Get(operationId);
        PipelineDocument frozen = snapshot.ReadManifest();
        PipelineGitHubActionsStage options = frozen.Stages.Single(s => s.Id == stageId).GitHubActions
                                             ?? throw new InvalidOperationException("not_a_github_dispatch_stage");
        return options.Mode == "dispatch"
            ? Transition(operationId, stageId, expectedRevision, "github.actions", PipelineStageStates.DispatchIntent,
                PipelineStageStates.WaitingExternal, "github_dispatch_bound", providerAttempt: new(runId, runAttempt))
            : throw new InvalidOperationException("not_a_github_dispatch_stage");
    }

    /// <summary>Record a trusted adapter's verified terminal outcome, retaining a nonempty evidence reference.</summary>
    /// <remarks>This method does not independently verify the evidence reference. The future Host adapter must do so.</remarks>
    public PipelineRunSnapshot RecordOutcome(string operationId, string stageId, long expectedRevision,
        bool succeeded, string evidenceReference)
    {
        return string.IsNullOrWhiteSpace(evidenceReference) || evidenceReference.Length > 2048
            ? throw new ArgumentException("Nonempty bounded authoritative evidence reference required.",
                nameof(evidenceReference))
            : Transition(operationId, stageId, expectedRevision, null, PipelineStageStates.WaitingExternal,
                succeeded ? PipelineStageStates.Succeeded : PipelineStageStates.Failed,
                succeeded ? "succeeded" : "failed", evidenceReference: evidenceReference);
    }

    /// <summary>Under exclusive Host ownership, quarantine an unacknowledged dispatch without replaying effects.</summary>
    /// <remarks>Does not infer quiescence. Reconciliation is explicit, and the resulting state is not retryable.</remarks>
    public PipelineRunSnapshot QuarantineInterruptedDispatch(string operationId, string stageId,
        long expectedRevision, bool confirmedOwnerQuiescent)
    {
        return !confirmedOwnerQuiescent
            ? throw new InvalidOperationException("Exclusive prior-owner quiescence must be confirmed.")
            : Transition(operationId, stageId, expectedRevision, "workflow", PipelineStageStates.DispatchIntent,
                PipelineStageStates.OutcomeUnknown, "dispatch_outcome_unknown");
    }

    /// <summary>Read the append-only operation journal after the given revision (exclusive).</summary>
    public IReadOnlyList<PipelineLedgerEvent> Events(string operationId, long afterRevision = -1)
    {
        Identifier(operationId, nameof(operationId));
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        _ = Read(operationId, tx); // Require an existing, internally consistent operation.
        using SqliteCommand cmd = Command("""
                                          SELECT revision,stage_id,event_kind,recorded_at,detail FROM pipeline_events
                                          WHERE operation_id=$op AND revision>$after ORDER BY revision;
                                          """, tx);
        Add(cmd, "$op", operationId);
        Add(cmd, "$after", afterRevision);
        List<PipelineLedgerEvent> events = [];
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                events.Add(new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        tx.Commit();
        return events.AsReadOnly();
    }

    private PipelineRunSnapshot Transition(string operationId, string stageId, long expectedRevision,
        string? kind, string requiredState, string nextState, string eventKind,
        string? childRequestId = null, string? childOperationId = null,
        PipelineProviderAttempt? providerAttempt = null, string? evidenceReference = null,
        PipelineChildLaunch? launch = null)
    {
        Identifier(operationId, nameof(operationId));
        Identifier(stageId, nameof(stageId));
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);

        using SqliteTransaction tx = db.BeginTransaction();
        PipelineRunSnapshot previous = Read(operationId, tx);
        if (previous.Revision != expectedRevision)
        {
            throw new InvalidOperationException("stale_pipeline_revision");
        }

        PipelineStageSnapshot stage = previous.Stages.SingleOrDefault(s => s.Id == stageId)
                                      ?? throw new ArgumentException($"Unknown pipeline stage '{stageId}'.",
                                          nameof(stageId));
        if (stage.Status != requiredState || (kind is not null && stage.Kind != kind))
        {
            throw new InvalidOperationException("invalid_pipeline_stage_transition");
        }

        if (requiredState == PipelineStageStates.Pending)
        {
            // An unresolved dispatch anywhere in this operation halts *all* further admissions.
            if (previous.Stages.Any(s => s.Status == PipelineStageStates.OutcomeUnknown))
            {
                throw new InvalidOperationException("pipeline_needs_reconciliation");
            }

            PipelineDocument doc = previous.ReadManifest();
            PipelineStage plannedStage = doc.Stages.Single(s => s.Id == stageId);
            foreach (string parentId in plannedStage.DependsOn)
            {
                PipelineStageSnapshot prerequisite = previous.Stages.Single(s => s.Id == parentId);
                if (prerequisite.Status != PipelineStageStates.Succeeded)
                {
                    throw new InvalidOperationException("pipeline_prerequisite_not_succeeded");
                }
            }
        }

        if (requiredState == PipelineStageStates.WaitingExternal &&
            stage.ChildOperationId is null && stage.ExternalReference is null)
        {
            throw new InvalidDataException("Cannot finish a stage without a persisted external binding.");
        }

        if (launch is not null)
        {
            ValidateLaunchAgainstManifest(previous.ReadManifest(), stageId, launch);
            using SqliteCommand reservation = Command("""
                                                      INSERT INTO pipeline_child_launches
                                                          (operation_id,stage_id,child_request_id,workspace_directory,manifest,
                                                           manifest_sha256,jobs,results_directory)
                                                      VALUES ($op,$stage,$request,$workspace,$manifest,$sha,$jobs,$results);
                                                      """, tx);
            Add(reservation, "$op", operationId);
            Add(reservation, "$stage", stageId);
            Add(reservation, "$request", childRequestId);
            Add(reservation, "$workspace", launch.WorkspaceDirectory);
            Add(reservation, "$manifest", launch.Manifest);
            Add(reservation, "$sha", launch.ManifestSha256);
            Add(reservation, "$jobs", launch.Jobs);
            Add(reservation, "$results", launch.ResultsDirectory);
            _ = reservation.ExecuteNonQuery();
        }

        string? providerReference = null;
        if (providerAttempt is not null)
        {
            providerReference = ProviderReference(previous.ReadManifest(), stageId, providerAttempt);
            InsertProviderAttempt(db, operationId, stageId, providerAttempt, tx);
        }

        using (SqliteCommand cmd = Command("""
                                           UPDATE pipeline_stages SET status=$status, revision=revision+1,
                                               child_request_id=COALESCE($request,child_request_id),
                                               child_operation_id=COALESCE($child,child_operation_id),
                                               evidence_reference=COALESCE($evidence,evidence_reference)
                                           WHERE operation_id=$op AND stage_id=$stage AND status=$previous AND revision=$stageRevision;
                                           """, tx))
        {
            Add(cmd, "$status", nextState);
            Add(cmd, "$request", childRequestId);
            Add(cmd, "$child", childOperationId);
            Add(cmd, "$evidence", evidenceReference);
            Add(cmd, "$op", operationId);
            Add(cmd, "$stage", stageId);
            Add(cmd, "$previous", requiredState);
            Add(cmd, "$stageRevision", stage.Revision);
            if (cmd.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("stale_pipeline_stage_revision");
            }
        }

        using (SqliteCommand cmd = Command("""
                                           UPDATE pipeline_runs SET revision=revision+1
                                           WHERE operation_id=$op AND revision=$revision;
                                           """, tx))
        {
            Add(cmd, "$op", operationId);
            Add(cmd, "$revision", expectedRevision);
            if (cmd.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("stale_pipeline_revision");
            }
        }

        AppendEvent(operationId, expectedRevision + 1, stageId, eventKind,
            evidenceReference ?? childOperationId ?? providerReference ?? childRequestId, tx);
        PipelineRunSnapshot result = Read(operationId, tx);
        tx.Commit();
        return result;
    }

    private PipelineRunSnapshot Read(string operationId, SqliteTransaction tx)
    {
        string requestId;
        string? manifestJson;
        string digest;
        string name;
        long revision;
        using (SqliteCommand cmd = Command(documents is null
                       ? "SELECT client_request_id,manifest_sha256,name,revision,manifest_json FROM pipeline_runs WHERE operation_id=$op;"
                       : "SELECT client_request_id,manifest_sha256,name,revision,NULL FROM pipeline_runs WHERE operation_id=$op;",
                   tx))
        {
            Add(cmd, "$op", operationId);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                throw new KeyNotFoundException($"Unknown pipeline operation '{operationId}'.");
            }

            requestId = reader.GetString(0);
            digest = reader.GetString(1);
            name = reader.GetString(2);
            revision = reader.GetInt64(3);
            manifestJson = Optional(reader, 4);
        }

        DocumentDescriptor? descriptor = null;
        PipelineDocument frozen = documents is null
            ? ReadHistoricalManifest(manifestJson!, digest)
            : ReadNativeManifest(operationId, digest, tx, out descriptor);
        PipelinePlan plan = PipelinePlanner.Plan(frozen);
        if (plan.Name != name)
        {
            throw new InvalidDataException("Pipeline manifest name differs from persisted name.");
        }

        Dictionary<string, PipelineStageSnapshot> stages = new(StringComparer.Ordinal);
        using (SqliteCommand cmd = Command(documents is null
                   ? """
                     SELECT stage_id,kind,status,revision,child_request_id,child_operation_id,
                            external_reference,evidence_reference,NULL,NULL
                     FROM pipeline_stages WHERE operation_id=$op;
                     """
                   : """
                     SELECT s.stage_id,s.kind,s.status,s.revision,s.child_request_id,s.child_operation_id,
                            NULL,s.evidence_reference,p.run_id,p.run_attempt
                     FROM pipeline_stages s LEFT JOIN pipeline_provider_attempts p USING(operation_id,stage_id)
                     WHERE s.operation_id=$op;
                     """, tx))
        {
            Add(cmd, "$op", operationId);
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string stageId = reader.GetString(0);
                PipelineProviderAttempt? attempt =
                    reader.IsDBNull(8) ? null : new(reader.GetInt64(8), reader.GetInt32(9));
                PipelineStageSnapshot stage = new(stageId, reader.GetString(1), reader.GetString(2),
                    reader.GetInt64(3), Optional(reader, 4), Optional(reader, 5),
                    attempt is not null ? ProviderReference(frozen, stageId, attempt) : Optional(reader, 6),
                    Optional(reader, 7))
                {
                    ProviderAttempt = attempt
                };
                if (documents is not null && stage.Kind == "github.actions" && attempt is null &&
                    stage.Status is PipelineStageStates.WaitingExternal or PipelineStageStates.Succeeded
                        or PipelineStageStates.Failed)
                {
                    throw new InvalidDataException("A bound GitHub stage lacks its native provider attempt.");
                }

                if (!stages.TryAdd(stage.Id, stage))
                {
                    throw new InvalidDataException("Duplicate pipeline stage in persisted state.");
                }
            }
        }

        if (stages.Count != plan.Stages.Count)
        {
            throw new InvalidDataException("Pipeline stage count disagrees with immutable manifest.");
        }

        List<PipelineStageSnapshot> ordered = new(plan.Stages.Count);
        foreach (PipelinePlanStage node in plan.Stages)
        {
            if (!stages.TryGetValue(node.Id, out PipelineStageSnapshot? stage) || stage.Kind != node.Kind)
            {
                throw new InvalidDataException($"Missing or mismatched persisted pipeline stage '{node.Id}'.");
            }

            ordered.Add(stage);
        }

        string status = ordered.Any(s => s.Status == PipelineStageStates.OutcomeUnknown) ? "needs_attention"
            : ordered.Any(s => s.Status == PipelineStageStates.DispatchIntent) ? "dispatch_intent"
            : ordered.Any(s => s.Status == PipelineStageStates.WaitingExternal) ? "waiting_external"
            : ordered.Any(s => s.Status == PipelineStageStates.Failed) ? "failed"
            : ordered.All(s => s.Status == PipelineStageStates.Succeeded) ? "succeeded"
            : "pending";
        return new(operationId, requestId, name, digest, manifestJson!, revision, status,
            ordered.AsReadOnly())
        {
            NativeManifest = frozen,
            ManifestDocument = descriptor
        };
    }

    private static string ChildRequestId(string operationId, string stageId)
    {
        Identifier(operationId, nameof(operationId));
        Identifier(stageId, nameof(stageId));
        // Bound the Host request ID even for a 128-character stage ID.
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stageId)));
        return $"pipeline:{operationId}:{digest[..32]}";
    }

    private static void ValidateLaunch(PipelineChildLaunch launch)
    {
        if (string.IsNullOrWhiteSpace(launch.WorkspaceDirectory) || launch.WorkspaceDirectory.Length > 2048 ||
            string.IsNullOrWhiteSpace(launch.Manifest) || launch.Manifest.Length > 2048 ||
            string.IsNullOrWhiteSpace(launch.ResultsDirectory) || launch.ResultsDirectory.Length > 2048 ||
            launch.Jobs <= 0 || launch.ManifestSha256 is null || launch.ManifestSha256.Length != 64 ||
            !launch.ManifestSha256.All(char.IsAsciiHexDigit))
        {
            throw new ArgumentException("Invalid bounded Host workflow launch specification.", nameof(launch));
        }

        string root = Slash(launch.WorkspaceDirectory).TrimEnd('/');
        string manifest = Slash(launch.Manifest);
        string results = Slash(launch.ResultsDirectory);
        if (root.Length == 0 || !Rooted(root) || !SafeSegments(root) ||
            !manifest.StartsWith(root + "/", StringComparison.Ordinal) || !SafeSegments(manifest) ||
            !results.StartsWith(root + "/", StringComparison.Ordinal) || !SafeSegments(results))
        {
            throw new ArgumentException("Host launch paths must be canonical workspace-contained paths.",
                nameof(launch));
        }
    }

    private static void ValidateLaunchAgainstManifest(PipelineDocument document, string stageId,
        PipelineChildLaunch launch)
    {
        PipelineWorkflowStage workflow = document.Stages.Single(s => s.Id == stageId).Workflow
                                         ?? throw new InvalidDataException("Child launch stage is not a workflow.");
        string expected = Slash(launch.WorkspaceDirectory).TrimEnd('/') + "/" + Slash(workflow.Manifest);
        if (!string.Equals(Slash(launch.Manifest), expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("child_manifest_does_not_match_pipeline_snapshot");
        }
    }

    private static string Slash(string value) => value.Replace('\\', '/');

    private static bool Rooted(string path) => path.StartsWith('/') ||
                                               (path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
                                                path[2] == '/');

    private static bool SafeSegments(string path) =>
        !path.Split('/').Skip(1).Any(static part => part is "" or "." or "..");

    private string? FindOperationId(string clientRequestId, SqliteTransaction tx)
    {
        using SqliteCommand cmd = Command("""
                                          SELECT operation_id FROM pipeline_runs WHERE client_request_id=$client;
                                          """, tx);
        Add(cmd, "$client", clientRequestId);
        return cmd.ExecuteScalar() as string;
    }

    private void AppendEvent(string operationId, long revision, string? stageId, string kind,
        string? detail, SqliteTransaction tx)
    {
        using SqliteCommand cmd = Command("""
                                          INSERT INTO pipeline_events (operation_id,revision,stage_id,event_kind,recorded_at,detail)
                                          VALUES ($op,$rev,$stage,$kind,$time,$detail);
                                          """, tx);
        Add(cmd, "$op", operationId);
        Add(cmd, "$rev", revision);
        Add(cmd, "$stage", stageId);
        Add(cmd, "$kind", kind);
        Add(cmd, "$time", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        Add(cmd, "$detail", detail);
        _ = cmd.ExecuteNonQuery();
    }

    [SuppressMessage("Security", "CA2100",
        Justification = "Every SQL statement is a constant literal; values are bound as SQLite parameters.")]
    private SqliteCommand Command(string sql, SqliteTransaction? tx = null)
    {
        SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        return cmd;
    }

    private void Execute(string sql, SqliteTransaction? tx = null)
    {
        using SqliteCommand cmd = Command(sql, tx);
        _ = cmd.ExecuteNonQuery();
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        _ = command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string? Optional(SqliteDataReader reader, int position) =>
        reader.IsDBNull(position) ? null : reader.GetString(position);

    private static void Identifier(string value, string parameter)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128 ||
            !value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            throw new ArgumentException($"Invalid pipeline identifier '{value}'.", parameter);
        }
    }

    public void Dispose()
    {
        try
        {
            db.Dispose();
        }
        finally
        {
            deployment?.Dispose();
        }
    }
}