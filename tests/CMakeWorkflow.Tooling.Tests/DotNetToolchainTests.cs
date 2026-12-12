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
            string assets = Path.Combine(root, "project.assets.json");
            string lockFile = Path.Combine(root, "packages.lock.json");
            await File.WriteAllTextAsync(assets,
                """{"targets":{"net10.0":{"Contoso.Core/2.1.0":{},"Contoso.Runtime/3.2.0":{}},"net10.0/linux-x64":{"Contoso.Runtime/3.2.0":{}}},"libraries":{"Contoso.Core/2.1.0":{"type":"package","path":"contoso.core/2.1.0","sha512":"sha512-core"},"Contoso.Runtime/3.2.0":{"type":"package","path":"contoso.runtime/3.2.0","sha512":"sha512-runtime"},"Local.Project/1.0.0":{"type":"project"}}}""",
                cancellationToken);
            await File.WriteAllTextAsync(lockFile,
                """{"dependencies":{"net10.0":{"Contoso.Core":{"type":"Transitive","requested":"[2.0.0, 3.0.0)","resolved":"2.1.0"},"Contoso.Runtime":{"type":"Transitive","requested":"[3.0.0, 4.0.0)","resolved":"3.2.0"}}}}""",
                cancellationToken);
            NuGetRestoreEvidence evidence = await NuGetEvidenceReader.ReadAsync(assets, lockFile,
                workspaceRoot: root, cancellationToken: cancellationToken);
            Check(evidence.Packages.Length == 2, "NuGet package-only evidence");
            NuGetPackageEvidence core = evidence.Packages.Single(item => item.Id == "Contoso.Core");
            Check(core.RequestedVersion == "[2.0.0, 3.0.0)" && core.ResolvedVersion == "2.1.0" &&
                core.ContentHash == "sha512-core" && core.TargetFrameworks.SequenceEqual(["net10.0"]),
                "NuGet request, resolution, hash, and framework evidence");
            NuGetPackageEvidence runtime = evidence.Packages.Single(item => item.Id == "Contoso.Runtime");
            Check(runtime.RuntimeIdentifiers.SequenceEqual(["linux-x64"]), "NuGet runtime identifier evidence");
            Check(evidence.FingerprintSha256.Length == 64 && evidence.Inputs.Length == 2,
                "NuGet evidence fingerprint includes declared inputs");

            string outside = Path.Combine(Path.GetDirectoryName(root)!, "outside-lock.json");
            await File.WriteAllTextAsync(outside, "{}", cancellationToken);
            try
            {
                _ = await NuGetEvidenceReader.ReadAsync(assets, outside, workspaceRoot: root,
                    cancellationToken: cancellationToken);
                throw new InvalidOperationException("NuGet evidence accepted an input outside its workspace.");
            }
            catch (InvalidDataException)
            {
            }
            File.Delete(outside);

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
            await Console.Out.WriteLineAsync(".NET catalog, SDK inventory, and NuGet evidence checks passed.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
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
        release = release with { TreeSha256 = await ManagedToolStore.TreeHashAsync(payload, false, false, cancellationToken) };

        string metadata = Path.Combine(payload, "metadata");
        _ = Directory.CreateDirectory(metadata);
        Check(await ManagedToolStore.IsInstalledAsync(store, release, cancellationToken), "empty SDK metadata from restore is allowed");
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
            ? Directory.CreateTempSubdirectory("cmwf-dotnet-tooling-live-") : null;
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
            inventory.Packs.Any(pack => pack is { Id: "Microsoft.NETCore.App.Ref", Kind: DotNetInstalledPackKind.Targeting }) &&
            inventory.Packs.Any(pack => pack is { Id: "Microsoft.NETCore.App.Host.linux-x64", Kind: DotNetInstalledPackKind.Host }),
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
        await WriteAsync("sdk-manifests/10.0.400/microsoft.legacy/WorkloadManifest.json", """{"version":"10.0.3"}""");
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
            inventory.Workloads.All(workload => workload.SdkFeatureBand == "10.0.400"), "ordinal workload markers and feature band");
        string emptyJsonSha = Convert.ToHexStringLower(SHA256.HashData("{}"u8));
        Check(inventory.WorkloadManifests.Select(manifest => manifest.Version).SequenceEqual(["10.0.16", "10.0.3"]) &&
            inventory.WorkloadManifests[0].Sha256 == emptyJsonSha &&
            inventory.WorkloadManifests[1].RelativePath == "sdk-manifests/10.0.400/microsoft.legacy/WorkloadManifest.json",
            "versioned and legacy workload manifest evidence");
        Check(inventory.WorkloadSetFiles is [{ Version: "10.0.405", Sha256: var setSha }] && setSha == emptyJsonSha,
            "SDK workload set document evidence");
        Check(inventory.Packs.Select(pack => pack.Kind).SequenceEqual([
            DotNetInstalledPackKind.Host, DotNetInstalledPackKind.Targeting, DotNetInstalledPackKind.Runtime]),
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

        string oversized = Path.Combine(root, "sdk-manifests", "10.0.400", "workloadsets", "10.0.405", "oversized.workloadset.json");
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
