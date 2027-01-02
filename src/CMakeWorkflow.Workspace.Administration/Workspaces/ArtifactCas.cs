using CMakeWorkflow.Execution.Persistence;
using System.Text.Json;
using System.Security.Cryptography;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Developer.Workspaces;

/// <summary>Typed local artifact-store administration over the existing CAS and reference index.</summary>
/// <remarks>The supplied directory belongs to one local trust domain. The caller must have filesystem
/// authority to the store. Every operation takes the existing namespace and deployment leases,
/// including blob copies, reference updates and mark/sweep. No Host or user CLI is launched.</remarks>
public sealed class ArtifactCas(string directory)
{
    private readonly ArtifactStoreFiles files = new(directory);

    public string StoreDirectory => files.Root;

    /// <summary>Explicitly initializes a fresh indexed CAS; refuses incompatible legacy namespaces.</summary>
    public async Task InitializeIndexedAsync(CancellationToken ct = default) =>
        _ = await DocumentStore.InitializeIndexedActionsAsync(files.Root, ct);

    /// <summary>Imports verified legacy action references without changing their key policy.</summary>
    public Task<int> ImportLegacyActionsAsync(string sourceDirectory, CasActionKeyPolicy keyPolicy, CancellationToken ct = default) =>
        new CasActions(files, (int)keyPolicy).ImportLegacyAsync(new(sourceDirectory),
            () => RecoveryFaults.HitAsync("action-import-before-commit", null, ct), ct);

    /// <summary>Releases only the action reference. Physical garbage collection is a separate operation.</summary>
    public async Task ReleaseActionAsync(string actionDigest, CancellationToken ct = default)
    {
        await new CasActions(files).DropAsync(actionDigest, ct);
        await RecoveryFaults.HitAsync("deployment-action-after-release", null, ct);
    }

