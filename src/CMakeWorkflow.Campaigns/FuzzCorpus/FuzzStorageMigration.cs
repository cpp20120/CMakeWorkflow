using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

internal static class FuzzStorageMigration
{
    private const string Protocol = "cmwf-fuzz-storage-v1";

    private sealed record Source(byte[] Marker, byte[] Report, string? InventoryName, byte[]? Inventory)
    {
        internal byte[] Plan(string run)
        {
            using MemoryStream bytes = new();
            using (BinaryWriter writer = new(bytes, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(Protocol);
                writer.Write(run);
                writer.Write(Hash(Marker));
                writer.Write(Hash(Report));
                writer.Write(InventoryName ?? "");
                writer.Write(Inventory is null ? "" : Hash(Inventory));
            }

            return bytes.ToArray();
        }
    }

    internal static async Task<string> PlanAsync(string run, string path, CancellationToken ct)
    {
        run = Path.GetFullPath(run);
        path = ExternalPath(run, path);
        Source source = await ReadSourceAsync(run, null, ct);
        _ = await VerifySourceAsync(run, source, ct);
        byte[] bytes = source.Plan(run);
        await PublishNewAsync(path, bytes, ct);
        return Hash(bytes);
    }

    internal static async Task ApplyAsync(string run, string planPath, string digest, string backup,
        Func<string, Task> fault, CancellationToken ct)
    {
        run = Path.GetFullPath(run);
        planPath = ExternalPath(run, planPath);
        backup = ExternalPath(run, backup);
        string legacyRoot = Path.Combine(run, CampaignTerminalEvidence.DirectoryName);
        string markerPath = Guard(Path.Combine(legacyRoot, CampaignTerminalEvidence.FileName));
        if (new FileInfo(planPath).Length > 16_384)
        {
            throw new InvalidDataException("Fuzz migration plan exceeds its length limit.");
        }

        byte[] plan = await File.ReadAllBytesAsync(planPath, ct);
        if (!string.Equals(Hash(plan), digest, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Fuzz migration approval does not match the plan.");
        }

        using FileStream lease = File.Open(Guard(Path.Combine(legacyRoot, ".lock")), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        CampaignTerminalEvidence
            current = CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(markerPath, ct));
        if (current.ResultDocumentId is not null)
        {
            Source archived = await ReadSourceAsync(run, backup, ct);
            if (!plan.AsSpan().SequenceEqual(archived.Plan(run)) ||
                current.HistoricalTerminalSha256 != Hash(archived.Marker))
            {
                throw new InvalidDataException("Fuzz migration backup or receipt differs from the approved original.");
            }
        }
        else
        {
            Source source = await ReadSourceAsync(run, null, ct);
            if (!plan.AsSpan().SequenceEqual(source.Plan(run)))
            {
                throw new InvalidDataException("Fuzz records changed since migration approval.");
            }

            FuzzRunReport report = await VerifySourceAsync(run, source, ct);
            await BackupAsync(run, backup, source, plan, ct);
            if (source.Inventory is not null)
            {
                await FuzzRunCampaign.StageCorpusAsync(run, report, DecodeInventory(source), null, ct);
            }

            Storage.Documents.DocumentDescriptor result =
                await FuzzRunDocuments.PublishResultAsync(run, report, null, ct);
            CampaignTerminalEvidence migrated = current with
            {
                ResultDocumentId = result.Id.Value,
                ResultBlobId = result.Blob.Value,
                FinalCorpusDocumentId = report.NativeCorpusDocumentId,
                FinalCorpusInventorySha256 = report.NativeCorpusInventorySha256,
                HistoricalTerminalSha256 = Hash(source.Marker)
            };

            await fault("fuzz-migration-before-commit");
            _ = Guard(markerPath + ".tmp");
            await DurableByteWriter.WriteAsync(markerPath, migrated.Encode(), ct);
            await fault("fuzz-migration-after-commit");
        }

        FuzzRunReport reopened = await FuzzRunCampaign.ReadReportAsync(run, null, ct);
        if (reopened.NativeCorpusDocumentId is not null)
        {
            await FuzzRunCampaign.VerifyCorpusSnapshotAsync(run, Path.Combine(run, "corpus"), reopened, null, ct);
        }
    }

    private static async Task<Source> ReadSourceAsync(string run, string? backup, CancellationToken ct)
    {
        string native = Guard(Path.Combine(run, CampaignTerminalEvidence.DirectoryName));
        string markerPath = Guard(Path.Combine(backup ?? native, CampaignTerminalEvidence.FileName));
        if (!File.Exists(markerPath))
        {
            throw new InvalidDataException("Historical fuzz migration requires digest-bound completion evidence.");
        }

        byte[] marker = await File.ReadAllBytesAsync(markerPath, ct);
        CampaignTerminalEvidence terminal = CampaignTerminalEvidence.Decode(marker);
        if (terminal.Campaign != "fuzz" || terminal.Report != "report.json" || terminal.ResultDocumentId is not null)
        {
            throw new InvalidDataException("Fuzz migration requires a historical completion v1–v3.");
        }

        byte[] report = await File.ReadAllBytesAsync(Guard(Path.Combine(backup ?? run, terminal.Report)), ct);
        if (Hash(report) != terminal.ReportSha256)
        {
            throw new InvalidDataException("Historical fuzz report digest mismatch.");
        }

        FuzzRunReport model = JsonSerializer.Deserialize(report, FuzzJson.Default.FuzzRunReport)
                              ?? throw new InvalidDataException("Invalid historical fuzz report.");
        string? inventoryDigest = terminal.FinalCorpusInventorySha256 ?? model.FinalCorpusSha256;
        if (inventoryDigest is null)
        {
            return new(marker, report, null, null);
        }

        string name = terminal.FinalCorpusInventorySha256 is null ? "final-corpus.json" : FuzzCorpusInventory.FinalFile;
        string directory = backup ?? (terminal.FinalCorpusInventorySha256 is null ? run : native);
        byte[] inventory = await File.ReadAllBytesAsync(Guard(Path.Combine(directory, name)), ct);
        return Hash(inventory) == inventoryDigest
            ? new(marker, report, name, inventory)
            : throw new InvalidDataException("Historical corpus inventory digest mismatch.");
    }

    private static async Task<FuzzRunReport> VerifySourceAsync(string run, Source source, CancellationToken ct)
    {
        FuzzRunReport report = await FuzzRunCampaign.ReadReportAsync(run, null, ct);
        if (source.Inventory is not null)
        {
            await FuzzRunCampaign.VerifyCorpusSnapshotAsync(run, Path.Combine(run, "corpus"), report, null, ct);
            if (DecodeInventory(source).Count != report.FinalInputs)
            {
                throw new InvalidDataException("Historical inventory and final corpus count disagree.");
            }
        }

        return report;
    }

    private static IReadOnlyDictionary<string, string> DecodeInventory(Source source)
    {
        if (source.InventoryName == FuzzCorpusInventory.FinalFile)
        {
            return FuzzCorpusInventory.Decode(source.Inventory!, Hash(source.Inventory!));
        }

        using JsonDocument document = JsonDocument.Parse(source.Inventory!);
        Dictionary<string, string> entries = new(StringComparer.Ordinal);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (!entries.TryAdd(property.Name, property.Value.GetString()!))
            {
                throw new InvalidDataException("Duplicate historical corpus item.");
            }
        }

        _ = FuzzCorpusInventory.Encode(entries);
        return entries;
    }

