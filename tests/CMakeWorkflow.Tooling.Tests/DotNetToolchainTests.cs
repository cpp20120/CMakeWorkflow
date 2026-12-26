using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Tests;

internal static class DotNetToolchainTests
{
    internal static async Task RunAsync(CancellationToken cancellationToken)
    {
        string root = Directory.CreateTempSubdirectory("cmwf-dotnet-tooling-tests-").FullName;
        try
        {
            await NuGetEvidenceTests.RunAsync(root, cancellationToken);

            DotNetToolchainService service = new();
            DotNetToolchainResolution sdk = await service.ResolveAsync(new(), null, cancellationToken);
            Check(sdk.Diagnostics.IsEmpty && sdk.SdkVersion == "10.0.405" && sdk.SelectionSha256?.Length == 64,
                "admitted .NET SDK catalog selection");
            foreach (DotNetRuntimeKind kind in Enum.GetValues<DotNetRuntimeKind>())
            {
                DotNetToolchainResolution runtimeSelection = await service.ResolveAsync(new() { Runtime = kind }, null,
                    cancellationToken);
                if (kind == DotNetRuntimeKind.WindowsDesktop && !OperatingSystem.IsWindows())
                {
                    Check(runtimeSelection.Diagnostics.Any(item => item.Code == "unsupported-dotnet-runtime"),
                        "Windows Desktop runtime is unavailable off Windows");
                }
                else
                {
                    Check(runtimeSelection.Diagnostics.IsEmpty && runtimeSelection.Runtime == kind &&
                          runtimeSelection.RuntimeVersion == "10.0.16", $"admitted runtime catalog selection: {kind}");
                }
            }

            await VerifySdkInventoryAsync(Path.Combine(root, "test-sdk"), cancellationToken);
            await VerifySdkMetadataIntegrityAsync(Path.Combine(root, "test-store"), cancellationToken);
            await VerifyMissingLockAsync(Path.Combine(root, "missing-lock-store"), cancellationToken);
            await VerifyConflictingLockAsync(root, sdk, cancellationToken);
            await Console.Out.WriteLineAsync(".NET catalog, SDK inventory, and NuGet evidence checks passed.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyMissingLockAsync(string store, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsMacOS() && store.StartsWith("/var/", StringComparison.Ordinal))
        {
            store = "/private" + store;
        }

        _ = Directory.CreateDirectory(store);
        DotNetToolchainService service = new(store);
        try
        {
            _ = await service.VerifyAsync(new string('f', 64), cancellationToken);
            throw new InvalidOperationException("Verification accepted an unknown environment lock.");
        }
        catch (InvalidDataException error) when (error.InnerException is FileNotFoundException or DirectoryNotFoundException)
        {
            Check(error.Message == "The .NET toolchain lock is not present in the managed store.",
                "an unknown lock produces an actionable .NET diagnostic without a store path");
        }
    }

    private static async Task VerifyConflictingLockAsync(string store, DotNetToolchainResolution selection,
        CancellationToken cancellationToken)
    {
        string rid = ManagedComponentCatalog.Rid(ManagedComponentCatalog.Host(selection.Host.Platform,
            selection.Host.Architecture));
        ManagedToolRelease sdk = DotNetReleaseCatalog.FindSdk(rid)!;
        if (OperatingSystem.IsMacOS() && store.StartsWith("/var/", StringComparison.Ordinal))
        {
            store = "/private" + store;
        }

        EcosystemEnvironmentLock canonical = new("dotnet", selection.CatalogRevision, selection.Host, sdk,
            null, "dotnet-sdk", sdk.Version, "dotnet", "dotnet", false, false);
        Check(BinaryEcosystemEnvironmentLock.Identity(BinaryEcosystemEnvironmentLock.Encode(canonical)) ==
              selection.SelectionSha256, "the fixture matches the approved .NET plan identity");
        EcosystemEnvironmentLock[] conflicts =
        [
            canonical with { Ecosystem = "other" },
            canonical with { RuntimeExecutable = "other-dotnet" },
            canonical with { ManagerEntryPoint = "other-dotnet" },
            canonical with { RuntimeAllowsLinks = true },
            canonical with { ManagerAllowsLinks = true },
            canonical with { RuntimeExpandedByteLimit = 1024 }
        ];
        DotNetToolchainService service = new(store);
        foreach (EcosystemEnvironmentLock conflict in conflicts)
        {
            string digest = await ManagedEnvironmentLocks.PublishEcosystemAsync(conflict, store, cancellationToken);
            try
            {
                _ = await service.VerifyAsync(digest, cancellationToken);
                throw new InvalidOperationException("Verification accepted a conflicting .NET lock.");
            }
            catch (InvalidDataException error)
            {
                Check(error.Message == "The .NET environment lock differs from the admitted host or SDK catalog.",
                    "a conflicting lock is rejected before resolving installed SDK contents");
            }
        }
    }

    private static async Task VerifySdkMetadataIntegrityAsync(string store, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsMacOS() && store.StartsWith("/var/", StringComparison.Ordinal))
        {
            store = "/private" + store;
        }

        string platform = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        ManagedToolRelease release = new("dotnet-sdk", "10.0.405", platform, "https://example.invalid/sdk",
            new string('a', 64), new string('b', 64), null);
        string payload = ManagedToolStore.Location(store, release);
        _ = Directory.CreateDirectory(payload);
        await File.WriteAllTextAsync(Path.Combine(payload, "sdk-content"), "pinned", cancellationToken);
        release = release with
        {
            TreeSha256 = await ManagedToolStore.TreeHashAsync(payload, false, false, cancellationToken)
        };

        string metadata = Path.Combine(payload, "metadata");
        _ = Directory.CreateDirectory(metadata);
        Check(await ManagedToolStore.IsInstalledAsync(store, release, cancellationToken),
            "empty SDK metadata from restore is allowed");
        await File.WriteAllTextAsync(Path.Combine(metadata, "unexpected"), "unverified", cancellationToken);
        try
        {
            _ = await ManagedToolStore.IsInstalledAsync(store, release, cancellationToken);
            throw new InvalidOperationException("Managed store accepted unverified SDK metadata contents.");
        }
        catch (InvalidDataException)
        {
        }
    }

    internal static async Task<int> RunLiveAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture !=
            System.Runtime.InteropServices.Architecture.X64)
        {
            await Console.Error.WriteLineAsync("Live .NET acceptance requires Linux x64.");
            return 77;
        }

