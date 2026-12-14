using System.Diagnostics;
using System.Security.Cryptography;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static class WorkflowArchiveTests
{
    internal static async Task RunAsync(string? cli, string? oldCli, string? faultCli)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-workflow-archive-");
        try
        {
            // macOS temporary directories may be reached through /var -> /private/var.
            // Keep the store's no-symlink policy; use the canonical fixture root.
            string root = CMake.Build.BuildTreeOwnership.CanonicalPath(temp.FullName);
            string workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
            string casPath = Path.Combine(root, "cas");
            string manifest = Path.Combine(workspace, "external.json");
            byte[] original = /*lang=json,strict*/ """
                                                   {
                                                       "schemaVersion": 2,
                                                       "contexts": {"native": {"buildDirectory": "build"}},
                                                       "nodes": [{"id":"inspect","kind":"inspect","context":"native"}]
                                                   }
                                                   """u8.ToArray();
            string digest = Convert.ToHexStringLower(SHA256.HashData(original));
            await File.WriteAllBytesAsync(manifest, original, ct);

            AcceptedWorkflow accepted;
            using (DurableAcceptanceStore ledger = new(workspace))
            {
                accepted = ledger.SeedHistorical(workspace, "archive-legacy-request", manifest, digest, 1, workspace);
            }

            string ledgerPath = Path.Combine(workspace, ".cmakeworkflow", "operations.sqlite");
            string backupPath = Path.Combine(temp.FullName, "legacy-backup.sqlite");
            File.Copy(ledgerPath, backupPath);
            await File.WriteAllTextAsync(manifest, "edited after acceptance", ct);
            if (cli is not null)
            {
                await RequireCommandAsync(cli, ct, "workflow", "archive", workspace, accepted.OperationId, casPath);
            }

            MigrationResult archived =
                await WorkflowArchive.ArchiveAcceptedAsync(workspace, accepted.OperationId, casPath, ct);
            Require(archived.Legacy.Legacy?.Value == digest &&
                    archived.Binary.Codec == DocumentCodec.ProductionWorkflowCapnp);
            Require(
                archived == await WorkflowArchive.ArchiveAcceptedAsync(workspace, accepted.OperationId, casPath, ct));

            DocumentStore store = await DocumentStore.OpenProductionStoreAsync(casPath, ct);
            string reference = $"workflow/{accepted.WorkspaceId}/{accepted.OperationId}";
            Require(await store.ResolveReferenceAsync(reference + "/legacy", ct) == archived.Legacy
                    && await store.ResolveReferenceAsync(reference + "/binary", ct) == archived.Binary);
            using (DocumentSession session = await store.OpenAsync(archived.Legacy.Id, ct: ct))
            {
                Require(session.ExportStoredBytes().AsSpan().SequenceEqual(original));
            }

            using (DocumentSession session = await store.OpenAsync(archived.Binary.Id, DocumentAccess.Mapped, ct: ct))
            {
                Require(session.Verification.CanonicalSegment && session.Materialize().Nodes[0].Context == "native");
            }

            if (cli is not null)
            {
                await CheckCombinedCollectionAsync(cli, oldCli, casPath, archived, store, temp.FullName, ct);
                await CheckReceiptImportAsync(cli, faultCli, root, ct);
            }

            byte[] originalLedger = await File.ReadAllBytesAsync(backupPath, ct);
            byte[] archivedLedger = await File.ReadAllBytesAsync(ledgerPath, ct);
            Require(archivedLedger.AsSpan().SequenceEqual(originalLedger));
            string restore = Directory.CreateDirectory(Path.Combine(temp.FullName, "restore")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(restore, ".cmakeworkflow"));
            File.Copy(backupPath, Path.Combine(restore, ".cmakeworkflow", "operations.sqlite"));
            using DurableAcceptanceStore restored = new(restore, readOnly: true);
            Require(restored.Get(accepted.OperationId) == accepted
                    && restored.GetSnapshot(accepted.OperationId).AsSpan().SequenceEqual(original));
            Console.WriteLine("Accepted workflow archive, immutable retry and ledger restore passed.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task CheckReceiptImportAsync(string cli, string? faultCli, string root, CancellationToken ct)
    {
        ArtifactStoreFiles legacy = new(Path.Combine(root, "legacy-receipts"));
        ArtifactStoreFiles indexed = new(Path.Combine(root, "indexed-receipts"));
        string first = new('a', 32);
        string second = new('b', 32);
        byte[] report = "{}"u8.ToArray();
        string reportId = Convert.ToHexStringLower(SHA256.HashData(report));
        string action = new('c', 64);
        byte[] otherReport = "{ }"u8.ToArray();
        string otherId = Convert.ToHexStringLower(SHA256.HashData(otherReport));
        string firstPath = Path.Combine(legacy.Operations, first + ".json");
        string secondPath = Path.Combine(legacy.Operations, second + ".json");
        using (await legacy.OpenLeaseAsync(true, ct))
        {
            await File.WriteAllBytesAsync(legacy.Blob(reportId), report, ct);
            await File.WriteAllTextAsync(firstPath, Receipt(first, reportId, report.Length), ct);
            await File.WriteAllTextAsync(secondPath, Receipt(second, otherId, otherReport.Length), ct);
            await File.WriteAllBytesAsync(Path.Combine(legacy.Actions, action + ".json"),
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    new CasActionResult(1, action, reportId, report.Length), CasActionJson.Default.CasActionResult),
                ct);
        }

        byte[] originalReceipt = await File.ReadAllBytesAsync(firstPath, ct);
        await RequireCommandAsync(cli, ct, "cas", legacy.Root, "show", first);
        await RequireCommandAsync(cli, ct, "cas", indexed.Root, "init-indexed");
        string[] import = ["cas", indexed.Root, "import-receipts", legacy.Root];

        (int missing, _) = await InvokeAsync(cli, ct, import);
        Require(missing != 0);
        await File.WriteAllBytesAsync(legacy.Blob(otherId), "bad"u8.ToArray(), ct);
        (int corrupt, _) = await InvokeAsync(cli, ct, import);
        Require(corrupt != 0);
        (int partial, _) = await InvokeAsync(cli, ct, "cas", indexed.Root, "show", first);
        Require(partial != 0);

        await File.WriteAllBytesAsync(legacy.Blob(otherId), otherReport, ct);
        if (faultCli is not null)
        {
            string marker = Path.Combine(root, "import-staged");
            ProcessStartInfo start = new(Path.GetFullPath(faultCli));
            foreach (string arg in import)
            {
                start.ArgumentList.Add(arg);
            }

            start.Environment["CMAKEWORKFLOW_TEST_FAULT"] = "receipt-import-before-commit";
            start.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
            _ = start.Environment.Remove("CMAKEWORKFLOW_TEST_NODE");
            using Process child = Process.Start(start) ??
                                  throw new UnreachableException("Receipt import process not started.");
            try
            {
                while (!File.Exists(marker) && !child.HasExited)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
                }

                Require(File.Exists(marker) && !child.HasExited);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                }

                await child.WaitForExitAsync(CancellationToken.None);
            }

            (int interrupted, _) = await InvokeAsync(cli, ct, "cas", indexed.Root, "show", first);
            Require(interrupted != 0);
            await RequireCommandAsync(cli, ct, "cas", indexed.Root, "gc", "--apply");
        }

        (int, string)[] retries = await Task.WhenAll(InvokeAsync(cli, ct, import), InvokeAsync(cli, ct, import));
        Require(retries.All(result => result.Item1 == 0) &&
                retries.Select(result => result.Item2.Trim()).Order(StringComparer.Ordinal).SequenceEqual(["0", "2"]));
        string fetched = Path.Combine(root, "imported-report.json");
        await RequireCommandAsync(cli, ct, "cas", indexed.Root, "gc", "--apply");
        await RequireCommandAsync(cli, ct, "cas", indexed.Root, "fetch", first, "report", fetched);
        Require((await File.ReadAllBytesAsync(fetched, ct)).AsSpan().SequenceEqual(report));
        Require((await File.ReadAllBytesAsync(firstPath, ct)).AsSpan().SequenceEqual(originalReceipt));
        Require(!Directory.EnumerateFiles(indexed.Operations, "*.json").Any());
        await RequireCommandAsync(cli, ct, "cas", indexed.Root, "import-actions", legacy.Root, "--key-policy", "1");
        string actionOutput = Path.Combine(root, "imported-action.json");
        Require(await new CasActions(indexed).TryRestoreAsync(action, actionOutput, ct));
        Require((await File.ReadAllBytesAsync(actionOutput, ct)).AsSpan().SequenceEqual(report));
        Require(!Directory.EnumerateFiles(indexed.Actions, "*.json").Any());
        Console.WriteLine(
            "Legacy CAS receipt import rejected missing and corrupt blobs, committed atomically, and converged under concurrent retry.");

        static string Receipt(string operation, string digest, int size) => $$"""
                                                                              {"schemaVersion":1,"workspaceId":"legacy","operationId":"{{operation}}","hostId":"old-host",
                                                                               "reportDigest":"{{digest}}","pinned":true,"artifacts":[{"artifactId":"report",
                                                                               "role":"report","logicalPath":"report.json","digest":"{{digest}}","size":{{size}},"mediaType":"application/json"}]}
                                                                              """;
    }

    private static async Task CheckCombinedCollectionAsync(string cli, string? oldCli, string casPath,
        MigrationResult archived,
        DocumentStore store, string temp, CancellationToken ct)
    {
        WorkflowDocument doc = new()
        {
            SchemaVersion = 1,
            Nodes = [new() { Id = "action-output", Kind = "inspect" }]
        };
        DocumentDescriptor fromAction = await store.PublishAsync(doc, ct);
        doc.Nodes[0].Id = "live-mapping";
        DocumentDescriptor active = await store.PublishAsync(doc, ct);
        doc.Nodes[0].Id = "unrooted";
        DocumentDescriptor unrooted = await store.PublishAsync(doc, ct);

        ArtifactStoreFiles files = new(casPath);
        string actionKey = new('a', 64);
        CasActions actions = new(files);
        // The archive namespace is a historical v2 fixture.
        await File.WriteAllBytesAsync(Path.Combine(files.Actions, actionKey + ".json"),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new CasActionResult(1, actionKey, fromAction.Blob.Value, fromAction.StoredLength),
                CasActionJson.Default.CasActionResult), ct);

        if (oldCli is not null)
        {
            (int status, string output) = await InvokeAsync(oldCli, ct, "cas", casPath, "gc", "--apply");
            Require(status != 0 &&
                    output.Contains("Unrecognized CMakeWorkflow artifact CAS format", StringComparison.Ordinal));
        }

        using (DocumentSession mapping = await store.OpenAsync(active.Id, DocumentAccess.Mapped, ct: ct))
        {
            await RequireCommandAsync(cli, ct, "cas", casPath, "gc");
            Require(await store.FindAsync(unrooted.Id, ct) is not null);
            await RequireCommandAsync(cli, ct, "cas", casPath, "gc", "--apply");
            Require(await store.FindAsync(unrooted.Id, ct) is null
                    && File.Exists(files.Blob(active.Blob.Value)) && File.Exists(files.Blob(archived.Binary.Blob.Value))
                    && mapping.Materialize().Nodes[0].Id == "live-mapping");
            string fetched = Path.Combine(temp, "restored-action");
            Require(await actions.TryRestoreAsync(actionKey, fetched, ct));
        }

        await actions.DropAsync(actionKey, ct);
        await RequireCommandAsync(cli, ct, "cas", casPath, "gc", "--apply");
        Require(!File.Exists(files.Blob(active.Blob.Value)) && !File.Exists(files.Blob(fromAction.Blob.Value))
                                                            && File.Exists(files.Blob(archived.Legacy.Blob.Value)));
        Console.WriteLine(
            "Native CLI GC protected archive references, action cache roots and cross-process mapped leases.");
    }

    private static async Task RequireCommandAsync(string cli, CancellationToken ct, params string[] args)
    {
        (int status, string output) = await InvokeAsync(cli, ct, args);
        if (status != 0)
        {
            throw new InvalidOperationException(output);
        }
    }

    private static async Task<(int, string)> InvokeAsync(string cli, CancellationToken ct, params string[] args)
    {
        ProcessStartInfo start = new(Path.GetFullPath(cli))
        { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using Process child = Process.Start(start) ?? throw new InvalidOperationException("CLI process not started.");
        Task<string> output = child.StandardOutput.ReadToEndAsync(ct);
        Task<string> error = child.StandardError.ReadToEndAsync(ct);
        await child.WaitForExitAsync(ct);
        return (child.ExitCode, await output + await error);
    }

    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw new InvalidDataException("Workflow archival or coordinated collection invariant failed.");
        }
    }
}