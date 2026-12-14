using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

internal static class FuzzCorpusStorageMigration
{
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Guard(string path)
    {
        // Unlike the system temporary directory alias, none of the run-local
        // namespace or external approval paths may be redirected.
        ArtifactStoreFiles.RequireUnredirected(path);
        return path;
    }

    private static string Marker(string run) => Guard(Path.Combine(Guard(Path.Combine(run,
        CampaignTerminalEvidence.DirectoryName)), CampaignTerminalEvidence.FileName));

    private static FileStream Lease(string run) => File.Open(Guard(Path.Combine(Guard(Path.Combine(run,
            CampaignTerminalEvidence.DirectoryName)), ".lock")), FileMode.OpenOrCreate, FileAccess.ReadWrite,
        FileShare.None);

    private static string External(string run, string path)
    {
        string absolute = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(run, absolute);
        if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative))
        {
            throw new ArgumentException("Corpus migration plan and backup must be outside the run.");
        }

        for (string? item = absolute; item is not null; item = Path.GetDirectoryName(item))
        {
            _ = Guard(item);
        }

        return absolute;
    }

    private static async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        using FileStream stream = File.OpenRead(Guard(path));
        if (stream.Length is < 1 or > 16_777_224)
        {
            throw new InvalidDataException("Invalid corpus migration evidence length.");
        }

        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    private static byte[] Plan(string run, byte[] marker)
    {
        using MemoryStream bytes = new();
        using (BinaryWriter writer = new(bytes, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("cmwf-fuzz-corpus-storage-v1");
            writer.Write(run);
            writer.Write(Hash(marker));
        }

        return bytes.ToArray();
    }

    private static async Task PublishNewAsync(string path, byte[] bytes, CancellationToken ct)
    {
        string stage = Guard(path + "." + Guid.NewGuid().ToString("N"));
        try
        {
            await DurableByteWriter.WriteAsync(stage, bytes, ct);
            DurableByteWriter.PublishNewFile(stage, path);
        }
        finally
        {
            File.Delete(stage);
            File.Delete(stage + ".tmp");
        }
    }

    private static CampaignTerminalEvidence Original(byte[] bytes)
    {
        CampaignTerminalEvidence terminal = CampaignTerminalEvidence.Decode(bytes);
        return terminal.Campaign == "fuzz" && terminal.ResultDocumentId is not null &&
               terminal.FinalCorpusDocumentId is not null && terminal.FinalCorpusInventorySha256 is not null &&
               !terminal.IsIndexedFuzzCorpus
            ? terminal
            : throw new InvalidDataException("Corpus migration requires a v4 fuzz completion with a bound inventory.");
    }

    private static async Task<FuzzRunReport> VerifyOriginalAsync(string run, CampaignTerminalEvidence terminal,
        CancellationToken ct)
    {
        await CampaignTrialEvidence.VerifyAsync(run, terminal, null, ct);
        FuzzRunReport report = await FuzzRunDocuments.ReadResultAsync(run, terminal, null, ct);
        await FuzzRunCampaign.VerifyCorpusSnapshotAsync(run, Path.Combine(run, "corpus"), report, null, ct);
        IReadOnlyDictionary<string, string> entries = await FuzzRunDocuments.ReadCorpusAsync(run,
            terminal.FinalCorpusDocumentId!, terminal.FinalCorpusInventorySha256!, null, ct);
        return entries.Count == report.FinalInputs
            ? report
            : throw new InvalidDataException("Corpus count differs from the terminal result.");
    }

    private static CampaignTerminalEvidence Upgraded(CampaignTerminalEvidence terminal, byte[] marker) => terminal with
    {
        IsIndexedFuzzCorpus = true,
        HistoricalTerminalSha256 = terminal.HistoricalTerminalSha256 ?? Hash(marker)
    };

    internal static async Task<string> PlanAsync(string run, string planPath, CancellationToken ct)
    {
        run = BuildTreeOwnership.CanonicalPath(run);
        planPath = External(run, planPath);
        using FileStream lease = Lease(run);
        byte[] marker = await ReadAsync(Marker(run), ct);
        _ = await VerifyOriginalAsync(run, Original(marker), ct);
        byte[] plan = Plan(run, marker);
        await PublishNewAsync(planPath, plan, ct);
        return Hash(plan);
    }

    internal static async Task ApplyAsync(string run, string planPath, string digest, string backup,
        Func<string, Task> fault, CancellationToken ct)
    {
        run = BuildTreeOwnership.CanonicalPath(run);
        planPath = External(run, planPath);
        backup = External(run, backup);
        byte[] plan = await ReadAsync(planPath, ct);
        if (Hash(plan) != digest)
        {
            throw new InvalidDataException("Corpus migration approval differs from the plan.");
        }

        using FileStream lease = Lease(run);
        string path = Marker(run);
        byte[] current = await ReadAsync(path, ct);
        CampaignTerminalEvidence terminal = CampaignTerminalEvidence.Decode(current);
        byte[] marker = terminal.IsIndexedFuzzCorpus ? await ReadAsync(backup, ct) : current;
        CampaignTerminalEvidence old = Original(marker);
        if (!plan.AsSpan().SequenceEqual(Plan(run, marker)))
        {
            throw new InvalidDataException("Corpus migration source differs from the approved original.");
        }

        CampaignTerminalEvidence expected = Upgraded(old, marker);
        if (terminal.IsIndexedFuzzCorpus)
        {
            if (terminal != expected)
            {
                throw new InvalidDataException("Corpus migration receipt differs from the approved original.");
            }
        }
        else
        {
            FuzzRunReport report = await VerifyOriginalAsync(run, old, ct);
            if (!File.Exists(backup))
            {
                await PublishNewAsync(backup, marker, ct);
            }

            if (!(await ReadAsync(backup, ct)).AsSpan().SequenceEqual(marker))
            {
                throw new InvalidDataException("Corpus migration backup differs from the approved original.");
            }

            IReadOnlyDictionary<string, string> entries = await FuzzRunDocuments.ReadCorpusAsync(run,
                old.FinalCorpusDocumentId!, old.FinalCorpusInventorySha256!, null, ct);
            await FuzzCorpusPayloads.PublishAsync(run, old.FinalCorpusInventorySha256!, entries, null, ct);
            report.IndexedCorpus = true;
            await FuzzCorpusPayloads.VerifyAsync(run, report, null, ct);
            await fault("fuzz-corpus-migration-before-commit");
            _ = Guard(path + ".tmp");
            await DurableByteWriter.WriteAsync(path, expected.Encode(), ct);
            await fault("fuzz-corpus-migration-after-commit");
        }

        CampaignTerminalEvidence reopened = CampaignTerminalEvidence.Decode(await ReadAsync(path, ct));
        if (reopened != expected)
        {
            throw new InvalidDataException("Corpus migration terminal changed during publication.");
        }

        FuzzRunReport retained = await FuzzRunCampaign.ReadReportAsync(run, null, ct);
        await FuzzCorpusPayloads.VerifyAsync(run, retained, null, ct);
    }
}