        string workspace = Directory.GetCurrentDirectory();
        string? configuredStore = System.Environment.GetEnvironmentVariable("CMWF_LIVE_DOTNET_STORE");
        DirectoryInfo? temporaryStore = configuredStore is null
            ? Directory.CreateTempSubdirectory("cmwf-dotnet-tooling-live-")
            : null;
        string store = configuredStore ?? temporaryStore!.FullName;
        try
        {
            return await VerifyLiveInstallationAsync(workspace, store, cancellationToken);
        }
        finally
        {
            temporaryStore?.Delete(recursive: true);
        }
    }

    private static async Task<int> VerifyLiveInstallationAsync(string workspace, string store,
        CancellationToken cancellationToken)
    {
        DotNetToolchainService service = new(store);
        DotNetToolchainRequirements requirements = new(WorkingDirectory: workspace)
        {
            Runtime = DotNetRuntimeKind.AspNetCore
        };
        DotNetToolchainResolution resolution = await service.ResolveAsync(requirements, null, cancellationToken);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(resolution));
        if (!resolution.Diagnostics.IsEmpty || resolution.SelectionSha256 is null)
        {
            return 2;
        }

        DotNetToolchainInstallation installed = await service.ProvisionAsync(requirements,
            resolution.SelectionSha256, null, cancellationToken);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(installed));
        DotNetToolchainInstallation verified = await service.VerifyAsync(installed.LockSha256, cancellationToken);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(verified));
        if (verified.LockSha256 != installed.LockSha256 || verified.SdkVersion != "10.0.405" ||
            verified.Runtime != DotNetRuntimeKind.AspNetCore || verified.RuntimeVersion != "10.0.16" ||
            !File.Exists(verified.DotNetExecutable) || verified.RuntimeDotNetExecutable is null ||
            !File.Exists(verified.RuntimeDotNetExecutable))
        {
            return 2;
        }

        DotNetSdkInventory inventory = await DotNetSdkInventory.ReadAsync(verified, cancellationToken);
        Check(inventory.LockSha256 == installed.LockSha256 && !inventory.WorkloadManifests.IsEmpty &&
              inventory.WorkloadManifests.All(manifest => manifest.Sha256.Length == 64) &&
              inventory.Packs.Any(pack => pack is
              { Id: "Microsoft.NETCore.App.Ref", Kind: DotNetInstalledPackKind.Targeting }) &&
              inventory.Packs.Any(pack => pack is
              { Id: "Microsoft.NETCore.App.Host.linux-x64", Kind: DotNetInstalledPackKind.Host }),
            "official SDK manifest and pack inventory");
        await Console.Out.WriteLineAsync($"Live .NET provision, verify, and SDK inventory passed. Store is {store}");
        return 0;
    }

    private static async Task VerifySdkInventoryAsync(string root, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal))
        {
            root = "/private" + root;
        }

        await WriteAsync("metadata/workloads/10.0.400/InstalledWorkloads/z-fixture", "");
        await WriteAsync("metadata/workloads/10.0.400/InstalledWorkloads/a-fixture", "");
        await WriteAsync("sdk-manifests/10.0.100/microsoft.fixture/10.0.16/WorkloadManifest.json", "{}");
        await WriteAsync("sdk-manifests/10.0.400/microsoft.legacy/WorkloadManifest.json", /*lang=json,strict*/ """{"version":"10.0.3"}""");
        await WriteAsync("sdk-manifests/10.0.400/workloadsets/10.0.405/base.workloadset.json", "{}");
        await WriteAsync("sdk-manifests/10.0.400/workloadsets/10.0.405/readme.txt", "");
        await WriteAsync("packs/Microsoft.NETCore.App.Ref/10.0.16/data/FrameworkList.xml", "");
        await WriteAsync("packs/Microsoft.NETCore.App.Runtime.linux-x64/10.0.16/data/RuntimeList.xml", "");
        _ = Directory.CreateDirectory(Path.Combine(root, "packs", "Microsoft.NETCore.App.Host.linux-x64", "10.0.16"));

        DotNetToolchainInstallation installation = new(new string('a', 64), new(ToolPlatform.Linux, "x64"),
            "10.0.405", Path.Combine(root, "dotnet"), root);
        DotNetSdkInventory inventory = await DotNetSdkInventory.ReadAsync(installation, cancellationToken);
        Check(inventory.LockSha256 == installation.LockSha256 && inventory.SdkVersion == installation.SdkVersion,
            "SDK inventory retains admitted lock and SDK identity");
        Check(inventory.Workloads.Select(workload => workload.Id).SequenceEqual(["a-fixture", "z-fixture"]) &&
              inventory.Workloads.All(workload => workload.SdkFeatureBand == "10.0.400"),
            "ordinal workload markers and feature band");
        string emptyJsonSha = Convert.ToHexStringLower(SHA256.HashData("{}"u8));
        Check(inventory.WorkloadManifests.Select(manifest => manifest.Version).SequenceEqual(["10.0.16", "10.0.3"]) &&
              inventory.WorkloadManifests[0].Sha256 == emptyJsonSha &&
              inventory.WorkloadManifests[1].RelativePath ==
              "sdk-manifests/10.0.400/microsoft.legacy/WorkloadManifest.json",
            "versioned and legacy workload manifest evidence");
        Check(inventory.WorkloadSetFiles is [{ Version: "10.0.405", Sha256: var setSha }] && setSha == emptyJsonSha,
            "SDK workload set document evidence");
        Check(inventory.Packs.Select(pack => pack.Kind).SequenceEqual([
                DotNetInstalledPackKind.Host, DotNetInstalledPackKind.Targeting, DotNetInstalledPackKind.Runtime
            ]),
            "deterministic host, targeting, and runtime pack classification");

        try
        {
            _ = await DotNetSdkInventory.ReadAsync(installation, new(canceled: true));
            throw new InvalidOperationException("SDK inventory ignored cancellation.");
        }
        catch (OperationCanceledException)
        {
        }

        if (!OperatingSystem.IsWindows())
        {
            string linked = Path.Combine(root, "packs", "linked");
            _ = Directory.CreateSymbolicLink(linked, Path.GetDirectoryName(root)!);
            try
            {
                _ = await DotNetSdkInventory.ReadAsync(installation, cancellationToken);
                throw new InvalidOperationException("SDK inventory traversed a symbolic link.");
            }
            catch (InvalidDataException)
            {
            }
            finally
            {
                Directory.Delete(linked);
            }
        }

        string oversized = Path.Combine(root, "sdk-manifests", "10.0.400", "workloadsets", "10.0.405",
            "oversized.workloadset.json");
        using (FileStream file = File.Create(oversized))
        {
            file.SetLength((4 * 1024 * 1024) + 1);
        }

        try
        {
            _ = await DotNetSdkInventory.ReadAsync(installation, cancellationToken);
            throw new InvalidOperationException("SDK inventory read oversized metadata.");
        }
        catch (InvalidDataException)
        {
        }

        async Task WriteAsync(string path, string content)
        {
            string file = Path.Combine(root, path);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, content, cancellationToken);
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException(".NET tooling test failed: " + description);
        }
    }
}
