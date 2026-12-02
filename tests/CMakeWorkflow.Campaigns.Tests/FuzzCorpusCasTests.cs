using System.Diagnostics;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Campaigns.FuzzCorpus;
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
        Console.WriteLine("Indexed fuzz corpus publication, deduplication, projection independence, corruption refusal and migration passed.");
    }

    private static async Task ExerciseAsync(string run, bool migrate, CancellationToken ct)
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
        }
        await FuzzRunCampaign.PublishReportAsync(run, report);
        byte[] original = await File.ReadAllBytesAsync(marker, ct);
        CampaignTerminalEvidence before = CampaignTerminalEvidence.Decode(original);
        string plan = run + ".plan";
        string backup = run + ".terminal.backup";
        string? approval = null;
        if (migrate)
        {
            approval = await FuzzCorpusStorageMigration.PlanAsync(run, plan, ct);
            await RejectAsync(() => FuzzCorpusStorageMigration.ApplyAsync(run, plan, new string('0', 64), backup,
                static _ => Task.CompletedTask, ct));
            await InterruptAsync("fuzz-corpus-migration-before-commit", approval);
            Check((await File.ReadAllBytesAsync(marker, ct)).AsSpan().SequenceEqual(original), "Corpus precommit changed authority.");
            await InterruptAsync("fuzz-corpus-migration-after-commit", approval);
        }
        CampaignTerminalEvidence after = CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(marker, ct));
        Check(after.IsIndexedFuzzCorpus && after.FinalCorpusDocumentId == before.FinalCorpusDocumentId &&
            after.ResultDocumentId == before.ResultDocumentId && after.ReportSha256 == before.ReportSha256,
            "Indexed corpus cutover changed document identities.");
        Check(CampaignTerminalEvidence.Decode(after.Encode()) == after, "Indexed corpus terminal roundtrip failed.");
        if (migrate)
        {
            Check(after.HistoricalTerminalSha256 == Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original)),
                "Indexed corpus migration changed historical identity.");
        }
        string blob = FuzzCorpusPayloads.BlobPath(run, digest);
        Check(Directory.GetFiles(Path.GetDirectoryName(blob)!).Length == 1, "Corpus payloads were not deduplicated.");
        Directory.Delete(corpus, recursive: true);
        File.Delete(Path.Combine(run, "report.json"));
        File.Delete(Path.Combine(run, "final-corpus.json"));
        if (approval is not null)
        {
            await FuzzCorpusStorageMigration.ApplyAsync(run, plan, approval, backup, static _ => Task.CompletedTask, ct);
        }
        string merged = run + ".merged";
        Check(await FuzzRunCampaign.MergeAsync(run, merged, ct) == 0 && Directory.GetFiles(merged).Length == 1 &&
            (await File.ReadAllBytesAsync(Directory.GetFiles(merged).Single(), ct)).AsSpan().SequenceEqual(payload),
            "Merge depends on the mutable corpus directory.");
        await File.AppendAllTextAsync(blob, "corruption", ct);
        await RejectAsync(() => FuzzRunCampaign.MergeAsync(run, merged, ct));
        await File.WriteAllBytesAsync(blob, payload, ct);
        string indexPath = Path.Combine(FuzzCorpusPayloads.RootPath(run), "actions", "index.sqlite");
        using (SqliteConnection db = new(new SqliteConnectionStringBuilder { DataSource = indexPath, Pooling = false }.ToString()))
        {
            await db.OpenAsync(ct);
            using SqliteCommand sql = db.CreateCommand();
            sql.CommandText = "DELETE FROM corpus_payloads;";
            _ = await sql.ExecuteNonQueryAsync(ct);
        }
        await RejectAsync(() => FuzzRunCampaign.MergeAsync(run, merged, ct));

        async Task InterruptAsync(string point, string approved)
        {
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