    /// <summary>Imports finalized operation artifacts from an explicitly connected SDK handle.</summary>
    public async Task<CasOperation> ImportAsync(WorkflowOperation operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        OperationSnapshot snapshot = await operation.GetSnapshotAsync(ct);
        OperationArtifactList catalog = await operation.ListArtifactsAsync(ct);
        string id = OperationId(snapshot.OperationId);
        string reportDigest = Digest(catalog.ReportSha256);
        if (OperationId(catalog.OperationId) != id || OperationId(operation.OperationId) != id
                                                   || catalog.Artifacts.Count is < 1 or > 512
                                                   || catalog.Artifacts.SingleOrDefault(a => a.ArtifactId == "report")
                                                       is not { } report
                                                   || report.Size is < 0 or > (16 * 1024 * 1024)
                                                   || Digest(report.Sha256) != reportDigest)
        {
            throw new InvalidDataException("Artifact catalog does not match its finalized operation report.");
        }

        string? nativeDocument = catalog.NativeReportDocumentId is { } document ? Digest(document) : null;
        string? nativeBlob = catalog.NativeReportBlobId is { } blobId ? Digest(blobId) : null;
        if ((nativeDocument is null) != (nativeBlob is null) ||
            (nativeBlob is not null &&
             (catalog.Artifacts.SingleOrDefault(a => a.ArtifactId == "native-report") is not { } native ||
              native.Size is < 16 or > WorkflowDocuments.MaxStoredBytes ||
              Digest(native.Sha256) != nativeBlob)))
        {
            throw new InvalidDataException("Artifact catalog does not contain the referenced native report.");
        }

        CasArtifact[] entries =
        [
            .. catalog.Artifacts.Select(ToArtifact)
                .OrderBy(a => a.ArtifactId, StringComparer.Ordinal)
        ];
        if (entries.Select(a => a.ArtifactId).Distinct(StringComparer.Ordinal).Count() != entries.Length)
        {
            throw new InvalidDataException("Duplicate artifact ID in finalized catalog.");
        }

        using ArtifactStoreFiles.StoreLease lease = await files.OpenLeaseAsync(true, ct, requireIndexedActions: true);
        using CasReferenceIndex index = new(files);
        CasOperation? existing = await TryReadAsync(id, index, ct);
        if (existing is not null && (existing.WorkspaceId != snapshot.WorkspaceId
                                     || existing.ReportDigest != reportDigest ||
                                     !existing.Artifacts.SequenceEqual(entries)
                                     || (existing.SchemaVersion == 2 &&
                                         (existing.NativeReportDocumentId != nativeDocument ||
                                          existing.NativeReportBlobId != nativeBlob))))
        {
            throw new InvalidDataException("This operation ID already names different artifact evidence.");
        }

        string stage = Path.Combine(files.Staging, Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(stage);
        try
        {
            foreach (OperationArtifactInfo artifact in catalog.Artifacts)
            {
                ct.ThrowIfCancellationRequested();
                string digest = Digest(artifact.Sha256);
                string blob = files.Blob(digest);
                ArtifactStoreFiles.RequireUnredirected(blob);
                if (File.Exists(blob))
                {
                    await ArtifactStoreFiles.VerifyAsync(blob, digest, artifact.Size, ct);
                    continue;
                }

                string downloaded = Path.Combine(stage, digest);
                _ = await operation.DownloadArtifactAsync(artifact, downloaded, ct: ct);
                await ArtifactStoreFiles.VerifyAsync(downloaded, digest, artifact.Size, ct);
                using (FileStream file = new(downloaded, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    RandomAccess.FlushToDisk(file.SafeFileHandle);
                }

                ct.ThrowIfCancellationRequested();
                DurableByteWriter.PublishNewFile(downloaded, blob);
            }

            if (existing is not null)
            {
                return existing.Pinned ? existing : await WriteAsync(existing with { Pinned = true }, index, ct);
            }

            string? hostId;
            if (nativeBlob is null)
            {
                hostId = await ReadHostIdAsync(files.Blob(reportDigest), ct);
            }
            else
            {
                NativeExecutionReport nativeReport =
                    NativeExecutionReportCodec.Decode(await File.ReadAllBytesAsync(files.Blob(nativeBlob), ct));
                if (nativeReport.WorkspaceId != snapshot.WorkspaceId || nativeReport.OperationId != id)
                {
                    throw new InvalidDataException("Native report belongs to another workspace or operation.");
                }

                hostId = nativeReport.Report.Environment?.HostId;
            }

            CasOperation receipt = new(nativeBlob is null ? 1 : 2, snapshot.WorkspaceId, id, hostId, reportDigest, true,
                entries)
            {
                NativeReportDocumentId = nativeDocument,
                NativeReportBlobId = nativeBlob
            };
            return await WriteAsync(receipt, index, ct);
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    public async Task<CasOperation> ShowAsync(string operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using ArtifactStoreFiles.StoreLease lease = await files.OpenLeaseAsync(false, ct);
        using CasReferenceIndex? index = await files.HasIndexedActionsAsync(ct) ? new(files) : null;
        return await ReadAsync(OperationId(operation), index, ct);
    }

    public async Task<CasOperation> PinAsync(string operation, bool pinned, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using ArtifactStoreFiles.StoreLease lease = await files.OpenLeaseAsync(false, ct);
        using CasReferenceIndex? index = await files.HasIndexedActionsAsync(ct) ? new(files) : null;
        CasOperation current = await ReadAsync(OperationId(operation), index, ct);
        if (pinned)
        {
            CasBlobVerification verification = new(files);
            foreach (CasArtifact artifact in current.Artifacts)
            {
                await verification.VerifyAsync(artifact.Digest, artifact.Size, ct);
            }
        }

        CasOperation updated = current with { Pinned = pinned };
        return current.Pinned == pinned
            ? updated
            : await WriteAsync(updated,
                index ?? throw new InvalidOperationException(
                    "Import legacy receipts into an indexed CAS before changing pins."), ct);
    }

    public async Task<CasArtifactDownload> FetchAsync(string operation, string artifactId, string destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using ArtifactStoreFiles.StoreLease lease = await files.OpenLeaseAsync(false, ct);
        using CasReferenceIndex? index = await files.HasIndexedActionsAsync(ct) ? new(files) : null;
        CasOperation reference = await ReadAsync(OperationId(operation), index, ct);
        CasArtifact entry = reference.Artifacts.SingleOrDefault(a => a.ArtifactId == artifactId)
                            ?? throw new KeyNotFoundException("Unknown artifact for this operation.");
        await files.RestoreAsync(entry.Digest, entry.Size, destination, ct);
        return new(reference.OperationId, entry.ArtifactId, Path.GetFullPath(destination), entry.Digest, entry.Size);
    }

    /// <summary>With apply=false, computes reachability without deleting blobs. With apply=true, revalidates
    /// and collects under the same lease; a previous preview is not a reservation.</summary>
    public async Task<CasGcResult> CollectAsync(bool apply = false, bool verifyPayloads = false, CancellationToken ct = default)
    {
        using FileStream? deployment = OpenExecutionDeploymentLease();
        using ArtifactStoreFiles.StoreLease lease = await files.OpenLeaseAsync(false, ct);
        HashSet<string> reachable = new(StringComparer.Ordinal);
        CasBlobVerification verification = new(files);
        CasBlobVerification? artifactVerification = verifyPayloads ? verification : null;
        IEnumerable<string> legacy = Directory.EnumerateFiles(files.Operations, "*.json");
        if (await files.HasIndexedActionsAsync(ct))
        {
            if (legacy.Any())
            {
                throw new InvalidDataException("Legacy operation receipt found in an indexed CAS.");
            }

            using CasReferenceIndex index = new(files);
            foreach (CasReferenceIndex.ReceiptReference reference in index.Receipts(ct))
            {
                CasOperation operation = await BinaryArtifactManifest.ReadAsync(files, reference, ct);
                _ = reachable.Add(reference.Blob);
                if (operation.Pinned)
                {
                    await AddPinnedRootsAsync(operation, reachable, artifactVerification, ct);
                }
            }
        }
        else
        {
            foreach (string path in legacy)
            {
                ct.ThrowIfCancellationRequested();
                CasOperation operation = await ReadLegacyAsync(OperationId(Path.GetFileNameWithoutExtension(path)), ct);
                if (operation.Pinned)
                {
                    await AddPinnedRootsAsync(operation, reachable, artifactVerification, ct);
                }
            }
        }

        await CasActions.AddRootsAsync(files, reachable, verification, verifyPayloads, ct);

        long count, size, protectedBlobs;
        if (await files.HasDocumentFormatAsync(ct))
        {
            (CollectionResult result, size, protectedBlobs) =
                await DocumentStore.CollectArtifactNamespaceAsync(files.Root, reachable, apply, verification, ct);
            count = result.BlobsRemoved;
        }
        else
        {
            (count, size) = CollectArtifacts(reachable, apply, ct);
            protectedBlobs = reachable.Count;
        }

        if (apply)
        {
            foreach (string stage in Directory.EnumerateDirectories(files.Staging))
            {
                ct.ThrowIfCancellationRequested();
                if (ArtifactStoreFiles.IsCanonicalHex(Path.GetFileName(stage), 32))
                {
                    Directory.Delete(stage, recursive: true);
                }
            }
        }

        return new(apply, protectedBlobs, count, size);
    }

    private static async Task AddPinnedRootsAsync(CasOperation operation, HashSet<string> reachable,
        CasBlobVerification? verification, CancellationToken ct)
    {
        foreach (CasArtifact artifact in operation.Artifacts)
        {
            ct.ThrowIfCancellationRequested();
            if (verification is not null)
            {
                await verification.VerifyAsync(artifact.Digest, artifact.Size, ct);
            }

            _ = reachable.Add(artifact.Digest);
        }
    }

    private FileStream? OpenExecutionDeploymentLease()
    {
        DirectoryInfo? metadata = Directory.GetParent(files.Root);
        return metadata?.Parent is { } workspace &&
               string.Equals(Path.TrimEndingDirectorySeparator(files.Root),
                   WorkflowLedgerPath.Documents(workspace.FullName),
                   OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? WorkspaceDeploymentLease.Open(workspace.FullName, exclusive: false)
            : null;
    }

    private (long Count, long Size) CollectArtifacts(HashSet<string> reachable, bool apply, CancellationToken ct)
    {
        long count = 0, size = 0;
        foreach (string path in Directory.EnumerateFiles(files.Blobs))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (!ArtifactStoreFiles.IsCanonicalHex(name, 64) || reachable.Contains(name))
            {
                continue;
            }

            count++;
            size += new FileInfo(path).Length;
            if (apply)
            {
                File.Delete(path);
            }
        }

        return (count, size);
    }

    private string Reference(string operation) => Path.Combine(files.Operations, operation + ".json");

    private async Task<CasOperation> ReadAsync(string operation, CasReferenceIndex? index, CancellationToken ct) =>
        await TryReadAsync(operation, index, ct) ?? throw new FileNotFoundException("Artifact manifest is missing.");

    private async Task<CasOperation?> TryReadAsync(string operation, CasReferenceIndex? index, CancellationToken ct)
    {
        if (index is null)
        {
            return File.Exists(Reference(operation)) ? await ReadLegacyAsync(operation, ct) : null;
        }

        CasReferenceIndex.ReceiptReference? reference = index.FindReceipt(operation);
        return reference.HasValue ? await BinaryArtifactManifest.ReadAsync(files, reference.Value, ct) : null;
    }

    private async Task<CasOperation> ReadLegacyAsync(string operation, CancellationToken ct)
    {
        string path = Reference(operation);
        ArtifactStoreFiles.RequireUnredirected(path);
        if (new FileInfo(path).Length > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("CAS operation reference exceeds 4 MiB.");
        }

        CasOperation? receipt = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(path, ct),
            ArtifactCasJson.Default.CasOperation);
        return receipt is not { SchemaVersion: 1 } || receipt.OperationId != operation
                                                   || receipt.Artifacts is not { Count: > 0 and <= 512 }
                                                   || !ArtifactStoreFiles.IsCanonicalHex(receipt.ReportDigest, 64)
                                                   || receipt.Artifacts.Any(a =>
                                                       a is null || !ArtifactStoreFiles.IsCanonicalHex(a.Digest, 64) ||
                                                       a.Size < 0)
                                                   || receipt.Artifacts.SingleOrDefault(a => a.ArtifactId == "report")
                                                       ?.Digest != receipt.ReportDigest
            ? throw new InvalidDataException("Invalid CAS operation reference.")
            : receipt;
    }

    public Task<int> ImportLegacyReceiptsAsync(string sourceDirectory, CancellationToken ct = default) =>
        ImportLegacyReceiptsCoreAsync(sourceDirectory,
            () => RecoveryFaults.HitAsync("receipt-import-before-commit", null, ct), ct);

    private async Task<int> ImportLegacyReceiptsCoreAsync(string sourceDirectory, Func<Task> beforeCommit,
        CancellationToken ct)
    {
        ArtifactCas legacy = new(sourceDirectory);
        ArtifactStoreFiles.RequireUnredirected(legacy.files.Root);
        ArtifactStoreFiles.RequireUnredirected(files.Root);
        if (string.Equals(Path.TrimEndingDirectorySeparator(legacy.files.Root),
                Path.TrimEndingDirectorySeparator(files.Root),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new ArgumentException("Legacy source and indexed destination must be separate stores.",
                nameof(sourceDirectory));
        }

        await using ArtifactStoreFiles.StoreLease source = await legacy.files.OpenLeaseAsync(false, ct);
        if (await legacy.files.HasIndexedActionsAsync(ct))
        {
            throw new InvalidDataException("Receipt import requires a legacy CAS source.");
        }

        await using ArtifactStoreFiles.StoreLease destination =
            await files.OpenLeaseAsync(false, ct, requireIndexedActions: true);
        ArtifactStoreFiles.RequireUnredirected(legacy.files.Operations);
        ArtifactStoreFiles.RequireUnredirected(legacy.files.Blobs);
        using CasReferenceIndex index = new(files);
        List<CasReferenceIndex.ReceiptReference> additions = [];
        string stage = Path.Combine(files.Staging, Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(stage);
        try
        {
            CasBlobVerification verified = new(legacy.files);
            foreach (string path in Directory.EnumerateFiles(legacy.files.Operations, "*.json")
                         .Order(StringComparer.Ordinal))
            {
                string operation = OperationId(Path.GetFileNameWithoutExtension(path));
                CasOperation receipt = await legacy.ReadLegacyAsync(operation, ct);
                receipt = receipt with
                {
                    Artifacts = receipt.Artifacts.OrderBy(entry => entry.ArtifactId, StringComparer.Ordinal).ToArray()
                };
                CasReferenceIndex.ReceiptReference reference = await StageReceiptAsync(receipt, ct);
                CasReferenceIndex.ReceiptReference? existing = index.FindReceipt(operation);
                if (existing is { } prior && (prior.Blob != reference.Blob || prior.Size != reference.Size))
                {
                    throw new InvalidDataException("Operation already has another immutable artifact manifest.");
                }

                foreach (CasArtifact artifact in receipt.Artifacts)
                {
                    string input = legacy.files.Blob(artifact.Digest);
                    ArtifactStoreFiles.RequireUnredirected(input);
                    await verified.VerifyAsync(artifact.Digest, artifact.Size, ct);
                    string output = files.Blob(artifact.Digest);
                    ArtifactStoreFiles.RequireUnredirected(output);
                    if (!File.Exists(output))
                    {
                        string temporary = Path.Combine(stage, artifact.Digest);
                        await ArtifactStoreFiles.CopyAsync(input, temporary, ct);
                        await ArtifactStoreFiles.VerifyAsync(temporary, artifact.Digest, artifact.Size, ct);
                        DurableByteWriter.PublishNewFile(temporary, output);
                    }
                    else
                    {
                        await ArtifactStoreFiles.VerifyAsync(output, artifact.Digest, artifact.Size, ct);
                    }
                }

                if (existing is null)
                {
                    additions.Add(reference);
                }
            }

            if (additions.Count != 0)
            {
                await beforeCommit();
                index.PublishReceipts(additions, ct);
            }

            return additions.Count;
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    private async Task<CasOperation> WriteAsync(CasOperation receipt, CasReferenceIndex index, CancellationToken ct)
    {
        CasReferenceIndex.ReceiptReference reference = await StageReceiptAsync(receipt, ct);
        if (index.FindReceipt(receipt.OperationId) is { } prior)
        {
            if (prior.Blob != reference.Blob || prior.Size != reference.Size)
            {
                throw new InvalidDataException("Operation already has another immutable artifact manifest.");
            }

            ct.ThrowIfCancellationRequested();
            index.SetPinned(receipt.OperationId, receipt.Pinned);
        }
        else
        {
            index.PublishReceipts([reference], ct);
        }

        return receipt with { ArtifactManifestBlobId = reference.Blob };
    }

    private async Task<CasReferenceIndex.ReceiptReference> StageReceiptAsync(CasOperation receipt, CancellationToken ct)
    {
        byte[] frame = BinaryArtifactManifest.Encode(receipt);
        string digest = Convert.ToHexStringLower(SHA256.HashData(frame));
        CasReferenceIndex.ReceiptReference reference = new(receipt.OperationId, digest, frame.Length, receipt.Pinned);
        _ = BinaryArtifactManifest.Decode(frame, reference);
        string blob = files.Blob(digest);
        ArtifactStoreFiles.RequireUnredirected(blob);
        if (File.Exists(blob))
        {
            await ArtifactStoreFiles.VerifyAsync(blob, digest, frame.Length, ct);
        }
        else
        {
            string ephemeral = Path.Combine(files.Staging, Guid.NewGuid().ToString("N"));
            _ = Directory.CreateDirectory(ephemeral);
            try
            {
                string stage = Path.Combine(ephemeral, "manifest");
                await DurableByteWriter.WriteAsync(stage, frame, ct);
                ct.ThrowIfCancellationRequested();
                DurableByteWriter.PublishNewFile(stage, blob);
            }
            finally
            {
                Directory.Delete(ephemeral, recursive: true);
            }
        }

        return reference;
    }

    private static async Task<string?> ReadHostIdAsync(string path, CancellationToken ct)
    {
        await using FileStream file = File.OpenRead(path);
        using JsonDocument report = await JsonDocument.ParseAsync(file, cancellationToken: ct);
        return report.RootElement.TryGetProperty("environment", out JsonElement environment)
               && environment.ValueKind == JsonValueKind.Object
               && environment.TryGetProperty("hostId", out JsonElement id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
    }

    private static CasArtifact ToArtifact(OperationArtifactInfo item)
    {
        if (item.Size < 0 || string.IsNullOrWhiteSpace(item.ArtifactId) ||
            string.IsNullOrWhiteSpace(item.RelativePath))
        {
            throw new InvalidDataException("Invalid artifact identity in operation catalog.");
        }

        string mediaType = Path.GetExtension(item.RelativePath).ToUpperInvariant() switch
        {
            ".JSON" => "application/json",
            ".JSONL" => "application/x-ndjson",
            ".LOG" or ".TXT" => "text/plain",
            ".HTML" => "text/html",
            ".SVG" => "image/svg+xml",
            _ => "application/octet-stream"
        };
        return new(item.ArtifactId, item.Kind, item.RelativePath, Digest(item.Sha256), item.Size, mediaType);
    }

    private static string OperationId(string value) =>
        value.Length == 32 && value.All(Uri.IsHexDigit)
            ? Convert.ToHexStringLower(Convert.FromHexString(value))
            : throw new ArgumentException("Invalid operation ID.");

    private static string Digest(string value) => ArtifactStoreFiles.NormalizeDigest(value);
}