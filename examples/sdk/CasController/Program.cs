using CMakeWorkflow.Developer.Workspaces;
using System.Security.Cryptography;

DirectoryInfo root = Directory.CreateTempSubdirectory("cmwf-sdk-cas-");
using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
CancellationToken ct = deadline.Token;
try
{
    // Construct an explicitly historical v1 source fixture, not a new
    // persistence mechanism. New destination data must use the indexed format.
    string source = Directory.CreateDirectory(Path.Combine(root.FullName, "legacy")).FullName;
    foreach (string sub in new[] { "blobs", "actions", "operations", "staging" })
    {
        _ = Directory.CreateDirectory(Path.Combine(source, sub));
    }

    await File.WriteAllTextAsync(Path.Combine(source, ".cas-format"), "cmakeworkflow-artifact-cas-v1", ct);
    await File.WriteAllBytesAsync(Path.Combine(source, ".lock"), [], ct);
    string first = new('a', 32);
    string second = new('b', 32);
    string action = new('c', 64);
    byte[] report = "{}"u8.ToArray();
    byte[] otherReport = "{ }"u8.ToArray();
    string digest = Convert.ToHexStringLower(SHA256.HashData(report));
    string otherDigest = Convert.ToHexStringLower(SHA256.HashData(otherReport));
    string firstReceipt = Path.Combine(source, "operations", first + ".json");
    string secondReceipt = Path.Combine(source, "operations", second + ".json");
    await File.WriteAllBytesAsync(Path.Combine(source, "blobs", digest), report, ct);
    await File.WriteAllTextAsync(firstReceipt, Receipt(first, digest, report.Length), ct);
    await File.WriteAllTextAsync(secondReceipt, Receipt(second, otherDigest, otherReport.Length), ct);
    string actionReference = Path.Combine(source, "actions", action + ".json");
    await File.WriteAllTextAsync(actionReference, $$"""
        {"schemaVersion":1,"actionDigest":"{{action}}","digest":"{{digest}}","size":{{report.Length}}}
        """, ct);
    byte[] exactReceipt = await File.ReadAllBytesAsync(firstReceipt, ct);
    byte[] exactAction = await File.ReadAllBytesAsync(actionReference, ct);

    ArtifactCas legacy = new(source);
    Check((await legacy.ShowAsync(first, ct)).ReportDigest == digest, "Legacy receipt read");
    ArtifactCas destination = new(Path.Combine(root.FullName, "indexed"));
    await destination.InitializeIndexedAsync(ct);
    await destination.InitializeIndexedAsync(ct);
    await RefuseAsync<InvalidDataException>(() => legacy.InitializeIndexedAsync(ct));
    await RefuseAsync<ArgumentException>(() => destination.ImportLegacyReceiptsAsync(destination.StoreDirectory, ct));
    await RefuseAsync<IOException>(() => destination.ImportLegacyReceiptsAsync(source, ct));
    await File.WriteAllBytesAsync(Path.Combine(source, "blobs", otherDigest), "bad"u8.ToArray(), ct);
    await RefuseAsync<InvalidDataException>(() => destination.ImportLegacyReceiptsAsync(source, ct));
    await RefuseAsync<FileNotFoundException>(() => destination.ShowAsync(first, ct));

    await File.WriteAllBytesAsync(Path.Combine(source, "blobs", otherDigest), otherReport, ct);
    int[] imports = await Task.WhenAll(destination.ImportLegacyReceiptsAsync(source, ct),
        destination.ImportLegacyReceiptsAsync(source, ct));
    Check(imports.Order().SequenceEqual([0, 2]), "Concurrent import retained atomic receipts");
    Check(await destination.ImportLegacyActionsAsync(source, CasActionKeyPolicy.ExistingWorkload, ct) == 1, "Action reference import");
    Check(await destination.ImportLegacyActionsAsync(source, CasActionKeyPolicy.ExistingWorkload, ct) == 0, "Idempotent action import");
    await RefuseAsync<InvalidOperationException>(() => destination.ImportLegacyActionsAsync(source, CasActionKeyPolicy.None, ct));
    await RefuseAsync<InvalidDataException>(() => destination.ImportLegacyActionsAsync(source, CasActionKeyPolicy.ManifestMappedSource, ct));
    ArtifactCas sourceBound = new(Path.Combine(root.FullName, "source-bound-indexed"));
    await sourceBound.InitializeIndexedAsync(ct);
    Check(await sourceBound.ImportLegacyActionsAsync(source, CasActionKeyPolicy.ManifestMappedSource, ct) == 1,
        "Explicit policy-2 import into a fresh namespace");
    await RefuseAsync<InvalidDataException>(() => sourceBound.ImportLegacyActionsAsync(source, CasActionKeyPolicy.ExistingWorkload, ct));
    Check((await File.ReadAllBytesAsync(firstReceipt, ct)).SequenceEqual(exactReceipt) &&
        (await File.ReadAllBytesAsync(actionReference, ct)).SequenceEqual(exactAction), "Legacy evidence untouched");
    Check(!Directory.EnumerateFiles(Path.Combine(destination.StoreDirectory, "operations"), "*.json").Any() &&
        !Directory.EnumerateFiles(Path.Combine(destination.StoreDirectory, "actions"), "*.json").Any(),
        "New indexed references are not JSON");

    CasOperation firstManifest = await destination.ShowAsync(first, ct);
    Check(firstManifest.Pinned && firstManifest.ReportDigest == digest && firstManifest.Artifacts.Count == 1, "Typed receipt projection");
    string fetched = Path.Combine(root.FullName, "report.json");
    CasArtifactDownload copy = await destination.FetchAsync(first, "report", fetched, ct);
    Check(copy == new CasArtifactDownload(first, "report", fetched, digest, report.LongLength) &&
        (await File.ReadAllBytesAsync(fetched, ct)).SequenceEqual(report), "Verified download result");
    await RefuseAsync<IOException>(() => destination.FetchAsync(first, "report", fetched, ct));
    await RefuseAsync<KeyNotFoundException>(() => destination.FetchAsync(first, "not-owned", Path.Combine(root.FullName, "unknown"), ct));
    await RefuseAsync<ArgumentException>(() => destination.FetchAsync(first, "report", Path.Combine(destination.StoreDirectory, "bad"), ct));
    Check((await File.ReadAllBytesAsync(fetched, ct)).SequenceEqual(report), "No overwrite");
    string firstBlob = Path.Combine(destination.StoreDirectory, "blobs", digest);
    await File.WriteAllBytesAsync(firstBlob, "tampered"u8.ToArray(), ct);
    string refusedOutput = Path.Combine(root.FullName, "tampered-output");
    await RefuseAsync<InvalidDataException>(() => destination.FetchAsync(first, "report", refusedOutput, ct));
    Check(!File.Exists(refusedOutput) && !Directory.EnumerateFiles(root.FullName, "tampered-output.*.tmp").Any(),
        "Tampered payload not published and temporary removed");
    await File.WriteAllBytesAsync(firstBlob, report, ct);
    using (CancellationTokenSource fetchCanceled = new())
    {
        fetchCanceled.Cancel();
        await RefuseAsync<OperationCanceledException>(() => destination.FetchAsync(first, "report", refusedOutput, fetchCanceled.Token));
    }
    Check(!File.Exists(refusedOutput), "Canceled fetch did not publish");

    Check(!(await destination.PinAsync(first, false, ct)).Pinned, "Explicit unpin");
    _ = await destination.CollectAsync(apply: true, ct: ct);
    Check(File.Exists(firstBlob), "Action root protects the unpinned artifact");
    Check((await destination.PinAsync(first, true, ct)).Pinned, "Verified repin");
    await destination.ReleaseActionAsync(action, ct);
    _ = await destination.CollectAsync(apply: true, ct: ct);
    Check(File.Exists(firstBlob), "Pinned receipt protects released action output");
    _ = await destination.PinAsync(first, false, ct);
    CasGcResult plan = await destination.CollectAsync(ct: ct);
    Check(!plan.Applied && plan.CollectableBlobs > 0 && File.Exists(firstBlob), "Dry run does not mutate live store");
    CasGcResult collection = await destination.CollectAsync(apply: true, ct: ct);
    Check(collection.Applied && !File.Exists(firstBlob) &&
        File.Exists(Path.Combine(destination.StoreDirectory, "blobs", otherDigest)), "Only unreachable blob collected");
    Check(!(await destination.ShowAsync(first, ct)).Pinned, "Unpinned receipt remains durable");
    await RefuseAsync<IOException>(() => destination.PinAsync(first, true, ct));
    using CancellationTokenSource canceled = new();
    canceled.Cancel();
    await RefuseAsync<OperationCanceledException>(() => destination.CollectAsync(apply: true, ct: canceled.Token));
    Console.WriteLine("PASS package-only indexed CAS initialization, legacy action/receipt import, rollback, fetch, pin, release, GC and cancellation.");
}
finally
{
    root.Delete(recursive: true);
}

static string Receipt(string operation, string digest, int size) => $$"""
    {"schemaVersion":1,"workspaceId":"legacy","operationId":"{{operation}}","hostId":"old-host",
     "reportDigest":"{{digest}}","pinned":true,"artifacts":[{"artifactId":"report",
     "role":"report","logicalPath":"report.json","digest":"{{digest}}","size":{{size}},"mediaType":"application/json"}]}
    """;

static void Check(bool condition, string description)
{
    if (!condition)
    {
        throw new InvalidOperationException(description);
    }
}

static async Task RefuseAsync<T>(Func<Task> operation) where T : Exception
{
    try
    {
        await operation();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException("Expected refusal: " + typeof(T).Name);
}