    private static async Task BackupAsync(string run, string backup, Source source, byte[] plan, CancellationToken ct)
    {
        if (!Directory.Exists(backup))
        {
            string staging = backup + "." + Guid.NewGuid().ToString("N");
            _ = Directory.CreateDirectory(staging);
            try
            {
                await DurableByteWriter.WriteAsync(Path.Combine(staging, CampaignTerminalEvidence.FileName),
                    source.Marker, ct);
                await DurableByteWriter.WriteAsync(Path.Combine(staging, "report.json"), source.Report, ct);
                if (source.InventoryName is not null)
                {
                    await DurableByteWriter.WriteAsync(Path.Combine(staging, source.InventoryName), source.Inventory!,
                        ct);
                }

                Directory.Move(staging, backup);
                DurableByteWriter.SyncDeploymentDirectory(Path.GetDirectoryName(backup)!);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
        }

        Source archived = await ReadSourceAsync(run, backup, ct);
        if (!plan.AsSpan().SequenceEqual(archived.Plan(run)))
        {
            throw new InvalidDataException("Fuzz migration backup does not match the approved plan.");
        }
    }

    private static async Task PublishNewAsync(string path, byte[] bytes, CancellationToken ct)
    {
        string stage = path + "." + Guid.NewGuid().ToString("N");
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

    private static string ExternalPath(string run, string path)
    {
        string absolute = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(run, absolute);
        return relative.Split(Path.DirectorySeparatorChar)[0] == ".." || Path.IsPathFullyQualified(relative)
            ? Guard(absolute)
            : throw new ArgumentException("Fuzz migration plan and backup must be outside the run directory.");
    }

    private static string Guard(string path)
    {
        ArtifactStoreFiles.RequireUnredirected(path);
        return path;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}