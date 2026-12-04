using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Tests;

internal static class NativeProvisioningTests
{
    internal static async Task RunAsync(string root, CancellationToken ct)
    {
        await ResolveAsync(root, ct);
        await ArchiveAsync(root, ct);
        await LockAsync(root, ct);
        Console.WriteLine("Cross-platform native provisioning fixtures passed.");
    }

    private static async Task ResolveAsync(string root, CancellationToken ct)
    {
        ProvisioningHost host = new(ToolPlatform.Windows, "x64");
        ProvisioningTarget target = new("windows", "x64", "msvc") { Triple = "x86_64-pc-windows-msvc" };
        NativeToolchainOptions options = new(Guid.NewGuid(), target, NativeCompiler.ClangCl);
        NativeToolchainProvisioning.Validate(options, host);
        try
        {
            NativeToolchainProvisioning.Validate(options with { Target = target with { Architecture = "arm64" } }, host);
            throw new UnreachableException("Windows x64 provider accepted an incompatible target.");
        }
        catch (PlatformNotSupportedException)
        {
        }

        ProvisioningProviderId system = new("fixture-windows");
        ProvisioningProviderId managed = new("fixture-managed");
        NativeInstallation sdk1 = NativeInstalledProvider.Create("sdk", system, "sdk-19041", "10.0.19041.0", host, target,
            [], [new(ProvisioningContributionKind.IncludePath, "windows", "sdk-includes")], []);
        NativeInstallation sdk2 = NativeInstalledProvider.Create("sdk", system, "sdk-26100", "10.0.26100.0", host, target, [], [], [], 20);
        NativeInstallation runtime = NativeInstalledProvider.Create("compiler", system, "compiler", "14.44", host, target,
            [new(new("sdk"), sdk1.Candidate.Version, system)],
            [new(ProvisioningContributionKind.IncludePath, "msvc", "runtime-includes")], []);
        NativeInstallation alternate = NativeInstalledProvider.Create("sdk", managed, "managed-sdk", "10.0.26100.0", host, target, [], [], []);
        alternate = alternate with { Candidate = alternate.Candidate with { Origin = ProvisioningOrigin.Managed } };
        NativeInstalledProvider platform = new(system, [sdk1, sdk2, runtime]);
        NativeInstalledProvider secondary = new(managed, [alternate]);
        ProvisioningEngine engine = new(host, [platform, secondary], [.. platform.Catalog, .. secondary.Catalog], Path.Combine(root, "native-locks"));
        ProvisioningRequest request = new(Guid.NewGuid(), new("fixture", "1"),
            [new(new("compiler"), Target: target), new(new("sdk"), Target: target)
            {
                VersionRange = new("10.0.19041.0", "10.0.27000.0"), Origin = ProvisioningOrigin.System
            }]);
        ProvisioningPlan plan = await engine.PlanAsync(request, ct);
        Check(plan.Entries[0].Candidate == sdk1.Candidate, "Transitive pins did not select a compatible older SDK.");
        await RejectAsync<InvalidDataException>(() => engine.PlanAsync(request with
        {
            Requirements = [request.Requirements[0], new(new("sdk"), sdk2.Candidate.Version)]
        }, ct));
        await RejectAsync<InvalidDataException>(() => engine.PlanAsync(request with
        {
            Requirements = [new(new("missing-sdk"), Target: target)]
        }, ct));
        await RejectAsync<InvalidDataException>(() => engine.PlanAsync(request with
        {
            Requirements = [new(new("sdk"), Target: target) { PreferredProvider = new("absent") }]
        }, ct));
        ProvisioningPlan fallback = await engine.PlanAsync(request with
        {
            Requirements = [new(new("sdk"), Target: target)
            {
                Origin = ProvisioningOrigin.Managed, PreferredProvider = new("absent"), AllowProviderFallback = true
            }]
        }, ct);
        Check(fallback.Entries[0].Candidate.Provider == managed, "An explicit fallback did not respect managed-only policy.");

        ProvisioningBinding binding = (await engine.BindInstalledAsync(request, ct))!;
        string? inherited = System.Environment.GetEnvironmentVariable("INCLUDE");
        ProcessStartInfo child = new();
        binding.ApplyTo(child);
        Check(child.Environment["INCLUDE"] == "runtime-includes;sdk-includes" && System.Environment.GetEnvironmentVariable("INCLUDE") == inherited,
            "The Windows include path escaped its child environment or selected the wrong precedence.");

        ProvisioningHost mac = new(ToolPlatform.MacOS, "arm64");
        ProvisioningTarget darwin = new("macos", "x64", "darwin") { Triple = "x86_64-apple-darwin" };
        NativeToolchainProvisioning.Validate(options with { Target = darwin, Compiler = NativeCompiler.AppleClang, DeploymentTarget = "13.0" }, mac);
        Check(AppleToolchainProvider.AppleAuthorizationDiagnostic(new(1, "", "Accept the Xcode license")) is not null &&
            AppleToolchainProvider.AppleAuthorizationDiagnostic(new(1, "", "SDK unavailable")) is null,
            "Apple license and SDK failures are different states.");
        string header = Path.Combine(root, "darwin-header");
        await File.WriteAllBytesAsync(header, [0xcf, 0xfa, 0xed, 0xfe, 7, 0, 0, 1, 0, 0, 0, 0, 2, 0, 0, 0], ct);
        Check(NativeToolchainVerifier.HasExecutableArchitecture(header, darwin) &&
            !NativeToolchainVerifier.HasExecutableArchitecture(header, darwin with { Architecture = "arm64" }),
            "The Mach-O header probe accepted the wrong architecture.");
    }

