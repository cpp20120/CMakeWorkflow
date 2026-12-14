using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Pipelines;
using CMakeWorkflow.Pipelines.Persistence;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;

internal static class PipelineMigrationTests
{
    internal static async Task RunAsync(string? nativeCli = null, string? faultCli = null)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-pipeline-migration-");
        try
        {
            // macOS can expose its temporary directory through /var.
            string root = OperatingSystem.IsMacOS() && temp.FullName.StartsWith("/var/", StringComparison.Ordinal)
                ? "/private" + temp.FullName
                : temp.FullName;
            await CheckConcurrentAdmissionAsync(Path.Combine(root, "parallel.db"), ct);
            if (nativeCli is null)
            {
                await CheckHistoricalVersionsAsync(root, ct);
            }

            string historical = Path.Combine(root, "historical.db");
            string backup = Path.Combine(root, "historical.backup");
            string plan = Path.Combine(root, "changes.plan");
            PipelineRunSnapshot reserved = SeedHistorical(historical, out PipelineChildLaunch launch, out string json);
            Check(ReadScalar(historical, static sql => sql.CommandText = "PRAGMA user_version;") is 2L,
                "Historical fixture version is incorrect.");
            Check(ReadScalar(historical, static sql => sql.CommandText = "PRAGMA journal_mode;") is "wal",
                "Historical fixture must start in WAL mode.");
            ExpectInvalid(() => new PipelineLedger(historical).Dispose());
            using (PipelineLedger reader = PipelineLedger.OpenReadOnly(historical))
            {
                Check(reader.Get(reserved.OperationId).ManifestJson == json,
                    "Historical read changed the original bytes.");
            }

            string approval = nativeCli is null
                ? await PipelineLedger.PlanMigrationAsync(historical, plan, ct)
                : (await RunCommandAsync(nativeCli, ["pipeline", "storage", "plan", historical, plan], ct)).Trim();
            string[] apply = ["pipeline", "storage", "apply", historical, plan, approval, backup, "--offline"];
            if (nativeCli is not null && faultCli is not null)
            {
                await InterruptAsync(faultCli, apply, "pipeline-migration-before-commit", root, ct);
                RequireOldLedger();
                await InterruptAsync(faultCli, apply, "pipeline-migration-after-commit", root, ct);
                RequireCommittedLedger();
                _ = await RunCommandAsync(nativeCli, apply, ct);
            }
            else
            {
                ExpectInvalid(() =>
                    PipelineLedger.ApplyMigration(historical, plan, new string('0', 64), backup, _ => { }, ct));
                Check(!File.Exists(backup), "Rejected approval published a backup.");
                UnexpectedAt("pipeline-migration-before-commit");
                RequireOldLedger();
                UnexpectedAt("pipeline-migration-after-commit");
                RequireCommittedLedger();
                PipelineLedger.ApplyMigration(historical, plan, approval, backup, _ => { }, ct);
            }

            Check(
                (string?)ReadScalar(backup,
                    static sql => sql.CommandText = "SELECT manifest_json FROM pipeline_runs;") == json,
                "Backup does not preserve exact historical JSON.");
            Check(
                ReadScalar(historical,
                        static sql =>
                            sql.CommandText =
                                "SELECT count(*) FROM pragma_table_info('pipeline_runs') WHERE name='manifest_json';")
                    is
                    0L,
                "Native schema retained an authoritative JSON column.");
            Check(
                ReadScalar(historical,
                    static sql => sql.CommandText = "SELECT count(*) FROM pipeline_migration;") is 1L,
                "Duplicate migration receipt.");
            VerifyLegacySqlFenced(historical);

            using PipelineLedger migrated = new(historical);
            Check(ReadScalar(historical, static sql => sql.CommandText = "PRAGMA journal_mode;") is "wal",
                "Runtime use did not enable WAL on the migrated ledger.");
            PipelineRunSnapshot reopened = migrated.Get(reserved.OperationId);
            Check(reopened.OperationId == reserved.OperationId &&
                  reopened.ClientRequestId == reserved.ClientRequestId &&
                  reopened.ManifestSha256 == reserved.ManifestSha256 && reopened.Revision == reserved.Revision &&
                  reopened.Stages.SequenceEqual(reserved.Stages) && reopened.ManifestDocument is not null,
                "Pipeline, stage or request identity changed during migration.");
            Check(migrated.GetChildLaunch(reopened.OperationId, "build") == launch, "Migrated child launch changed.");
            PipelineStageSnapshot attested = reopened.Stages.Single(stage => stage.Id == "existing");
            Check(attested.ProviderAttempt == new PipelineProviderAttempt(1234, 2) &&
                  attested.ExternalReference == "github:org/repo:ci.yaml:1234:2:" + new string('2', 40),
                "Historical provider run or attempt changed.");
            PipelineRunSnapshot accepted = migrated.Accept(reopened.ClientRequestId, Document());
            Check(accepted.OperationId == reopened.OperationId, "Admission retry changed the historical operation ID.");
            PipelineRunSnapshot bound =
                migrated.BindChild(reopened.OperationId, "build", reopened.Revision, "child-operation");
            Check(bound.Stages[0].ChildOperationId == "child-operation" &&
                  migrated.GetChildLaunch(bound.OperationId, "build") == launch,
                "Lost-reply recovery did not retain the child dispatch intent.");

            string blob = Path.Combine(historical + ".documents", "blobs", reopened.ManifestDocument!.Blob.Value);
            byte[] original = await File.ReadAllBytesAsync(blob, ct);
            byte[] modified = (byte[])original.Clone();
            modified[^1] ^= 1;
            await File.WriteAllBytesAsync(blob, modified, ct);
            ExpectInvalid(() => migrated.Get(reopened.OperationId));
            File.Delete(blob);
            try
            {
                _ = migrated.Get(reopened.OperationId);
                throw new UnreachableException("Missing pipeline document was accepted.");
            }
            catch (FileNotFoundException)
            {
            }

            await File.WriteAllBytesAsync(blob, original, ct);
            Check(migrated.Get(reopened.OperationId).Revision == bound.Revision,
                "Restored immutable document failed verification.");

            void RequireOldLedger()
            {
                RequireRollbackJournal();
                Check(ReadScalar(historical, static sql => sql.CommandText = "PRAGMA user_version;") is 2L &&
                      (string?)ReadScalar(historical,
                          static sql => sql.CommandText = "SELECT manifest_json FROM pipeline_runs;") == json,
                    "Pre-commit interruption changed the source ledger.");
            }

            void RequireCommittedLedger()
            {
                RequireRollbackJournal();
                Check(ReadScalar(historical, static sql => sql.CommandText = "PRAGMA user_version;") is 5L,
                    "Interrupted committed migration did not leave the cutover readable directly from the ledger.");
            }

            void RequireRollbackJournal()
            {
                Check(!File.Exists(historical + "-wal") && !File.Exists(historical + "-shm") &&
                      ReadScalar(historical, static sql => sql.CommandText = "PRAGMA journal_mode;") is "delete",
                    "Interrupted offline migration left WAL or shared-memory state.");
            }

            void UnexpectedAt(string point)
            {
                try
                {
                    PipelineLedger.ApplyMigration(historical, plan, approval, backup, current =>
                    {
                        if (current == point)
                        {
                            throw new OperationCanceledException(point);
                        }
                    }, ct);
                    throw new UnreachableException("Migration did not reach " + point);
                }
                catch (OperationCanceledException error) when (error.Message == point)
                {
                }
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        Console.WriteLine("Pipeline migration, fencing, concurrent admission, recovery and blob integrity passed.");
    }

    internal static void CheckCodec()
    {
        CheckAssemblyBoundaries();
        PipelineDocument doc = Document();
        byte[] frame = PipelineNativeManifest.Encode(doc);
        PipelineDocument decoded = PipelineNativeManifest.Decode(frame);
        Check(frame.AsSpan().SequenceEqual(PipelineNativeManifest.Encode(decoded)) &&
              PipelineManifest.ToJson(doc) == PipelineManifest.ToJson(decoded),
            "Pipeline codec changed the exact projection.");

        byte[] trailing = [.. frame, 0];
        try
        {
            _ = PipelineNativeManifest.Decode(trailing);
            throw new UnreachableException("Pipeline codec accepted trailing bytes.");
        }
        catch (Exception error) when (error is InvalidDataException or FormatException)
        {
        }
    }

    private static void CheckAssemblyBoundaries()
    {
        Assembly definition = typeof(PipelineDocument).Assembly;
        Assembly authoring = typeof(PipelineManifest).Assembly;
        Assembly serialization = typeof(PipelineNativeManifest).Assembly;
        Assembly storage = typeof(DocumentStore).Assembly;
        Check(definition.GetName().Name == "CMakeWorkflow.Pipelines.Definition" &&
              typeof(PipelinePlanner).Assembly == definition && typeof(PipelinePlan).Assembly == definition &&
              typeof(PipelineStage).Assembly == definition,
            "Pipeline definition or planner has the wrong assembly owner.");
        Check(authoring.GetName().Name == "CMakeWorkflow.Pipelines" &&
              serialization.GetName().Name == "CMakeWorkflow.Pipelines.Serialization",
            "Pipeline authoring or native codec has the wrong assembly owner.");
        Check(!definition.GetReferencedAssemblies().Any(static reference => reference.Name is { } name &&
                                                                            (name == "CMakeWorkflow" ||
                                                                             name.StartsWith("CMakeWorkflow.",
                                                                                 StringComparison.Ordinal) ||
                                                                             name.StartsWith("Capnp.",
                                                                                 StringComparison.Ordinal) ||
                                                                             name.StartsWith("Microsoft.Data.Sqlite",
                                                                                 StringComparison.Ordinal))),
            "Pipeline definition depends on infrastructure.");
        Check(!authoring.GetReferencedAssemblies().Any(static reference => reference.Name is { } name &&
                                                                           (name == "CMakeWorkflow" ||
                                                                            (name.StartsWith("CMakeWorkflow.",
                                                                                 StringComparison.Ordinal) &&
                                                                             name !=
                                                                             "CMakeWorkflow.Pipelines.Definition") ||
                                                                            name.StartsWith("Capnp.",
                                                                                StringComparison.Ordinal) ||
                                                                            name.StartsWith("Microsoft.Data.Sqlite",
                                                                                StringComparison.Ordinal))),
            "Pipeline authoring depends on infrastructure.");
        Check(!serialization.GetReferencedAssemblies().Any(static reference => reference.Name is { } name &&
                                                                               (name == "CMakeWorkflow" ||
                                                                                   (name.StartsWith("CMakeWorkflow.",
                                                                                           StringComparison.Ordinal) &&
                                                                                       name is not (
                                                                                           "CMakeWorkflow.Pipelines.Definition"
                                                                                           or "CMakeWorkflow.Binary.Capnp"
                                                                                           )) ||
                                                                                   name.StartsWith(
                                                                                       "Microsoft.Data.Sqlite",
                                                                                       StringComparison.Ordinal))),
            "Pipeline codec depends on orchestration or storage.");
        Check(!storage.GetReferencedAssemblies().Any(static reference => reference.Name is "CMakeWorkflow.Pipelines" or
                "CMakeWorkflow.Pipelines.Persistence" or "CMakeWorkflow.Pipelines.Coordinator" or
                "CMakeWorkflow.Pipelines.GitHub" or "CMakeWorkflow.Pipelines.Federation"),
            "Document storage depends on pipeline orchestration or persistence.");
        Console.WriteLine(
            "Pipeline definition, authoring, serialization and document storage assembly boundaries passed.");
    }

    private static PipelineDocument Document() => new()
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
            },
            new()
            {
                Id = "publish",
                Kind = "github.actions",
                DependsOn = ["build"],
                GitHubActions = new()
                {
                    Mode = "dispatch",
                    Repository = "org/repo",
                    Workflow = "ci.yaml",
                    ExpectedHeadSha = new('1', 40),
                    Ref = "refs/heads/main",
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["z"] = "", ["a"] = "é" }
                }
            }
        ]
    };

    private static async Task CheckConcurrentAdmissionAsync(string path, CancellationToken ct)
    {
        static PipelineRunSnapshot Admit(string path, string request)
        {
            using PipelineLedger ledger = new(path);
            return ledger.Accept(request, Document());
        }

        PipelineRunSnapshot[] runs = await Task.WhenAll(
            Task.Run(() => Admit(path, "same"), ct),
            Task.Run(() => Admit(path, "same"), ct),
            Task.Run(() => Admit(path, "distinct"), ct));
        Check(runs[0].OperationId == runs[1].OperationId && runs[0].OperationId != runs[2].OperationId &&
              runs[0].ManifestDocument is { } document && runs.All(run => run.ManifestDocument == document),
            "Concurrent admission did not preserve distinct instance and shared document identities.");
        string expected =
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PipelineManifest.ToJson(Document()))));
        Check(runs.All(run => run.ManifestSha256 == expected && run.ManifestDocument!.Blob.Value != expected),
            "Public and binary persistence identities were conflated.");
    }

    private static async Task CheckHistoricalVersionsAsync(string root, CancellationToken ct)
    {
        foreach (int version in new[] { 1, 3, 4 })
        {
            string path = Path.Combine(root,
                "version-" + version.ToString(System.Globalization.CultureInfo.InvariantCulture));
            PipelineRunSnapshot original = SeedHistorical(path, out _, out _, version);
            string plan = path + ".plan";
            string backup = path + ".backup";
            string approval = await PipelineLedger.PlanMigrationAsync(path, plan, ct);
            PipelineLedger.ApplyMigration(path, plan, approval, backup, _ => { }, ct);
            using PipelineLedger migrated = new(path);
            PipelineRunSnapshot run = migrated.Get(original.OperationId);
            Check(run.OperationId == original.OperationId && run.ManifestSha256 == original.ManifestSha256,
                "Historical format changed operation identity.");
            if (version == 1)
            {
                Check(migrated.GetChildLaunch(run.OperationId, "build") is null,
                    "Unpinned historical launch acquired fabricated evidence.");
            }
            else
            {
                ExperimentEvidence? result = migrated.ReadExperimentEvidence(run.ClientRequestId);
                Check(result?.Operation == "historical-child" && (version == 3
                        ? result.Report.Span.SequenceEqual("original-report"u8) && result.Document is null
                        : result.Report.IsEmpty && result.Document is not null),
                    "Historical experiment result evidence changed.");
            }
        }
    }

    private static PipelineRunSnapshot SeedHistorical(string path, out PipelineChildLaunch launch, out string original,
        int version = 2)
    {
        string workspace = OperatingSystem.IsWindows() ? @"C:\workspace" : "/workspace";
        launch = new(workspace, Path.Combine(workspace, "workflow.json"), new string('B', 64), 1,
            Path.Combine(workspace, "results"));
        PipelineRunSnapshot reserved;
        using (PipelineLedger ledger = new(path))
        {
            PipelineRunSnapshot run = ledger.Accept("lost-reply", Document());
            PipelineRunSnapshot watching = ledger.WatchExistingGitHub(run.OperationId, "existing", run.Revision);
            reserved = ledger.ReserveWorkflow(run.OperationId, "build", watching.Revision, launch);
            if (version >= 3)
            {
                RecordFixtureResult(ledger, reserved);
            }
        }

        original = PipelineManifest.ToJson(Document());
        using SqliteConnection connection = Open(path);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
                              DROP TABLE pipeline_manifests;
                              DROP TABLE pipeline_provider_attempts;
                              ALTER TABLE pipeline_stages ADD COLUMN external_reference TEXT;
                              ALTER TABLE pipeline_runs ADD COLUMN manifest_json TEXT NOT NULL DEFAULT '';
                              UPDATE pipeline_runs SET manifest_json=$json;
                              UPDATE pipeline_stages SET external_reference=$external WHERE stage_id='existing';
                              PRAGMA application_id=0;
                              """;
        _ = command.Parameters.AddWithValue("$json", original);
        _ = command.Parameters.AddWithValue("$external",
            reserved.Stages.Single(stage => stage.Id == "existing").ExternalReference);
        _ = command.ExecuteNonQuery();
        Action<SqliteCommand> historicalSchema = version switch
        {
            1 => static sql => sql.CommandText = """
                                                 DROP TABLE experiment_result_documents;
                                                 DROP TABLE experiment_result_artifacts;
                                                 DROP TABLE experiment_results;
                                                 DROP TABLE pipeline_child_launches;
                                                 PRAGMA user_version=1;
                                                 """,
            2 => static sql => sql.CommandText = """
                                                 DROP TABLE experiment_result_documents;
                                                 DROP TABLE experiment_result_artifacts;
                                                 DROP TABLE experiment_results;
                                                 PRAGMA user_version=2;
                                                 """,
            3 => static sql => sql.CommandText = """
                                                 DROP TABLE experiment_result_documents;
                                                 ALTER TABLE experiment_results DROP COLUMN native_format;
                                                 UPDATE experiment_results SET report=$report, artifact_count=1;
                                                 DELETE FROM experiment_result_artifacts WHERE artifact_id='native-report';
                                                 PRAGMA user_version=3;
                                                 """,
            _ => static sql =>
                sql.CommandText = "ALTER TABLE experiment_results DROP COLUMN native_format; PRAGMA user_version=4;"
        };
        historicalSchema(command);
        _ = command.Parameters.AddWithValue("$report", "original-report"u8.ToArray());
        _ = command.ExecuteNonQuery();
        Directory.Delete(path + ".documents", recursive: true);
        return reserved;
    }

    private static void RecordFixtureResult(PipelineLedger ledger, PipelineRunSnapshot reserved)
    {
        const string child = "historical-child";
        string sha = Convert.ToHexString(SHA256.HashData("original-report"u8));
        PipelineRunSnapshot bound = ledger.BindChild(reserved.OperationId, "build", reserved.Revision, child);
        _ = ledger.RecordOutcome(bound.OperationId, "build", bound.Revision, true,
            $"child-report:{child}:sha256:{sha}");
        ExperimentReportDocument report = new(new string('e', 64), new string('f', 64), 100);
        ledger.RecordExperimentEvidence(reserved.ClientRequestId, new ExperimentEvidence(child, sha, "Indexed",
            ReadOnlyMemory<byte>.Empty,
            [
                new("report", "report", null, "run.json", "original-report"u8.Length, 0, sha),
                new("native-report", "native-report", null, "execution-report.capnp", report.Size, 0, report.Blob)
            ], report));
    }

    private static void VerifyLegacySqlFenced(string path)
    {
        using SqliteConnection connection = Open(path);
        using SqliteCommand query = connection.CreateCommand();
        query.CommandText = "SELECT manifest_json FROM pipeline_runs;";
        try
        {
            _ = query.ExecuteScalar();
            throw new UnreachableException("An already-open historical reader can still select authoritative JSON.");
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 1)
        {
        }
    }

    private static SqliteConnection Open(string path)
    {
        SqliteConnection connection =
            new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static object? ReadScalar(string path, Action<SqliteCommand> configure)
    {
        using SqliteConnection connection = Open(path);
        using SqliteCommand command = connection.CreateCommand();
        configure(command);
        return command.ExecuteScalar();
    }

    private static async Task InterruptAsync(string cli, string[] arguments, string point, string root,
        CancellationToken ct)
    {
        string marker = Path.Combine(root, point);
        ProcessStartInfo start = StartInfo(cli, arguments);
        start.Environment["CMAKEWORKFLOW_TEST_FAULT"] = point;
        start.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
        _ = start.Environment.Remove("CMAKEWORKFLOW_TEST_NODE");
        using Process child = Process.Start(start) ?? throw new UnreachableException("Cannot start fault CLI.");
        try
        {
            while (!File.Exists(marker) && !child.HasExited)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            }

            Check(!child.HasExited && File.Exists(marker),
                "Pipeline fault CLI missed " + point +
                (child.HasExited ? await child.StandardError.ReadToEndAsync(ct) : ""));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            await child.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static async Task<string> RunCommandAsync(string cli, string[] arguments, CancellationToken ct)
    {
        using Process child = Process.Start(StartInfo(cli, arguments)) ??
                              throw new UnreachableException("Cannot start CLI.");
        Task<string> output = child.StandardOutput.ReadToEndAsync(ct);
        Task<string> error = child.StandardError.ReadToEndAsync(ct);
        await child.WaitForExitAsync(ct);
        Check(child.ExitCode == 0, "Pipeline CLI failed: " + await error);
        return await output;
    }

    private static ProcessStartInfo StartInfo(string cli, string[] arguments)
    {
        ProcessStartInfo start = new(Path.GetFullPath(cli))
        { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static void ExpectInvalid(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            return;
        }

        throw new UnreachableException("Invalid pipeline operation was accepted.");
    }

    private static void Check(bool success, string diagnostic)
    {
        if (!success)
        {
            throw new UnreachableException(diagnostic);
        }
    }
}
