using System.Collections.Immutable;
using CMakeWorkflow.Tooling.Toolchains;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal static class WindowsNativeToolchainProvider
{
    private static readonly string[] IncludeParts = ["ucrt", "shared", "um", "winrt", "cppwinrt"];
    internal static readonly ProvisioningProviderId ProviderId = new("windows-installed");

    internal static async Task<NativeInstalledProvider> DiscoverAsync(NativeToolchainOptions options,
        ProvisioningHost host, SystemToolingRuntime runtime, CancellationToken cancellationToken)
    {
        ToolchainInventory inventory = await WindowsToolchains.DiscoverAsync(cancellationToken);
        List<NativeInstallation> installed = [];
        ToolchainCandidate[] sdks =
        [
            .. inventory.Candidates.Where(item => item.Role == "sdk" &&
                                                  item.Version is not null &&
                                                  NativeToolchainProvisioning.SupportsSdk(options, item.Version) &&
                                                  ValidSdk(item.Path, item.Version))
        ];
        if (options.SdkPolicy != NativeSdkPolicy.ManagedOnly)
        {
            foreach (ToolchainCandidate sdk in sdks)
            {
                string version = sdk.Version!;
                string root = Path.GetDirectoryName(Path.GetDirectoryName(sdk.Path))!;
                string bin = Path.Combine(root, "bin", version, "x64");
                string um = Path.Combine(root, "Lib", version, "um", "x64");
                string ucrt = Path.Combine(root, "Lib", version, "ucrt", "x64");
                installed.Add(NativeInstalledProvider.Create("native-sdk", ProviderId, sdk.Id, version, host,
                    options.Target, [],
                    [
                        new(ProvisioningContributionKind.SdkRoot, "platform", root),
                        new(ProvisioningContributionKind.ExecutablePath, "windows-sdk", bin),
                        .. IncludePaths(sdk.Path),
                        new(ProvisioningContributionKind.LibraryPath, "windows-um", um),
                        new(ProvisioningContributionKind.LibraryPath, "windows-ucrt", ucrt),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-version-header",
                            Path.Combine(sdk.Path, "shared", "sdkddkver.h")),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-win32-header",
                            Path.Combine(sdk.Path, "um", "Windows.h")),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-ucrt-header",
                            Path.Combine(sdk.Path, "ucrt", "stdio.h")),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-kernel32",
                            Path.Combine(um, "kernel32.lib")),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-ucrt", Path.Combine(ucrt, "ucrt.lib")),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-resource-compiler",
                            Path.Combine(bin, "rc.exe"))
                    ],
                    [new("sdk-version", version), new("sdk-root", root)]));
            }
        }

        string? explicitCompiler = options.StandaloneCompiler;
        ToolchainCandidate[] clang = explicitCompiler is null
            ?
            [
                .. inventory.Candidates.Where(item => item.Flavor == "clang-cl")
                    .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            ]
            :
            [
                new(WindowsToolchains.CandidateId("clang-cl", explicitCompiler), "compiler", "clang-cl", "standalone",
                    explicitCompiler)
            ];
        foreach (ToolchainCandidate msvc in inventory.Candidates.Where(item =>
                     item.Flavor == "msvc" && item.VisualStudioInstanceId is not null && item.Version is not null &&
                     (options.VisualStudioInstance is null || string.Equals(item.VisualStudioInstanceId,
                         options.VisualStudioInstance, StringComparison.OrdinalIgnoreCase)) &&
                     (options.MsvcToolset is null || item.Version == options.MsvcToolset)))
        {
            string toolset = msvc.Version!;
            VisualStudioInstance instance =
                inventory.VisualStudio.Single(item => item.Id == msvc.VisualStudioInstanceId);
            string vcBin = Path.GetDirectoryName(msvc.Path)!;
            string vcRoot = Path.GetFullPath(Path.Combine(vcBin, "..", "..", ".."));
            if (!HasRuntime(vcRoot) || !File.Exists(Path.Combine(vcBin, "link.exe")) ||
                !File.Exists(Path.Combine(vcBin, "lib.exe")))
            {
                continue;
            }

            foreach (NativeInstallation sdk in installed.Where(item => item.Candidate.Component.Value == "native-sdk")
                         .ToArray())
            {
                try
                {
                    DeveloperEnvironmentSnapshot snapshot = await WindowsToolchains.InspectEnvironmentAsync(inventory,
                        new("vs:" + msvc.VisualStudioInstanceId, "x64", "x64", sdk.Candidate.Version, toolset),
                        cancellationToken);
                    if (snapshot.VisibleVariables.GetValueOrDefault("WindowsSDKVersion")?.TrimEnd('\\', '/') !=
                        sdk.Candidate.Version ||
                        snapshot.VisibleVariables.GetValueOrDefault("VCToolsVersion")?.TrimEnd('\\', '/') != toolset ||
                        !SamePath(snapshot.VisibleVariables.GetValueOrDefault("VCToolsInstallDir"), vcRoot) ||
                        !SamePath(snapshot.VisibleVariables.GetValueOrDefault("WindowsSdkDir"),
                            sdk.Evidence.Single(value => value.Name == "sdk-root").Value))
                    {
                        continue;
                    }

                    await AddCompilersAsync(new(new("native-sdk"), sdk.Candidate.Version, ProviderId, options.Target,
                        CandidateId: sdk.Candidate.CandidateId), snapshot.Fingerprint);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException
                                                  or TimeoutException)
                {
                    // This instance cannot activate the selected SDK. Other installed versions remain eligible.
                }
            }

            if (options.Compiler == NativeCompiler.ClangCl &&
                NativeToolchainProvisioning.SupportsSdk(options, WindowsSdkLayout.SdkVersion) &&
                (options.SdkPolicy == NativeSdkPolicy.ManagedOnly ||
                 (options.SdkPolicy == NativeSdkPolicy.PreferInstalled && options.AllowManagedSdkFallback)))
            {
                await AddCompilersAsync(new(new("windows-sdk"), WindowsSdkLayout.PackageVersion,
                    new("windows-sdk-nuget"), options.Target), null);
            }

            async Task AddCompilersAsync(ProvisioningRequirement sdk, string? capturedEnvironment)
            {
                foreach (ToolchainCandidate compiler in options.Compiler == NativeCompiler.Msvc ||
                                                        options.UseManagedCompiler
                             ? [msvc]
                             : clang)
                {
                    if (!File.Exists(compiler.Path))
                    {
                        continue;
                    }

                    string version = toolset;
                    if (options.Compiler == NativeCompiler.ClangCl && !options.UseManagedCompiler)
                    {
                        ToolCommandResult identity = await runtime.RunAsync(compiler.Path, ["--version"],
                            TimeSpan.FromSeconds(10), cancellationToken);
                        string? parsed = ToolingService.ExtractVersion(identity.Output)?.ToString();
                        if (identity.ExitCode != 0 ||
                            !identity.Output.StartsWith("clang version ", StringComparison.Ordinal) || parsed is null)
                        {
                            continue;
                        }

                        version = parsed;
                    }

                    string id = WindowsToolchains.CandidateId("native-" + msvc.Id + "-" + sdk.Component.Value + "-" +
                                                              (sdk.CandidateId ?? sdk.Version), compiler.Path);
                    int priority = sdk.Component.Value == "native-sdk" ? 100 : 0;
                    installed.Add(NativeInstalledProvider.Create("native-compiler", ProviderId, id, version, host,
                        options.Target, [sdk],
                        [
                            .. options.UseManagedCompiler
                                ? []
                                : new ProvisioningContribution[]
                                {
                                    new(ProvisioningContributionKind.Compiler, "c", compiler.Path),
                                    new(ProvisioningContributionKind.Compiler, "c++", compiler.Path)
                                },
                            new(ProvisioningContributionKind.Linker, "platform", Path.Combine(vcBin, "link.exe")),
                            new(ProvisioningContributionKind.PlatformMetadata, "ar", Path.Combine(vcBin, "lib.exe")),
                            new(ProvisioningContributionKind.ExecutablePath, "msvc", vcBin),
                            new(ProvisioningContributionKind.ExecutablePath, "selected-compiler",
                                Path.GetDirectoryName(compiler.Path)!),
                            new(ProvisioningContributionKind.IncludePath, "msvc", Path.Combine(vcRoot, "include")),
                            new(ProvisioningContributionKind.LibraryPath, "msvc", Path.Combine(vcRoot, "lib", "x64")),
                            new(ProvisioningContributionKind.VerificationFile, "msvc-stl-header",
                                Path.Combine(vcRoot, "include", "vector")),
                            new(ProvisioningContributionKind.VerificationFile, "msvc-crt",
                                Path.Combine(vcRoot, "lib", "x64", "libcmt.lib")),
                            new(ProvisioningContributionKind.VerificationFile, "msvc-stl",
                                Path.Combine(vcRoot, "lib", "x64", "libcpmt.lib"))
                        ],
                        [
                            new("compiler", compiler.Path), new("vs-instance", instance.Id),
                            new("vs-version", instance.Version),
                            new("msvc-toolset", toolset), new("runtime-root", vcRoot),
                            .. capturedEnvironment is null
                                ? []
                                : new ProvisioningValue[] { new("vsdevcmd-sha256", capturedEnvironment) }
                        ],
                        priority));
                }
            }
        }

        return new(ProviderId, installed.DistinctBy(item => item.Candidate.CandidateId));
    }

    private static bool SamePath(string? left, string right) => left is not null &&
                                                                string.Equals(Path.TrimEndingDirectorySeparator(left),
                                                                    Path.TrimEndingDirectorySeparator(right),
                                                                    StringComparison.OrdinalIgnoreCase);

    internal static bool HasRuntime(string root) =>
        File.Exists(Path.Combine(root, "include", "vector")) &&
        File.Exists(Path.Combine(root, "lib", "x64", "libcmt.lib")) &&
        File.Exists(Path.Combine(root, "lib", "x64", "libcpmt.lib"));

    internal static bool ValidSdk(string include, string version)
    {
        string root = Path.GetDirectoryName(Path.GetDirectoryName(include))!;
        return File.Exists(Path.Combine(include, "shared", "sdkddkver.h")) &&
               File.Exists(Path.Combine(include, "um", "Windows.h")) &&
               File.Exists(Path.Combine(include, "ucrt", "stdio.h")) &&
               File.Exists(Path.Combine(root, "Lib", version, "um", "x64", "kernel32.lib")) &&
               File.Exists(Path.Combine(root, "Lib", version, "ucrt", "x64", "ucrt.lib")) &&
               File.Exists(Path.Combine(root, "bin", version, "x64", "rc.exe")) &&
               File.Exists(Path.Combine(root, "bin", version, "x64", "mt.exe"));
    }

    private static IEnumerable<ProvisioningContribution> IncludePaths(string root) =>
        IncludeParts
            .Where(part => Directory.Exists(Path.Combine(root, part)))
            .Select(part => new ProvisioningContribution(ProvisioningContributionKind.IncludePath, "windows-" + part,
                Path.Combine(root, part)));
}