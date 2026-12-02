using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;

internal static class CampaignEvidenceDocumentTests
{
    private const string Reference = "corpus";
    private const DocumentCodec Codec = DocumentCodec.FuzzCorpusCapnp;

    internal static async Task RunAsync(CancellationToken ct)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-campaign-doc-test-");
        try
        {
            string first = CampaignEvidenceDocuments.TrialStorePath(temp.FullName, Guid.NewGuid().ToString("N"));
            string second = CampaignEvidenceDocuments.TrialStorePath(temp.FullName, Guid.NewGuid().ToString("N"));
            string runStore = CampaignEvidenceDocuments.RunStorePath(temp.FullName);
            Check(first != second && first != runStore && second != runStore, "Campaign publication namespaces collide.");
            await RejectAsync(() => Task.FromResult(CampaignEvidenceDocuments.TrialStorePath(temp.FullName, "../escape")));
            await RejectAsync(() => Task.FromResult(CampaignEvidenceDocuments.TrialStorePath(temp.FullName, Guid.Empty.ToString("N"))));

            string digestA = new('a', 64);
            string digestB = new('b', 64);
            byte[] frameA = FuzzCorpusInventory.Encode(new Dictionary<string, string> { ["seed"] = digestA });
            byte[] frameB = FuzzCorpusInventory.Encode(new Dictionary<string, string> { ["seed"] = digestB });
            DocumentDescriptor a = await PublishAsync(first, frameA, ct);
            Check(await PublishAsync(first, frameA, ct) == a, "Identical publication changed identity.");
            await RejectAsync(() => PublishAsync(first, frameB, ct));
            DocumentDescriptor b = await PublishAsync(second, frameB, ct);
            Check(a.Id != b.Id && a.Blob != b.Blob && a.Canonical != b.Canonical,
                "Distinct campaign evidence lost identity.");
            CampaignDocumentBinding bindingA = CampaignDocumentBinding.Parse(a.Id.Value, a.Blob.Value, Codec);
            CampaignDocumentBinding bindingB = CampaignDocumentBinding.Parse(b.Id.Value, b.Blob.Value, Codec);

            List<string> guarded = [];
            Check(await ReadAsync(first, Reference, bindingA, guarded.Add, ct) == digestA,
                "Retained campaign evidence changed.");
            Check(guarded.Count == 2 && guarded[0] == first && guarded[1] == CampaignEvidenceDocuments.BlobPath(first, a.Blob),
                "Campaign read did not guard the store and exact blob.");
            Check(await ReadAsync(second, Reference, bindingB, null, ct) == digestB, "Second invocation lost its own evidence.");
            await RejectAsync(() => ReadAsync(first, Reference, bindingB, null, ct));
            await RejectAsync(() => ReadAsync(first, Reference, bindingA with { Blob = b.Blob }, null, ct));
            await RejectAsync(() => ReadAsync(first, Reference, bindingA with { Codec = DocumentCodec.FuzzResultCapnp }, null, ct));
            await RejectAsync(() => ReadAsync(first, "missing", bindingA, null, ct));
            await RejectAsync(() => Task.FromResult(CampaignDocumentBinding.Parse(new string('A', 64), a.Blob.Value, Codec)));
            await RejectAsync(() => ReadAsync(first, Reference, bindingA,
                static _ => throw new InvalidDataException("Guard rejected access."), ct));

            string blob = CampaignEvidenceDocuments.BlobPath(first, a.Blob);
            byte[] corrupt = [.. frameA];
            corrupt[^1] ^= 1;
            await File.WriteAllBytesAsync(blob, corrupt, ct);
            await RejectAsync(() => ReadAsync(first, Reference, bindingA, null, ct));
            await File.WriteAllBytesAsync(blob, frameA, ct);
            Check(await ReadAsync(first, Reference, bindingA, null, ct) == digestA,
                "Verified read did not recover after restoring exact bytes.");
            Console.WriteLine("Campaign evidence document binding and namespace checks passed.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static Task<DocumentDescriptor> PublishAsync(string store, byte[] frame, CancellationToken ct) =>
        CampaignEvidenceDocuments.PublishAsync(store, frame, Codec, Reference, null, ct);

    private static Task<string> ReadAsync(string store, string reference, CampaignDocumentBinding binding,
        Action<string>? guard, CancellationToken ct) =>
        CampaignEvidenceDocuments.ReadAsync(store, reference, binding,
            bytes => FuzzCorpusInventory.Decode(bytes, binding.Blob.Value)["seed"], guard, ct);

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

        throw new InvalidOperationException("Invalid campaign evidence was accepted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
