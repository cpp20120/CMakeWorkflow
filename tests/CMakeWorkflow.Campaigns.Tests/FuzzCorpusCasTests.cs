using System.Diagnostics;
using System.Security.Cryptography;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using Microsoft.Data.Sqlite;

internal static class FuzzCorpusCasTests
{
    internal static async Task RunAsync(string root)
    {
        // The root supplied by Path.GetTempPath can be a system alias on macOS.
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal))
        {
            root = "/private" + root;
        }

        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        await ExerciseAsync(Path.Combine(root, "indexed-corpus"), migrate: false, ct);
        await ExerciseAsync(Path.Combine(root, "migrated-corpus"), migrate: true, ct);
        Console.WriteLine(
            "Indexed fuzz corpus publication, deduplication, projection independence, corruption refusal and migration passed.");
    }

    internal static async Task RunProcessAcceptanceAsync(string root, string cli, string fault, CancellationToken ct)
    {
        await ExerciseAsync(Path.Combine(root, "process-migrated-corpus"), migrate: true, ct, cli, fault);
        Console.WriteLine(
            "Indexed corpus process termination at both commit boundaries, restart, History and CAS collection passed.");
    }

    private static async Task ExerciseAsync(string run, bool migrate, CancellationToken ct, string? cli = null,
        string? fault = null)
    {
        string corpus = Directory.CreateDirectory(Path.Combine(run, "corpus")).FullName;
        string native = Directory.CreateDirectory(Path.Combine(run, CampaignTerminalEvidence.DirectoryName)).FullName;
        string marker = Path.Combine(native, CampaignTerminalEvidence.FileName);
        byte[] payload = [0, 1, 2, 0, 255];
        string seed = Path.Combine(corpus, "seed");
        await File.WriteAllBytesAsync(seed, payload, ct);
        await File.WriteAllBytesAsync(Path.Combine(corpus, "duplicate"), payload, ct);
        string digest = await CommandExecution.Sha256Async(seed, ct);
        Dictionary<string, string> entries = new(StringComparer.Ordinal) { ["seed"] = digest, ["duplicate"] = digest };
        DateTimeOffset now = DateTimeOffset.UtcNow;
        FuzzRunReport report = new()
        {
            SchemaVersion = 1,
            Layer = "ranges",
            Backend = "libfuzzer",
            Target = "dagflow_fuzz_ranges",
            Status = "succeeded",
            StartedAt = now,
            FinishedAt = now,
            FinalInputs = 2,
            FinalCorpusSha256 = new string('a', 64)
        };
        if (migrate)
        {
            await FuzzRunCampaign.StageCorpusAsync(run, report, entries, null, ct);
        }
        else
        {
            await FuzzRunCampaign.StageIndexedCorpusAsync(run, report, entries, null, ct);
            await FuzzRunCampaign.StageIndexedCorpusAsync(run, report, entries, null, ct);
            Dictionary<string, string> conflict = new(StringComparer.Ordinal) { ["seed"] = digest };
            string conflictInventory = Convert.ToHexStringLower(SHA256.HashData(FuzzCorpusInventory.Encode(conflict)));
            await RejectAsync(() => FuzzCorpusPayloads.PublishAsync(run, conflictInventory, conflict, null, ct));
            string stagedBlob = FuzzCorpusPayloads.BlobPath(run, digest);
            File.Delete(stagedBlob);
            try
            {
                await FuzzRunCampaign.PublishReportAsync(run, report);
                throw new UnreachableException("Published v8 with a missing retained payload.");
            }
            catch (FileNotFoundException)
            {
                Check(!File.Exists(marker), "An invalid indexed corpus produced terminal authority.");
            }

            await File.WriteAllBytesAsync(stagedBlob, payload, ct);
        }

        CampaignTrialEvidence? trials = null;
        if (migrate)
        {
            trials = CampaignTrialEvidence.Begin(run, "fuzz", "report.json", new Dictionary<string, string?>());
            CommandResult observed =
                await trials.RunAsync("dotnet", ["--version"], run, TimeSpan.FromSeconds(15), null, ct);
            Check(observed.ExitCode == 0 && !observed.TimedOut, "The historical fixture did not record its trial.");
        }

        await FuzzRunCampaign.PublishReportAsync(run, report, trials: trials);
        byte[] original = await File.ReadAllBytesAsync(marker, ct);
        CampaignTerminalEvidence before = CampaignTerminalEvidence.Decode(original);
        string plan = run + ".plan";
        string backup = run + ".terminal.backup";
        string root = Path.GetDirectoryName(run)!;
        string history = run + ".sqlite";
        string? originalSource = null;
        string? approval = null;
        string[]? apply = null;
        if (migrate)
        {
            approval = cli is null
                ? await FuzzCorpusStorageMigration.PlanAsync(run, plan, ct)
                : await CampaignFaultFixture.RunAsync(cli, root,
                    ["dagflow", "fuzz", "corpus-storage", "plan", run, plan], ct);
            apply = ["dagflow", "fuzz", "corpus-storage", "apply", run, plan, approval, backup, "--offline"];
            if (cli is not null)
            {
                string imported =
                    await CampaignFaultFixture.RunAsync(cli, root, ["history", "import", run, "--db", history], ct);
                Check(imported.Contains("Imported 1; unchanged 0; skipped 0.", StringComparison.Ordinal), imported);
                originalSource = await ReadHistorySourceAsync(history, ct);
            }

            await RejectAsync(() => FuzzCorpusStorageMigration.ApplyAsync(run, plan, new string('0', 64), backup,
                static _ => Task.CompletedTask, ct));
            await File.WriteAllBytesAsync(marker, (before with { FinishedAt = before.FinishedAt.AddTicks(1) }).Encode(),
                ct);
            await RejectAsync(() => FuzzCorpusStorageMigration.ApplyAsync(run, plan, approval, backup,
                static _ => Task.CompletedTask, ct));
            await File.WriteAllBytesAsync(marker, original, ct);
            await InterruptAsync("fuzz-corpus-migration-before-commit", approval);
            Check((await File.ReadAllBytesAsync(marker, ct)).AsSpan().SequenceEqual(original),
                "Corpus precommit changed authority.");
            await InterruptAsync("fuzz-corpus-migration-after-commit", approval);
            Check((await File.ReadAllBytesAsync(backup, ct)).AsSpan().SequenceEqual(original),
                "Corpus backup changed the approved terminal.");
        }

        CampaignTerminalEvidence after = CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(marker, ct));
        Check(after.IsIndexedFuzzCorpus && after.FinalCorpusDocumentId == before.FinalCorpusDocumentId &&
              after.FinalCorpusInventorySha256 == before.FinalCorpusInventorySha256 &&
              after.ResultDocumentId == before.ResultDocumentId && after.ResultBlobId == before.ResultBlobId &&
              after.TrialJournal == before.TrialJournal && after.TrialEvidenceSha256 == before.TrialEvidenceSha256 &&
              after.ReportSha256 == before.ReportSha256,
            "Indexed corpus cutover changed document identities.");
        Check(CampaignTerminalEvidence.Decode(after.Encode()) == after, "Indexed corpus terminal roundtrip failed.");
        if (migrate)
        {
            Check(
                after.HistoricalTerminalSha256 ==
                Convert.ToHexStringLower(SHA256.HashData(original)),
                "Indexed corpus migration changed historical identity.");
        }

        string blob = FuzzCorpusPayloads.BlobPath(run, digest);
        Check(Directory.GetFiles(Path.GetDirectoryName(blob)!).Length == 1, "Corpus payloads were not deduplicated.");
        FuzzRunReport retained = await FuzzRunCampaign.ReadReportAsync(run, null, ct);
        using (FuzzCorpusPayloads.Snapshot snapshot =
               await FuzzCorpusPayloads.OpenSnapshotAsync(run, retained, null, ct))
        {
            await File.WriteAllTextAsync(Path.Combine(snapshot.DirectoryPath, "seed"), "modified copy", ct);
            Check((await File.ReadAllBytesAsync(blob, ct)).AsSpan().SequenceEqual(payload),
                "A materialized input changed the immutable blob.");
        }

        using (CancellationTokenSource materialization = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            try
            {
                using FuzzCorpusPayloads.Snapshot snapshot = await FuzzCorpusPayloads.OpenSnapshotAsync(run, retained,
                    path =>
                    {
                        if (Path.GetFileName(path) == "seed" &&
                            Path.GetFileName(Path.GetDirectoryName(path)!)
                                .StartsWith("corpus-view-", StringComparison.Ordinal))
                        {
                            materialization.Cancel();
                        }
                    }, materialization.Token);
                throw new UnreachableException("Corpus materialization ignored cancellation.");
            }
            catch (OperationCanceledException) when (materialization.IsCancellationRequested)
            {
                Check(!Directory.EnumerateDirectories(native, "corpus-view-*").Any(),
                    "Canceled corpus views were retained.");
            }
        }

        Directory.Delete(corpus, recursive: true);
        File.Delete(Path.Combine(run, "report.json"));
        File.Delete(Path.Combine(run, "final-corpus.json"));
        if (approval is not null)
        {
            if (cli is null)
            {
                await FuzzCorpusStorageMigration.ApplyAsync(run, plan, approval, backup, static _ => Task.CompletedTask,
                    ct);
            }
            else
            {
                _ = await CampaignFaultFixture.RunAsync(cli, root, apply!, ct);
                string[] import = ["history", "import", run, "--db", history];
                _ = await CampaignFaultFixture.RunAsync(cli, root, import, ct);
                Check(await ReadHistorySourceAsync(history, ct) == originalSource,
                    "Cutover changed the indexed History source.");
                string unchanged = await CampaignFaultFixture.RunAsync(cli, root, import, ct);
                Check(unchanged.Contains("Imported 0; unchanged 1; skipped 0.", StringComparison.Ordinal), unchanged);
                await VerifyCollectionAsync(cli, run, blob, payload, ct);
            }
        }

        string merged = run + ".merged";
        Check(await FuzzRunCampaign.MergeAsync(run, merged, ct) == 0 && Directory.GetFiles(merged).Length == 1 &&
              (await File.ReadAllBytesAsync(Directory.GetFiles(merged).Single(), ct)).AsSpan().SequenceEqual(payload),
            "Merge depends on the mutable corpus directory.");
        await File.AppendAllTextAsync(blob, "corruption", ct);
        await RejectAsync(() => FuzzRunCampaign.MergeAsync(run, merged, ct));
        await File.WriteAllBytesAsync(blob, payload, ct);
        string indexPath = Path.Combine(FuzzCorpusPayloads.RootPath(run), "actions", "index.sqlite");
        using (SqliteConnection db =
               new(new SqliteConnectionStringBuilder { DataSource = indexPath, Pooling = false }.ToString()))
        {
            await db.OpenAsync(ct);
            using SqliteCommand sql = db.CreateCommand();
            sql.CommandText = "DELETE FROM corpus_payloads;";
            _ = await sql.ExecuteNonQueryAsync(ct);
        }

        await RejectAsync(() => FuzzRunCampaign.MergeAsync(run, merged, ct));

        async Task InterruptAsync(string point, string approved)
        {
            if (fault is not null)
            {
                await CampaignFaultFixture.InterruptAsync(fault, root, apply!, point, ct);
                return;
            }

            try
            {
                await FuzzCorpusStorageMigration.ApplyAsync(run, plan, approved, backup,
                    seen => seen == point ? throw new OperationCanceledException(point) : Task.CompletedTask, ct);
            }
            catch (OperationCanceledException error) when (error.Message == point)
            {
                return;
            }

            throw new UnreachableException("Corpus migration missed fault boundary: " + point);
        }
    }

    private static async Task<string> ReadHistorySourceAsync(string history, CancellationToken ct)
    {
        string connection = new SqliteConnectionStringBuilder
        {
            DataSource = history,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        using SqliteConnection db = new(connection);
        await db.OpenAsync(ct);
        using SqliteCommand sql = db.CreateCommand();
        sql.CommandText = "SELECT source_hash FROM runs;";
        return await sql.ExecuteScalarAsync(ct) as string ??
               throw new UnreachableException("History source identity is missing.");
    }

    private static async Task VerifyCollectionAsync(string cli, string run, string blob, byte[] payload,
        CancellationToken ct)
    {
        string store = FuzzCorpusPayloads.RootPath(run);
        string[] collect = ["cas", store, "gc", "--apply"];
        byte[] orphanBytes = Guid.NewGuid().ToByteArray();
        string orphan = FuzzCorpusPayloads.BlobPath(run, Convert.ToHexStringLower(SHA256.HashData(orphanBytes)));
        await File.WriteAllBytesAsync(orphan, orphanBytes, ct);
        string stage = Directory.CreateDirectory(Path.Combine(store, "staging", Guid.NewGuid().ToString("N"))).FullName;
        await File.WriteAllBytesAsync(Path.Combine(stage, "payload"), orphanBytes, ct);
        byte[] substituted = (byte[])payload.Clone();
        substituted[0] ^= 0xff;
        await File.WriteAllBytesAsync(blob, substituted, ct);
        await RejectCollectionAsync();
        await File.WriteAllBytesAsync(blob, payload, ct);

        string indexConnection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(store, "actions", "index.sqlite"),
            Pooling = false
        }.ToString();
        using (SqliteConnection db = new(indexConnection))
        {
            await db.OpenAsync(ct);
            using SqliteCommand sql = db.CreateCommand();
            sql.CommandText = "PRAGMA user_version=1;";
            _ = await sql.ExecuteNonQueryAsync(ct);
            await RejectCollectionAsync();
            sql.CommandText = "PRAGMA user_version=2;";
            _ = await sql.ExecuteNonQueryAsync(ct);
            sql.CommandText = "DELETE FROM corpus_payloads;";
            _ = await sql.ExecuteNonQueryAsync(ct);
            await RejectCollectionAsync();
            sql.CommandText = "INSERT INTO corpus_payloads(blob,size) VALUES($blob,$size);";
            _ = sql.Parameters.AddWithValue("$blob", Path.GetFileName(blob));
            _ = sql.Parameters.AddWithValue("$size", payload.Length);
            _ = await sql.ExecuteNonQueryAsync(ct);
        }

        FuzzRunReport report = await FuzzRunCampaign.ReadReportAsync(run, null, ct);
        Task<string> collection = CampaignFaultFixture.RunAsync(cli, run, collect, ct);
        Task copy = VerifyCopyAsync();
        await Task.WhenAll(collection, copy);
        Check(File.Exists(blob) && !File.Exists(orphan) && !Directory.Exists(stage),
            "Collection did not preserve the shared payload and remove unretained data.");

        async Task VerifyCopyAsync()
        {
            using FuzzCorpusPayloads.Snapshot snapshot =
                await FuzzCorpusPayloads.OpenSnapshotAsync(run, report, null, ct);
            byte[] copyBytes = await File.ReadAllBytesAsync(Path.Combine(snapshot.DirectoryPath, "seed"), ct);
            Check(copyBytes.AsSpan().SequenceEqual(payload), "Collection interfered with corpus materialization.");
        }

        async Task RejectCollectionAsync()
        {
            CommandResult result =
                await CommandExecution.RunAsync(cli, collect, run, TimeSpan.FromMinutes(1), null, ct);
            Check(result.ExitCode != 0 && !result.TimedOut && File.Exists(blob) && File.Exists(orphan),
                "Collection did not fail before sweeping invalid retention evidence.");
        }
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (InvalidDataException)
        {
            return;
        }

        throw new UnreachableException("Invalid indexed corpus evidence accepted.");
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new UnreachableException(message);
        }
    }
}