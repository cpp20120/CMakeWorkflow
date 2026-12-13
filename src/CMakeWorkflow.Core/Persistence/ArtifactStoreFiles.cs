using System.Security.Cryptography;
using System.Text;

namespace CMakeWorkflow.Core.Persistence;

internal sealed class ArtifactStoreFiles(string directory)
{
    private const string Format = "cmakeworkflow-artifact-cas-v1";
    private const string DocumentFormat = "cmakeworkflow-artifact-cas-v2";
    private const string IndexedFormat = "cmakeworkflow-artifact-cas-v3";
    internal const string DocumentCatalogName = "documents.sqlite";
    internal string Root { get; } = Path.GetFullPath(directory);
    internal string Blobs => Path.Combine(Root, "blobs");
    internal string Operations => Path.Combine(Root, "operations");
    internal string Actions => Path.Combine(Root, "actions");
    internal string Staging => Path.Combine(Root, "staging");

    internal string Blob(string digest) => Path.Combine(Blobs, NormalizeDigest(digest));

    internal async Task<StoreLease> OpenLeaseAsync(bool create, CancellationToken ct,
        bool requireDocumentFormat = false,
        bool requireIndexedActions = false, bool preferIndexedActions = false)
    {
        string lockPath = Path.Combine(Root, ".lock");
        FileMode mode = create ? FileMode.OpenOrCreate : FileMode.Open;
        FileStream deployment = DeploymentStorageLease.Open(Root);
        FileStream? lease = null;
        try
        {
            if (create)
            {
                _ = Directory.CreateDirectory(Root);
            }

            lease = await AcquireAsync(lockPath, mode, ct);
            string marker = Path.Combine(Root, ".cas-format");
            if (create && !File.Exists(marker))
            {
                string intent = Path.Combine(Root, ".cas-indexed-init");
                RequireUnredirected(intent);
                RequireUnredirected(intent + ".tmp");
                bool resumeIndexed = File.Exists(intent);
                if (requireIndexedActions || preferIndexedActions || resumeIndexed)
                {
                    await InitializeIndexedAsync(marker, intent, resumeIndexed, ct);
                }
                else
                {
                    RequireUninitializedRoot();
                    await DurableByteWriter.WriteAsync(marker,
                        Encoding.UTF8.GetBytes(requireDocumentFormat ? DocumentFormat : Format), ct);
                }
            }

            string format = await ReadFormatAsync(ct);
            if (requireIndexedActions && format != IndexedFormat)
            {
                throw new InvalidDataException("Indexed Action Cache initialization requires a fresh CAS directory.");
            }

            if (requireDocumentFormat && format is not (DocumentFormat or IndexedFormat))
            {
                throw new InvalidDataException(
                    "The document catalog requires a CAS initialized with document format v2.");
            }

            if (create)
            {
                _ = Directory.CreateDirectory(Blobs);
                _ = Directory.CreateDirectory(Operations);
                _ = Directory.CreateDirectory(Actions);
                _ = Directory.CreateDirectory(Staging);
            }

            return new(lease, deployment);
        }
        catch
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }

