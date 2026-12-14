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
        await VerifyDriftAsync(root, ct);
        await LocalBundleRegistrationsAsync(root, ct);
        await AppleCltAsync(root, ct);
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
            NativeToolchainProvisioning.Validate(options with { Target = target with { Architecture = "arm64" } },
                host);
            throw new UnreachableException("Windows x64 provider accepted an incompatible target.");
        }
        catch (PlatformNotSupportedException)
        {
        }

        ProvisioningProviderId system = new("fixture-windows");
        ProvisioningProviderId managed = new("fixture-managed");
        NativeInstallation sdk1 = NativeInstalledProvider.Create("sdk", system, "sdk-19041", "10.0.19041.0", host,
            target,
            [], [new(ProvisioningContributionKind.IncludePath, "windows", "sdk-includes")], []);
        NativeInstallation sdk2 = NativeInstalledProvider.Create("sdk", system, "sdk-26100", "10.0.26100.0", host,
            target, [], [], [], 20);
        NativeInstallation runtime = NativeInstalledProvider.Create("compiler", system, "compiler", "14.44", host,
            target,
            [new(new("sdk"), sdk1.Candidate.Version, system)],
            [new(ProvisioningContributionKind.IncludePath, "msvc", "runtime-includes")], []);
        NativeInstallation alternate =
            NativeInstalledProvider.Create("sdk", managed, "managed-sdk", "10.0.26100.0", host, target, [], [], []);
        alternate = alternate with { Candidate = alternate.Candidate with { Origin = ProvisioningOrigin.Managed } };
        NativeInstalledProvider platform = new(system, [sdk1, sdk2, runtime]);
        NativeInstalledProvider secondary = new(managed, [alternate]);
        ProvisioningEngine engine = new(host, [platform, secondary], [.. platform.Catalog, .. secondary.Catalog],
            Path.Combine(root, "native-locks"));
        ProvisioningRequest request = new(Guid.NewGuid(), new("fixture", "1"),
        [
            new(new("compiler"), Target: target), new(new("sdk"), Target: target)
            {
                VersionRange = new("10.0.19041.0", "10.0.27000.0"), Origin = ProvisioningOrigin.System
            }
        ]);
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
            Requirements =
            [
                new(new("sdk"), Target: target)
                {
                    Origin = ProvisioningOrigin.Managed, PreferredProvider = new("absent"), AllowProviderFallback = true
                }
            ]
        }, ct);
        Check(fallback.Entries[0].Candidate.Provider == managed,
            "An explicit fallback did not respect managed-only policy.");

        ProvisioningBinding binding = (await engine.BindInstalledAsync(request, ct))!;
        string? inherited = System.Environment.GetEnvironmentVariable("INCLUDE");
        ProcessStartInfo child = new();
        binding.ApplyTo(child);
        Check(
            child.Environment["INCLUDE"] == "runtime-includes;sdk-includes" &&
            System.Environment.GetEnvironmentVariable("INCLUDE") == inherited,
            "The Windows include path escaped its child environment or selected the wrong precedence.");

        ProvisioningHost mac = new(ToolPlatform.MacOS, "arm64");
        ProvisioningTarget darwin = new("macos", "x64", "darwin") { Triple = "x86_64-apple-darwin" };
        NativeToolchainProvisioning.Validate(
            options with { Target = darwin, Compiler = NativeCompiler.AppleClang, DeploymentTarget = "13.0" }, mac);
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
        Check(File.Exists(ManagedToolStore.ReleaseExecutable(payload, cmake, "cmake")),
            "Windows executable naming changed.");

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
            PaxTarEntry link = new(TarEntryType.SymbolicLink, mac.TarRoot + "/CMake.app/escape")
            { LinkName = "../../outside" };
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
        Check(
            JsonSerializer.Deserialize(json, ProvisioningJson.Default.DictionaryStringArtifactSource)?[digest] == local,
            "The reviewed acquisition map did not round trip.");
        await installer.DownloadVerifiedAsync(local.Location, digest, Path.Combine(root, "local-verified"), ct);
        await RejectAsync<InvalidDataException>(() => installer.DownloadVerifiedAsync(local.Location,
            new string('0', 64),
            Path.Combine(root, "local-tampered"), ct));
    }

    private static async Task LockAsync(string root, CancellationToken ct)
    {
        ProvisioningTarget target = new("macos", "arm64", "darwin") { Triple = "arm64-apple-darwin" };
        NativeToolchainOptions options = new(Guid.NewGuid(), target, NativeCompiler.AppleClang, "17.0.0", "26.0",
            SdkPolicy: NativeSdkPolicy.SystemOnly, DeveloperDirectory: "/Applications/Xcode.app/Contents/Developer");
        NativeEnvironmentLock document = new(new(ToolPlatform.MacOS, "arm64"), options,
        [
            new("native-compiler", "apple-installed", "17.0.0", ProvisioningOrigin.System, null, null),
            new("native-sdk", "apple-installed", "26.0", ProvisioningOrigin.System, null, null)
        ], new('a', 64));
        NativeEnvironmentLock moved = document with
        {
            Options = options with { DeveloperDirectory = "/Users/other/Xcode.app/Contents/Developer" },
            ExecutionFingerprint = new('b', 64)
        };
        byte[] binary = BinaryNativeEnvironmentLock.Encode(document);
        Check(BinaryNativeEnvironmentLock.PortableIdentity(document) ==
              BinaryNativeEnvironmentLock.PortableIdentity(moved) &&
              BinaryNativeEnvironmentLock.Identity(binary) !=
              BinaryNativeEnvironmentLock.Identity(BinaryNativeEnvironmentLock.Encode(moved)) &&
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
                  (await ManagedEnvironmentLocks.ReadNativeAsync(results[0], ct)).ExecutionFingerprint ==
                  document.ExecutionFingerprint,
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

    private static async Task VerifyDriftAsync(string root, CancellationToken ct)
    {
        foreach ((ToolPlatform platform, string name) in new[]
                 {
                     (ToolPlatform.MacOS, "Xcode-SDKSettings.json"), (ToolPlatform.Windows, "Windows-SDK-kernel32.lib")
                 })
        {
            string file = Path.Combine(root, name);
            await File.WriteAllTextAsync(file, "original SDK bytes", ct);
            ProvisioningBinding binding = ProvisioningBinding.Compose(platform,
                [new(ProvisioningContributionKind.VerificationFile, "sdk-file", file)], []);
            string original = await NativeToolchainVerifier.FingerprintAsync(binding, "same compiler", ct);
            Check(original == await NativeToolchainVerifier.FingerprintAsync(binding, "same compiler", ct),
                "Rechecking unchanged SDK input changed the fingerprint.");
            await File.WriteAllTextAsync(file, "updated SDK bytes", ct);
            Check(original != await NativeToolchainVerifier.FingerprintAsync(binding, "same compiler", ct),
                "An in-place SDK update passed the original execution fingerprint.");
            File.Delete(file);
            await RejectAsync<FileNotFoundException>(() =>
                NativeToolchainVerifier.FingerprintAsync(binding, "same compiler", ct));
        }
    }

    private static async Task LocalBundleRegistrationsAsync(string root, CancellationToken ct)
    {
        VerifiedLocalNativeBundle bundle = new(Path.Combine(root, "licensed-archive"), "26.0",
            new('a', 64), new('b', 64), "fixture-license-review");
        ProvisioningRequirement sdk = new(new("windows-sdk"), "10.0.26100.1742", new("windows-sdk-nuget"));
        (_, ProvisioningCandidate msvc) = PortableMsvcProvider.Register(bundle, sdk);
        (_, ProvisioningCandidate apple) = ManagedAppleSdkProvider.Register(bundle, "arm64", "x64");
        Check(msvc.Host == new ProvisioningHost(ToolPlatform.Windows, "x64") &&
              msvc.Dependencies.SequenceEqual([sdk]) &&
              apple.Host == new ProvisioningHost(ToolPlatform.MacOS, "arm64") && apple.Target?.Architecture == "x64" &&
              apple.Inputs.Any(item => item == new ProvisioningValue("license-review", bundle.LicenseReviewReference)),
            "Local proprietary bundles lost host, target, SDK dependency or license review evidence.");

        string portable = Path.Combine(root, "manual-msvc");
        foreach (string relative in new[]
                 {
                     "bin/Hostx64/x64/cl.exe", "bin/Hostx64/x64/link.exe", "bin/Hostx64/x64/lib.exe",
                     "include/vector", "lib/x64/libcmt.lib", "lib/x64/libcpmt.lib"
                 })
        {
            string file = Path.Combine(portable, relative);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "fixture", ct);
        }

        PortableMsvcProvider.VerifyLayout(portable);

        string sdkRoot = Path.Combine(root, "manual-sdk");
        await WriteLayoutAsync(sdkRoot, ct);
        ManagedAppleSdkProvider.VerifyLayout(sdkRoot, bundle.Version);
        try
        {
            ManagedAppleSdkProvider.VerifyLayout(sdkRoot, "25.0");
            throw new UnreachableException("An Apple SDK with a mismatched version was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static async Task AppleCltAsync(string root, CancellationToken ct)
    {
        string installRoot = Path.Combine(root, "clt-fixture");
        string resourceRoot = Path.Combine(root, "clt-fixture-resources");
        ProvisioningHost host = new(ToolPlatform.MacOS, "arm64");
        ProvisioningTarget target = new("macos", "arm64", "darwin") { Triple = "arm64-apple-darwin" };
        AppleCltRuntime runtime = new();
        AppleCommandLineToolsProvider provider = new(runtime, host, target, null, installRoot);
        ProvisioningCandidate candidate = provider.Candidate;
        ProvisioningEngine engine = new(host, [provider], [candidate], resourceRoot);
        ProvisioningRequest request = new(Guid.NewGuid(), new("apple-clt-fixture", "1"), [new(candidate.Component)]);
        ProvisioningPlan interactive = await engine.PlanAsync(request, ct);
        string interactiveApproval = ProvisioningEngine.ApprovalSha256(interactive);
        ProvisioningResult prompt = await engine.ApplyAsync(interactive, interactiveApproval, ct);
        Check(prompt.Outcomes[0].Observation.State == ProvisioningState.RequiresUserAction &&
              interactive.Entries[0].Action?.Arguments.SequenceEqual(["--install"]) == true,
            "The interactive Apple installer was treated as a finished installation.");

        using CancellationTokenSource canceled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        runtime.CancelOnLaunch = canceled;
        ProvisioningPlan canceledPlan = await engine.PlanAsync(request with { OperationId = Guid.NewGuid() }, ct);
        string canceledApproval = ProvisioningEngine.ApprovalSha256(canceledPlan);
        ProvisioningResult interrupted = await engine.ApplyAsync(canceledPlan, canceledApproval, canceled.Token);
        Check(interrupted.Outcomes[0].Observation.State == ProvisioningState.UnknownExternalOutcome,
            "Cancellation after starting Apple's installer lost the unknown external outcome.");
        Check((await engine.ReconcileAsync(canceledPlan, canceledApproval, ct))[0].Observation.State ==
              ProvisioningState.UnknownExternalOutcome, "Reconciliation invented a completed Apple installation.");

        ProvisioningResult replay = await engine.ApplyAsync(canceledPlan, canceledApproval, ct);
        Check(
            replay.Outcomes[0].Observation.State == ProvisioningState.RequiresUserAction && runtime.InstallerCalls == 2,
            "An operation with an unknown Apple installer outcome was dispatched again.");

        runtime.Receipt = "version: 26.0";
        Check((await engine.ReconcileAsync(canceledPlan, canceledApproval, ct))[0].Observation.State ==
              ProvisioningState.UnknownExternalOutcome, "A receipt alone satisfied Apple CLT layout verification.");
        string bin = Directory.CreateDirectory(Path.Combine(installRoot, "usr", "bin")).FullName;
        await File.WriteAllTextAsync(Path.Combine(bin, "clang"), "fixture", ct);
        await WriteLayoutAsync(Path.Combine(installRoot, "SDKs", "MacOSX26.0.sdk"), ct);
        Check((await engine.ReconcileAsync(canceledPlan, canceledApproval, ct))[0].Observation.State ==
            ProvisioningState.AlreadySatisfied && runtime.InstallerCalls == 2,
            "Reconciliation failed to observe completed Apple CLT or relaunched its installer.");
    }

    private static async Task WriteLayoutAsync(string root, CancellationToken ct)
    {
        _ = Directory.CreateDirectory(Path.Combine(root, "usr", "lib"));
        _ = Directory.CreateDirectory(Path.Combine(root, "usr", "include"));
        await File.WriteAllTextAsync(Path.Combine(root, "SDKSettings.json"), /*lang=json,strict*/ """{"Version":"26.0"}""", ct);
        await File.WriteAllTextAsync(Path.Combine(root, "usr", "lib", "libSystem.tbd"), "fixture", ct);
        await File.WriteAllTextAsync(Path.Combine(root, "usr", "include", "stdio.h"), "fixture", ct);
    }

    private sealed class AppleCltRuntime : IToolingRuntime
    {
        internal CancellationTokenSource? CancelOnLaunch { get; set; }
        internal string? Receipt { get; set; }
        internal int InstallerCalls { get; private set; }
        public ToolPlatform Platform => ToolPlatform.MacOS;
        public bool IsAdministrator => false;
        public string? Resolve(string command, string installDirectory) => null;

        public async Task<ToolCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            TimeSpan timeout, CancellationToken ct)
        {
            if (executable == "/usr/sbin/pkgutil")
            {
                return new(Receipt is null ? 1 : 0, Receipt ?? "", "");
            }

            Check(executable == "/usr/bin/xcode-select" && arguments.SequenceEqual(["--install"]),
                "Apple provisioning invoked an unexpected command.");
            InstallerCalls++;
            if (CancelOnLaunch is { } cancellation)
            {
                await cancellation.CancelAsync();
            }

            ct.ThrowIfCancellationRequested();
            return new(0, "", "");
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