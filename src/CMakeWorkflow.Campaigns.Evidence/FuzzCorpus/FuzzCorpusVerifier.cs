using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

internal static class FuzzCorpusVerifier
{
    internal static async Task<Dictionary<string, string>> InventoryAsync(string directory, CancellationToken ct,
        Action<string>? guard = null)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach (string file in Directory.GetFiles(Guard(directory, guard)))
        {
            _ = Guard(file, guard);
            result[Path.GetFileName(file)] = await CommandExecution.Sha256Async(file, ct);
        }

        return result;
    }

    internal static async Task VerifyCorpusSnapshotAsync(string run, string corpus, FuzzRunReport report,
        Action<string>? pathGuard, CancellationToken ct)
    {
        if (report.IndexedCorpus)
        {
            await FuzzCorpusPayloads.VerifyAsync(run, report, pathGuard, ct);
            return;
        }

        pathGuard?.Invoke(corpus);
        ArtifactStoreFiles.RequireUnredirected(corpus);
        IReadOnlyDictionary<string, string> expected;
        if (report.NativeCorpusDocumentId is { } id && report.NativeCorpusInventorySha256 is { } blob)
        {
            expected = await FuzzRunDocuments.ReadCorpusAsync(run, id, blob, pathGuard, ct);
        }
        else if (report.NativeCorpusInventorySha256 is { } digest)
        {
            string path = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, FuzzCorpusInventory.FinalFile);
            pathGuard?.Invoke(path);
            ArtifactStoreFiles.RequireUnredirected(path);
            if (!File.Exists(path))
            {
                throw new InvalidDataException("Fuzz run has no bound native corpus inventory.");
            }

            expected = await FuzzCorpusInventory.ReadAsync(path, digest, ct);
        }
        else
        {
            string path = Path.Combine(run, "final-corpus.json");
            pathGuard?.Invoke(path);
            ArtifactStoreFiles.RequireUnredirected(path);
            if (!File.Exists(path))
            {
                throw new IOException("Fuzz run has no final corpus SHA-256 inventory.");
            }

            byte[] bytes = await File.ReadAllBytesAsync(path, ct);
            if (report.FinalCorpusSha256 is { } legacyDigest &&
                Convert.ToHexStringLower(SHA256.HashData(bytes)) != legacyDigest)
            {
                throw new InvalidDataException("Fuzz corpus inventory differs from terminal evidence.");
            }

            using JsonDocument document = JsonDocument.Parse(bytes);
            expected = document.RootElement.EnumerateObject()
                .ToDictionary(x => x.Name, x => x.Value.GetString()!, StringComparer.Ordinal);
        }

        Dictionary<string, string> actual = await InventoryAsync(corpus, ct);
        if (expected.Count != actual.Count || expected.Any(x => !actual.TryGetValue(x.Key, out string? hash)
                                                                || hash != x.Value))
        {
            throw new IOException("Fuzz corpus changed after the campaign; refusing to merge it.");
        }
    }

    private static string Guard(string path, Action<string>? guard)
    {
        guard?.Invoke(path);
        ArtifactStoreFiles.RequireUnredirected(path);
        return path;
    }
}