using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.Pipelines;
using CMakeWorkflow.Pipelines.Persistence;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-sdk-pipeline-migration-");
using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
CancellationToken ct = deadline.Token;
try
{
    string root = OperatingSystem.IsMacOS() && temp.FullName.StartsWith("/var/", StringComparison.Ordinal)
        ? "/private" + temp.FullName
        : temp.FullName;
    string ledgerPath = Path.Combine(root, "historical.db");
    string backupPath = Path.Combine(root, "historical.backup");
    string planPath = Path.Combine(root, "migration.plan");
    PipelineDocument document = new()
    {
        SchemaVersion = 1,
        Name = "release",
        Stages =
        [
            new() { Id = "build", Kind = "workflow", Workflow = new() { Manifest = "workflow.json" } },
            new()
            {
                Id = "existing",
                Kind = "github.actions",
                GitHubActions = new()
                {
                    Mode = "attach",
                    RunId = 1234,
                    RunAttempt = 2,
                    Repository = "org/repo",
                    Workflow = "ci.yaml",
                    ExpectedHeadSha = new('2', 40)
                }
            }
        ]
    };
    string workspace = OperatingSystem.IsWindows() ? @"C:\workspace" : "/workspace";
    PipelineChildLaunch launch = new(workspace, Path.Combine(workspace, "workflow.json"), new string('B', 64), 1,
        Path.Combine(workspace, "results"));
    PipelineRunSnapshot reserved;
    using (PipelineLedger ledger = new(ledgerPath))
    {
        PipelineRunSnapshot run = ledger.Accept("lost-reply", document);
        PipelineRunSnapshot watching = ledger.WatchExistingGitHub(run.OperationId, "existing", run.Revision);
        reserved = ledger.ReserveWorkflow(run.OperationId, "build", watching.Revision, launch);
    }

    // Same historical v2 fixture transformation used by PipelineMigrationTests.
    // This is test-only generation of the original persisted boundary.
    string original = PipelineManifest.ToJson(document);
    using (SqliteConnection connection = Open(ledgerPath))
    using (SqliteCommand command = connection.CreateCommand())
    {
        command.CommandText = """
            DROP TABLE pipeline_manifests;
            DROP TABLE pipeline_provider_attempts;
            ALTER TABLE pipeline_stages ADD COLUMN external_reference TEXT;
            ALTER TABLE pipeline_runs ADD COLUMN manifest_json TEXT NOT NULL DEFAULT '';
            UPDATE pipeline_runs SET manifest_json=$json;
            UPDATE pipeline_stages SET external_reference=$external WHERE stage_id='existing';
            PRAGMA application_id=0;
            DROP TABLE experiment_result_documents;
            DROP TABLE experiment_result_artifacts;
            DROP TABLE experiment_results;
            PRAGMA user_version=2;
            """;
        _ = command.Parameters.AddWithValue("$json", original);
        _ = command.Parameters.AddWithValue("$external", reserved.Stages.Single(stage => stage.Id == "existing").ExternalReference);
        _ = command.ExecuteNonQuery();
    }

    Directory.Delete(ledgerPath + ".documents", recursive: true);
    PipelineStorageAdministration storage = new();
    PipelineMigrationApproval plan = await storage.PlanAsync(new(ledgerPath, planPath), ct);
    Check(plan.Sha256 == Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(plan.PlanPath, ct))),
        "Exact binary plan approval digest");
    Check(ReadScalar(ledgerPath, "PRAGMA user_version;") is 2L &&
        (string?)ReadScalar(ledgerPath, "SELECT manifest_json FROM pipeline_runs;") == original,
        "Plan did not migrate source");
    await RefuseAsync<IOException>(() => storage.PlanAsync(new(ledgerPath, planPath), ct));
    OfflinePipelineMigrationRequest request = new(ledgerPath, plan.PlanPath, plan.Sha256, backupPath);
    await RefuseAsync<InvalidDataException>(() => storage.ApplyOfflineAsync(request with { ApprovalSha256 = new string('0', 64) }, ct));
    Check(!File.Exists(backupPath), "Mismatched approval did not publish backup");
    Execute(ledgerPath, "UPDATE pipeline_runs SET name='changed-after-plan';");
    await RefuseAsync<InvalidDataException>(() => storage.ApplyOfflineAsync(request, ct));
    Check(!File.Exists(backupPath), "Changed source fingerprint did not publish backup");
    Execute(ledgerPath, "UPDATE pipeline_runs SET name='release';");
    using (CancellationTokenSource canceled = new())
    {
        canceled.Cancel();
        await RefuseAsync<OperationCanceledException>(() => storage.ApplyOfflineAsync(request, canceled.Token));
    }
    Check(!File.Exists(backupPath), "Canceled cutover did not publish backup");

    // Real shared deployment ownership lock, exactly the sidecar used by a live ledger.
    using (FileStream owned = new(ledgerPath + ".cmwf-storage.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
    {
        await RefuseAsync<IOException>(() => storage.ApplyOfflineAsync(request, ct));
        Check(!File.Exists(backupPath) && ReadScalar(ledgerPath, "PRAGMA user_version;") is 2L,
            "Exclusive migration refused a current owner");
    }

    PipelineMigrationResult result = await storage.ApplyOfflineAsync(request, ct);
    Check(result.LedgerPath == ledgerPath && result.BackupPath == backupPath && result.ApprovalSha256 == plan.Sha256,
        "Typed committed migration result");
    Check(await storage.ApplyOfflineAsync(request, ct) == result, "Exact approved retry converged");
    Check((string?)ReadScalar(backupPath, "SELECT manifest_json FROM pipeline_runs;") == original,
        "Backup preserved exact historical bytes");
    Check(ReadScalar(ledgerPath, "SELECT count(*) FROM pragma_table_info('pipeline_runs') WHERE name='manifest_json';") is 0L &&
        ReadScalar(ledgerPath, "SELECT count(*) FROM pipeline_migration;") is 1L,
        "Native ledger has only one committed migration receipt and no authoritative JSON");
    using PipelineLedger migrated = new(ledgerPath);
    PipelineRunSnapshot reopened = migrated.Get(reserved.OperationId);
    Check(reopened.OperationId == reserved.OperationId && reopened.ClientRequestId == reserved.ClientRequestId &&
        reopened.ManifestSha256 == reserved.ManifestSha256 && reopened.Revision == reserved.Revision &&
        reopened.Stages.SequenceEqual(reserved.Stages) && reopened.ManifestDocument is not null &&
        migrated.GetChildLaunch(reopened.OperationId, "build") == launch, "Migrated durable identities and child evidence");
    Check(migrated.Accept(reopened.ClientRequestId, document).OperationId == reopened.OperationId, "Lost-reply duplicate remained idempotent");
    Console.WriteLine("PASS package-only offline pipeline planning, approval/ownership refusal, verified backup, binary cutover and retry.");
}
finally
{
    temp.Delete(recursive: true);
}

static SqliteConnection Open(string path)
{
    SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    connection.Open();
    return connection;
}

static object? ReadScalar(string path, string sql)
{
    using SqliteConnection connection = Open(path);
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar();
}

static void Execute(string path, string sql)
{
    using SqliteConnection connection = Open(path);
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = sql;
    _ = command.ExecuteNonQuery();
}

static void Check(bool condition, string description)
{
    if (!condition)
    {
        throw new InvalidOperationException(description);
    }
}

static async Task RefuseAsync<T>(Func<Task> operation) where T : Exception
{
    try
    {
        await operation();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException("Expected refusal: " + typeof(T).Name);
}
