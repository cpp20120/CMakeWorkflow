using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

// Physical CAS v3, with a dedicated immutable corpus root in reference index v2.
// A run owns its CAS; cross-run sharing and cross-store GC are deliberately absent.
internal static class FuzzCorpusPayloads
{
    internal static string RootPath(string run) => Path.Combine(
        DirectoryIdentity.CanonicalExistingDirectory(run, allowMissing: true),
        CampaignTerminalEvidence.DirectoryName, "corpus.cas");

    internal static string BlobPath(string run, string digest) => Path.Combine(RootPath(run), "blobs", digest);

    private static void Guard(string path, Action<string>? guard)
    {
        guard?.Invoke(path);
        ArtifactStoreFiles.RequireUnredirected(path);
    }

    private static ArtifactStoreFiles Store(string run, Action<string>? guard)
    {
        ArtifactStoreFiles files = new(RootPath(run));
        foreach (string path in new[]
                 {
                     Path.GetDirectoryName(files.Root)!, files.Root, files.Blobs, files.Actions,
                     files.Operations, files.Staging, Path.Combine(files.Root, ".lock"),
                     Path.Combine(files.Root, ".cas-format"),
                     Path.Combine(files.Root, ".cas-indexed-init"), Path.Combine(files.Root, ".cas-indexed-init.tmp"),
                     Path.Combine(files.Root, ".cas-format.tmp"), Path.Combine(files.Actions, "index.sqlite"),
                     Path.Combine(files.Root, ArtifactStoreFiles.DocumentCatalogName),
                     files.Root + DeploymentStorageLease.LockSuffix
                 })
        {
            Guard(path, guard);
        }

        return files;
    }

    private static string Leaf(string name)
    {
        return string.IsNullOrEmpty(name) || name is "." or ".." || name != Path.GetFileName(name) ||
               name.AsSpan().IndexOfAny('\\', '/', '\0') >= 0 || name.Contains(':', StringComparison.Ordinal)
            ? throw new InvalidDataException("Unsafe corpus payload name: " + name)
            : name;
    }

    internal static async Task PublishAsync(string run, string inventory, IReadOnlyDictionary<string, string> entries,
        Action<string>? guard, CancellationToken ct)
    {
        if (Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(FuzzCorpusInventory.Encode(entries))) != inventory)
        {
            throw new InvalidDataException("Corpus payloads differ from the admitted inventory identity.");
        }

        string source = Path.Combine(DirectoryIdentity.CanonicalExistingDirectory(run, allowMissing: true), "corpus");
        Guard(source, guard);
        ArtifactStoreFiles files = Store(run, guard);
        await using ArtifactStoreFiles.StoreLease lease =
            await files.OpenLeaseAsync(true, ct, requireIndexedActions: true);
        using CasReferenceIndex index = new(files);
        index.EnableCorpusRoots();
        if (index.ReadCorpusRoot() is { } retained && retained.Inventory != inventory)
        {
            throw new InvalidDataException("Corpus CAS already retains a different inventory.");
        }

        Dictionary<string, long> payloads = new(StringComparer.Ordinal);
        foreach ((string name, string digest) in entries.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            string input = Path.Combine(source, Leaf(name));
            Guard(input, guard);
            long size = new FileInfo(input).Length;
            string blob = files.Blob(digest);
            Guard(blob, guard);
            if (File.Exists(blob))
            {
                await ArtifactStoreFiles.VerifyAsync(input, digest, size, ct);
                if (!payloads.TryGetValue(digest, out long previous) || previous != size)
                {
                    await ArtifactStoreFiles.VerifyAsync(blob, digest, size, ct);
                }
            }
            else
            {
                string stage = Path.Combine(files.Staging, Guid.NewGuid().ToString("N"));
                Guard(stage, guard);
                _ = Directory.CreateDirectory(stage);
                string temporary = Path.Combine(stage, "payload");
                try
                {
                    Guard(temporary, guard);
                    await ArtifactStoreFiles.CopyAsync(input, temporary, ct);
                    await ArtifactStoreFiles.VerifyAsync(temporary, digest, size, ct);
                    ct.ThrowIfCancellationRequested();
                    DurableByteWriter.PublishNewFile(temporary, blob);
                }
                finally
                {
                    Directory.Delete(stage, recursive: true);
                }
            }

            if (payloads.TryGetValue(digest, out long retainedSize))
            {
                if (retainedSize != size)
                {
                    throw new InvalidDataException("Corpus payload size differs for the same digest.");
                }
            }
            else
            {
                payloads.Add(digest, size);
            }
        }

        if (!entries.Keys.ToHashSet(StringComparer.Ordinal)
                .SetEquals(Directory.GetFiles(source).Select(Path.GetFileName).OfType<string>()))
        {
            throw new InvalidDataException("Corpus names changed during publication.");
        }

        index.PublishCorpusRoot(inventory, payloads, ct);
    }

    internal sealed class Snapshot(string directory) : IDisposable
    {
        internal string DirectoryPath { get; } = directory;
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }

    internal static async Task<Snapshot> OpenSnapshotAsync(string run, FuzzRunReport report, Action<string>? guard,
        CancellationToken ct)
    {
        string parent = Path.Combine(Path.GetFullPath(run), CampaignTerminalEvidence.DirectoryName);
        Guard(parent, guard);
        string directory = Path.Combine(parent, "corpus-view-" + Guid.NewGuid().ToString("N"));
        Guard(directory, guard);
        _ = Directory.CreateDirectory(directory);
        try
        {
            await ReadAsync(run, report, directory, guard, ct);
            return new(directory);
        }
        catch
        {
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    internal static Task VerifyAsync(string run, FuzzRunReport report, Action<string>? guard, CancellationToken ct) =>
        ReadAsync(run, report, null, guard, ct);

    private static async Task ReadAsync(string run, FuzzRunReport report, string? destination, Action<string>? guard,
        CancellationToken ct)
    {
        if (!report.IndexedCorpus || report.NativeCorpusDocumentId is not { } document ||
            report.NativeCorpusInventorySha256 is not { } inventory)
        {
            throw new InvalidDataException("Missing indexed corpus terminal binding.");
        }

        IReadOnlyDictionary<string, string> entries =
            await FuzzRunDocuments.ReadCorpusAsync(run, document, inventory, guard, ct);
        ArtifactStoreFiles files = Store(run, guard);
        await using ArtifactStoreFiles.StoreLease lease =
            await files.OpenLeaseAsync(false, ct, requireIndexedActions: true);
        using CasReferenceIndex index = new(files);
        CasReferenceIndex.CorpusRoot root = index.ReadCorpusRoot() ??
                                            throw new InvalidDataException("Missing corpus retention root.");
        if (root.Inventory != inventory || entries.Count != report.FinalInputs ||
            !root.Payloads.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(entries.Values))
        {
            throw new InvalidDataException("Indexed corpus roots differ from the terminal inventory.");
        }

        foreach ((string digest, long size) in root.Payloads)
        {
            string blob = files.Blob(digest);
            Guard(blob, guard);
            await ArtifactStoreFiles.VerifyAsync(blob, digest, size, ct);
        }

        foreach ((string name, string digest) in entries)
        {
            string leaf = Leaf(name);
            if (destination is not null)
            {
                string output = Path.Combine(destination, leaf);
                Guard(output, guard);
                await files.RestoreAsync(digest, root.Payloads[digest], output, ct);
            }
        }
    }
}