            await deployment.DisposeAsync();
            throw;
        }
    }

    private void RequireUninitializedRoot()
    {
        if (Directory.EnumerateFileSystemEntries(Root).Any(path =>
                Path.GetFileName(path) is not (".lock" or ".cas-format.tmp" or ".cas-indexed-init.tmp")))
        {
            throw new InvalidDataException("Choose an empty directory for a new artifact CAS.");
        }
    }

    private async Task InitializeIndexedAsync(string marker, string intent, bool resume, CancellationToken ct)
    {
        if (resume)
        {
            if (new FileInfo(intent).Length != IndexedFormat.Length ||
                await File.ReadAllTextAsync(intent, ct) != IndexedFormat)
            {
                throw new InvalidDataException("Invalid indexed CAS initialization receipt.");
            }

            foreach (string path in Directory.EnumerateFileSystemEntries(Root))
            {
                RequireUnredirected(path);
                string name = Path.GetFileName(path);
                if (name is ".lock" or ".cas-format.tmp" or ".cas-indexed-init" or ".cas-indexed-init.tmp" or
                    DocumentCatalogName or "documents.sqlite-wal" or "documents.sqlite-shm"
                    or "documents.sqlite-journal")
                {
                    continue;
                }

                if (name is not ("blobs" or "operations" or "staging" or "actions") || !Directory.Exists(path) ||
                    Directory.EnumerateFileSystemEntries(path).Any(entry => name != "actions" ||
                                                                            Path.GetFileName(entry) is not (
                                                                                "index.sqlite" or "index.sqlite-wal"
                                                                                or "index.sqlite-shm"
                                                                                or "index.sqlite-journal")))
                {
                    throw new InvalidDataException("Unexpected files in an interrupted indexed CAS initializer.");
                }
            }
        }
        else
        {
            RequireUninitializedRoot();
            await DurableByteWriter.WriteAsync(intent, Encoding.UTF8.GetBytes(IndexedFormat), ct);
        }

        _ = Directory.CreateDirectory(Blobs);
        _ = Directory.CreateDirectory(Operations);
        _ = Directory.CreateDirectory(Actions);
        _ = Directory.CreateDirectory(Staging);
        IndexedArtifactStoreInitialization.Initialize(this);
        DurableByteWriter.SyncDeploymentDirectory(Actions);
        await DurableByteWriter.WriteAsync(marker, Encoding.UTF8.GetBytes(IndexedFormat), ct);
        File.Delete(intent);
        DurableByteWriter.SyncDeploymentDirectory(Root);
    }

    internal static void RequireUnredirected(string path)
    {
        FileInfo info = new(path);
        if (info.LinkTarget is not null ||
            (Path.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidDataException("Artifact CAS initialization path cannot be redirected: " + path);
        }
    }

    internal sealed class StoreLease(FileStream store, FileStream deployment) : IDisposable, IAsyncDisposable
    {
        public void Dispose()
        {
            try
            {
                store.Dispose();
            }
            finally
            {
                deployment.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await store.DisposeAsync();
            }
            finally
            {
                await deployment.DisposeAsync();
            }
        }
    }

    // Call under the store lease before selecting any roots or candidates for collection.
    internal async Task<bool> HasDocumentFormatAsync(CancellationToken ct) =>
        await ReadFormatAsync(ct) is DocumentFormat or IndexedFormat;

    internal async Task<bool> HasIndexedActionsAsync(CancellationToken ct) =>
        await ReadFormatAsync(ct) == IndexedFormat;

    private async Task<string> ReadFormatAsync(CancellationToken ct)
    {
        string marker = Path.Combine(Root, ".cas-format");
        if (!File.Exists(marker) || new FileInfo(marker).Length != Format.Length)
        {
            throw new InvalidDataException("Unrecognized CMakeWorkflow artifact CAS format.");
        }

        string format = await File.ReadAllTextAsync(marker, ct);
        return format is Format or DocumentFormat or IndexedFormat
            ? format
            : throw new InvalidDataException("Unrecognized CMakeWorkflow artifact CAS format.");
    }

    private static async Task<FileStream> AcquireAsync(string path, FileMode mode, CancellationToken ct)
    {
        System.Diagnostics.Stopwatch waiting = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 or 35
                                            && waiting.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(50, ct);
            }
        }
    }

    internal static async Task VerifyAsync(string path, string digest, long size, CancellationToken ct)
    {
        await using FileStream file = OpenSequentialRead(path);
        if (file.Length != size || Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) != digest)
        {
            throw new InvalidDataException($"CAS integrity verification failed for SHA-256 {digest}.");
        }
    }

    internal async Task RestoreAsync(string digest, long size, string destination, CancellationToken ct)
    {
        string output = Path.GetFullPath(destination);
        string relative = Path.GetRelativePath(Root, output);
        if (!Path.IsPathRooted(relative) && relative != ".."
                                         && !relative.StartsWith(".." + Path.DirectorySeparatorChar,
                                             StringComparison.Ordinal))
        {
            throw new ArgumentException("The fetch destination must be outside the CAS.");
        }

        string temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await CopyAsync(Blob(digest), temporary, ct);
            await VerifyAsync(temporary, digest, size, ct);
            ct.ThrowIfCancellationRequested();
            DurableByteWriter.PublishNewFile(temporary, output);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static async Task CopyAsync(string source, string destination, CancellationToken ct)
    {
        await using FileStream input = OpenSequentialRead(source);
        await using FileStream result = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous);
        await input.CopyToAsync(result, ct);
        await result.FlushAsync(ct);
        RandomAccess.FlushToDisk(result.SafeFileHandle);
    }

    private static FileStream OpenSequentialRead(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal static string NormalizeDigest(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit)
            ? Convert.ToHexStringLower(Convert.FromHexString(value))
            : throw new ArgumentException("Invalid SHA-256 digest.");

    internal static bool IsCanonicalHex(string? value, int length) =>
        value is not null && value.Length == length && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}