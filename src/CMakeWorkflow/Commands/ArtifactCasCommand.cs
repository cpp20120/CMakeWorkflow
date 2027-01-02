using System.Text.Json;

namespace CMakeWorkflow.Commands;

internal static class ArtifactCasCommand
{
    private const string Usage = """
                                 Usage: CMakeWorkflow cas STORE COMMAND
                                   init-indexed
                                   import-actions LEGACY_STORE --key-policy 1|2
                                   import-receipts LEGACY_STORE
                                   show OPERATION
                                   fetch OPERATION ARTIFACT_ID OUTPUT
                                   pin OPERATION
                                   unpin OPERATION
                                   drop-action ACTION_DIGEST
                                   gc [--apply]
                                 Use remote stash --operation OPERATION --store STORE to import finalized artifacts.
                                 """;

    internal static async Task<int> ExecuteAsync(Func<string, ArtifactCas> stores, string[] args, CancellationToken ct)
    {
        if (args is [] or ["--help"] or ["help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        switch (args)
        {
            case [string root, "init-indexed"]:
                await stores(root).InitializeIndexedAsync(ct);
                break;
            case [string root, "import-actions", string source, "--key-policy", "1" or "2"]:
                int count = await stores(root).ImportLegacyActionsAsync(source,
                    args[4] == "1" ? CasActionKeyPolicy.ExistingWorkload : CasActionKeyPolicy.ManifestMappedSource, ct);
                Console.WriteLine(count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case [string root, "import-receipts", string source]:
                int receipts = await stores(root).ImportLegacyReceiptsAsync(source, ct);
                Console.WriteLine(receipts.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case [string root, "show", string id]:
                Print(await stores(root).ShowAsync(id, ct));
                break;
            case [string root, "pin" or "unpin", string id]:
                Print(await stores(root).PinAsync(id, args[1] == "pin", ct));
                break;
            case [string root, "fetch", string id, string artifact, string output]:
                CasArtifactDownload downloaded = await stores(root).FetchAsync(id, artifact, output, ct);
                Console.WriteLine(downloaded.Path);
                break;
            case [string root, "drop-action", string action]:
                await stores(root).ReleaseActionAsync(action, ct);
                break;
            case [string, "gc"] or [string, "gc", "--apply"]:
                CasGcResult report =
                    await stores(args[0]).CollectAsync(args.Length == 3, verifyPayloads: false, ct);
                Console.WriteLine(JsonSerializer.Serialize(report, ArtifactCasJson.Default.CasGcResult));
                break;
            default:
                throw new ArgumentException(Usage);
        }

        return 0;
    }

    internal static void Print(CasOperation receipt) =>
        Console.WriteLine(JsonSerializer.Serialize(receipt, ArtifactCasJson.Default.CasOperation));
}