    private static async Task ArchiveAsync(string root, CancellationToken ct)
    {
        ManagedToolRelease cmake = ManagedComponentCatalog.DefaultForTool("cmake", PortableReleases.Windows)!;
        string archive = Path.Combine(root, "windows.zip");
        string payload = Path.Combine(root, "windows-payload");
        _ = Directory.CreateDirectory(payload);
        await using (ZipArchive zip = await ZipFile.OpenAsync(archive, ZipArchiveMode.Create, ct))
        {
            _ = zip.CreateEntry(cmake.TarRoot + "/bin/cmake.exe");
            _ = zip.CreateEntry(cmake.TarRoot + "/share/cmake/Modules/Example.cmake");
        }
        await ManagedToolStore.ExtractAsync(cmake, archive, payload, ct);
        Check(File.Exists(ManagedToolStore.ReleaseExecutable(payload, cmake, "cmake")), "Windows executable naming changed.");

        foreach (string invalid in new[] { "../escape", "bin/COM1.txt", "BIN/another.exe", "bin/cmake.exe" })
        {
            File.Delete(archive);
            string staging = Path.Combine(root, "zip-failure-" + Guid.NewGuid().ToString("N"));
            _ = Directory.CreateDirectory(staging);
            await using (ZipArchive zip = await ZipFile.OpenAsync(archive, ZipArchiveMode.Create, ct))
            {
                _ = zip.CreateEntry(cmake.TarRoot + "/bin/cmake.exe");
                _ = zip.CreateEntry(cmake.TarRoot + "/" + invalid);
            }
            await RejectAsync<InvalidDataException>(() => ManagedToolStore.ExtractAsync(cmake, archive, staging, ct));
        }

        string macArchive = Path.Combine(root, "apple.tgz");
        ManagedToolRelease mac = ManagedComponentCatalog.DefaultForTool("cmake", new("macos", "arm64"))!;
        await using (FileStream compressed = File.Create(macArchive))
        await using (GZipStream gzip = new(compressed, CompressionMode.Compress))
        await using (TarWriter tar = new(gzip, TarEntryFormat.Pax))
        {
            PaxTarEntry link = new(TarEntryType.SymbolicLink, mac.TarRoot + "/CMake.app/escape") { LinkName = "../../outside" };
            await tar.WriteEntryAsync(link, ct);
        }
        string apple = Path.Combine(root, "apple-payload");
        _ = Directory.CreateDirectory(apple);
        await RejectAsync<InvalidDataException>(() => ManagedToolStore.ExtractAsync(mac, macArchive, apple, ct));

        VerifiedCMakeInstaller installer = new();
        string digest = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(archive, ct)));
        ArtifactSource local = new(ArtifactSourceKind.Local, new Uri(archive));
        Dictionary<string, ArtifactSource> sourceMap = new(StringComparer.Ordinal)
        {
            [digest] = local
        };
        string json = JsonSerializer.Serialize(sourceMap, ProvisioningJson.Default.DictionaryStringArtifactSource);
        Check(JsonSerializer.Deserialize(json, ProvisioningJson.Default.DictionaryStringArtifactSource)?[digest] == local,
            "The reviewed acquisition map did not round trip.");
        await installer.DownloadVerifiedAsync(local.Location, digest, Path.Combine(root, "local-verified"), ct);
        await RejectAsync<InvalidDataException>(() => installer.DownloadVerifiedAsync(local.Location, new string('0', 64),
            Path.Combine(root, "local-tampered"), ct));
    }

    private static async Task LockAsync(string root, CancellationToken ct)
    {
        ProvisioningTarget target = new("macos", "arm64", "darwin") { Triple = "arm64-apple-darwin" };
        NativeToolchainOptions options = new(Guid.NewGuid(), target, NativeCompiler.AppleClang, "17.0.0", "26.0",
            SdkPolicy: NativeSdkPolicy.SystemOnly, DeveloperDirectory: "/Applications/Xcode.app/Contents/Developer");
        NativeEnvironmentLock document = new(new(ToolPlatform.MacOS, "arm64"), options,
            [new("native-compiler", "apple-installed", "17.0.0", ProvisioningOrigin.System, null, null),
             new("native-sdk", "apple-installed", "26.0", ProvisioningOrigin.System, null, null)], new('a', 64));
        NativeEnvironmentLock moved = document with
        {
            Options = options with { DeveloperDirectory = "/Users/other/Xcode.app/Contents/Developer" },
            ExecutionFingerprint = new('b', 64)
        };
        byte[] binary = BinaryNativeEnvironmentLock.Encode(document);
        Check(BinaryNativeEnvironmentLock.PortableIdentity(document) == BinaryNativeEnvironmentLock.PortableIdentity(moved) &&
            BinaryNativeEnvironmentLock.Identity(binary) != BinaryNativeEnvironmentLock.Identity(BinaryNativeEnvironmentLock.Encode(moved)) &&
            BinaryNativeEnvironmentLock.Decode(binary).Options.DeveloperDirectory == options.DeveloperDirectory,
            "The typed native lock confused portable identity with machine evidence.");
        string store = Path.Combine(root, "typed-native-store");
        string? previous = System.Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TOOL_STORE");
        System.Environment.SetEnvironmentVariable("CMAKEWORKFLOW_TOOL_STORE", store);
        try
        {
            string[] results = await Task.WhenAll(ManagedEnvironmentLocks.PublishNativeAsync(document, ct),
                ManagedEnvironmentLocks.PublishNativeAsync(document, ct));
            Check(results.All(result => result == BinaryNativeEnvironmentLock.Identity(binary)) &&
                (await ManagedEnvironmentLocks.ReadNativeAsync(results[0], ct)).ExecutionFingerprint == document.ExecutionFingerprint,
                "Concurrent typed native lock publication changed its identity.");
            string lockPath = Path.Combine(store, "manifests", results[0] + ".native.capnp");
            await File.WriteAllBytesAsync(lockPath, [.. binary, 0], ct);
            await RejectAsync<InvalidDataException>(() => ManagedEnvironmentLocks.ReadNativeAsync(results[0], ct));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("CMAKEWORKFLOW_TOOL_STORE", previous);
        }
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }

        throw new UnreachableException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new UnreachableException(message);
        }
    }
}
