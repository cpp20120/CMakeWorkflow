using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal static class AppleToolchainProvider
{
    internal static readonly ProvisioningProviderId ProviderId = new("apple-installed");
    internal const string CommandLineTools = "/Library/Developer/CommandLineTools";
    private const string XcodeSelect = "/usr/bin/xcode-select";
    private const string Xcrun = "/usr/bin/xcrun";

    internal static async Task<NativeInstalledProvider> DiscoverAsync(NativeToolchainOptions options,
        ProvisioningHost host, SystemToolingRuntime runtime, CancellationToken cancellationToken)
    {
        List<NativeInstallation> candidates = [];
        ToolCommandResult selected =
            await runtime.RunAsync(XcodeSelect, ["-p"], TimeSpan.FromSeconds(10), cancellationToken);
        string? defaultDirectory = selected.ExitCode == 0 ? selected.Output.Trim() : null;
        string[] directories = options.DeveloperDirectory is { } developer
            ? [NormalizeDeveloperDirectory(developer)]
            :
            [
                .. new[] { defaultDirectory, CommandLineTools }.OfType<string>()
                    .Concat(Directory.Exists("/Applications")
                        ? Directory.EnumerateDirectories("/Applications", "*.app")
                            .Select(path => Path.Combine(path, "Contents", "Developer"))
                        : [])
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            ];
        foreach (string directory in directories.Where(Directory.Exists))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string executable = directory == CommandLineTools
                ? Path.Combine(directory, "usr", "bin", "clang")
                : Path.Combine(directory, "Toolchains", "XcodeDefault.xctoolchain", "usr", "bin", "clang");
            if (!File.Exists(executable))
            {
                continue;
            }

            Dictionary<string, string> environment = new(StringComparer.Ordinal)
            {
                ["DEVELOPER_DIR"] = directory,
                ["PATH"] = "/usr/bin:/bin",
                ["LC_ALL"] = "C"
            };

            async Task<ToolCommandResult> Run(string command, params string[] arguments)
            {
                // A cold xcrun lookup can invoke xcodebuild to resolve SDK metadata.
                TimeSpan timeout = TimeSpan.FromSeconds(command == Xcrun ? 60 : 15);
                try
                {
                    return await runtime.RunAsync(command, arguments, timeout, environment, cancellationToken);
                }
                catch (TimeoutException error)
                {
                    throw new TimeoutException(
                        $"Apple toolchain probe '{command} {string.Join(' ', arguments)}' timed out after {timeout} in developer directory '{directory}'.",
                        error);
                }
            }

            IEnumerable<string> sdkNames = SdkNames(directory);
            foreach (string sdkName in sdkNames)
            {
                ToolCommandResult path = await Run(Xcrun, "--sdk", sdkName, "--show-sdk-path");
                if (AppleAuthorizationDiagnostic(path) is { } problem)
                {
                    NativeInstallation blocked = NativeInstalledProvider.Create("native-compiler", ProviderId,
                        Id(directory),
                        options.CompilerVersion ?? "authorization-pending", host, options.Target, [], [],
                        [new("developer-directory", directory)], -1);
                    candidates.Add(blocked with
                    {
                        Blocker = new(ProvisioningState.RequiresUserAction, Diagnostic: problem)
                    });
                    break;
                }

                string root = path.Output.Trim();
                if (path.ExitCode != 0 || !HasSdkLayout(root))
                {
                    continue;
                }

                ToolCommandResult sdk = await Run(Xcrun, "--sdk", sdkName, "--show-sdk-version");
                string sdkVersion = sdk.Output.Trim();
                if (sdk.ExitCode != 0 || !Version.TryParse(sdkVersion, out _) ||
                    !NativeToolchainProvisioning.SupportsSdk(options, sdkVersion) ||
                    !SupportsDeployment(root, options.DeploymentTarget))
                {
                    continue;
                }

                ToolCommandResult linker = await Run(Xcrun, "--sdk", sdkName, "--find", "ld");
                ToolCommandResult archiver = await Run(Xcrun, "--sdk", sdkName, "--find", "ar");
                ToolCommandResult ranlib = await Run(Xcrun, "--sdk", sdkName, "--find", "ranlib");
                string? cc = options.Compiler == NativeCompiler.Clang && !options.UseManagedCompiler
                    ? options.StandaloneCompiler
                    : (await Run(Xcrun, "--sdk", sdkName, "--find", "clang")).Output.Trim();
                string? cxx = options.Compiler == NativeCompiler.Clang && !options.UseManagedCompiler && cc is not null
                    ? Path.Combine(Path.GetDirectoryName(cc)!, "clang++")
                    : (await Run(Xcrun, "--sdk", sdkName, "--find", "clang++")).Output.Trim();
                if (cc is null || cxx is null || !Path.IsPathFullyQualified(cc) || !Path.IsPathFullyQualified(cxx) ||
                    !File.Exists(cc) || !File.Exists(cxx) || linker.ExitCode != 0 || archiver.ExitCode != 0 ||
                    ranlib.ExitCode != 0 ||
                    !File.Exists(linker.Output.Trim()) || !File.Exists(archiver.Output.Trim()) ||
                    !File.Exists(ranlib.Output.Trim()))
                {
                    continue;
                }

                ToolCommandResult identity = await Run(cc, "--version");
                string? version = ToolingService.ExtractVersion(identity.Output)?.ToString();
                if (identity.ExitCode != 0 || version is null ||
                    identity.Output.StartsWith("Apple clang version ", StringComparison.Ordinal) !=
                    (options.Compiler == NativeCompiler.AppleClang || options.UseManagedCompiler))
                {
                    continue;
                }

                ToolCommandResult distribution = directory == CommandLineTools
                    ? await Run("/usr/sbin/pkgutil", "--pkg-info", "com.apple.pkg.CLTools_Executables")
                    : await Run("/usr/bin/xcodebuild", "-version");
                string sdkId = Id(root);
                string compilerId = Id(directory + "\0" + root + "\0" + cc);
                if (candidates.Any(item => item.Candidate.CandidateId == compilerId))
                {
                    continue;
                }

                int priority = (directory == defaultDirectory ? 100 : 0) + Version.Parse(sdkVersion).Major;
                candidates.Add(NativeInstalledProvider.Create("native-sdk", ProviderId, sdkId, sdkVersion, host,
                    options.Target, [],
                    [
                        new(ProvisioningContributionKind.SdkRoot, "platform", root),
                        new(ProvisioningContributionKind.Variable, "SDKROOT", root),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-settings",
                            Path.Combine(root, "SDKSettings.json")),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-libsystem",
                            Path.Combine(root, "usr", "lib", "libSystem.tbd")),
                        new(ProvisioningContributionKind.VerificationFile, "sdk-libc-header",
                            Path.Combine(root, "usr", "include", "stdio.h"))
                    ],
                    [new("sdk-version", sdkVersion), new("sdk-root", root)], priority));
                candidates.Add(NativeInstalledProvider.Create("native-compiler", ProviderId, compilerId, version, host,
                    options.Target,
                    [new(new("native-sdk"), sdkVersion, ProviderId, options.Target, CandidateId: sdkId)],
                    [
                        .. options.UseManagedCompiler
                            ? []
                            : new ProvisioningContribution[]
                            {
                                new(ProvisioningContributionKind.Compiler, "c", cc),
                                new(ProvisioningContributionKind.Compiler, "c++", cxx)
                            },
                        new(ProvisioningContributionKind.Linker, "platform", linker.Output.Trim()),
                        new(ProvisioningContributionKind.PlatformMetadata, "ar", archiver.Output.Trim()),
                        new(ProvisioningContributionKind.PlatformMetadata, "ranlib", ranlib.Output.Trim()),
                        new(ProvisioningContributionKind.Variable, "DEVELOPER_DIR", directory),
                        .. Deployment(options.DeploymentTarget)
                    ],
                    [
                        new("compiler", cc),
                        new("distribution", distribution.ExitCode == 0 ? distribution.Output.Trim() : directory),
                        new("compiler-identity", identity.Output.Trim())
                    ], priority));
            }
        }

        return new(ProviderId, candidates.DistinctBy(item => item.Candidate.CandidateId));
    }

    internal static string? AppleAuthorizationDiagnostic(ToolCommandResult result)
    {
        if (result.ExitCode == 0)
        {
            return null;
        }

        string diagnostic = result.Error.Trim();
        return diagnostic.Contains("license", StringComparison.OrdinalIgnoreCase) ||
               diagnostic.Contains("first launch", StringComparison.OrdinalIgnoreCase) ||
               diagnostic.Contains("runFirstLaunch", StringComparison.OrdinalIgnoreCase)
            ? diagnostic
            : null;
    }

    internal static bool HasSdkLayout(string root) =>
        Path.IsPathFullyQualified(root) && File.Exists(Path.Combine(root, "SDKSettings.json")) &&
        File.Exists(Path.Combine(root, "usr", "lib", "libSystem.tbd")) &&
        File.Exists(Path.Combine(root, "usr", "include", "stdio.h"));

    private static bool SupportsDeployment(string root, string? deployment)
    {
        if (deployment is null)
        {
            return true;
        }

        using FileStream file = File.OpenRead(Path.Combine(root, "SDKSettings.json"));
        using System.Text.Json.JsonDocument metadata = System.Text.Json.JsonDocument.Parse(file);
        if (!metadata.RootElement.TryGetProperty("SupportedTargets", out System.Text.Json.JsonElement targets) ||
            !targets.TryGetProperty("macosx", out System.Text.Json.JsonElement target))
        {
            return false;
        }

        Version requested = Version.Parse(deployment);
        return ValidBound("MinimumDeploymentTarget", minimum: true) &&
               ValidBound("MaximumDeploymentTarget", minimum: false);

        bool ValidBound(string name, bool minimum) =>
            !target.TryGetProperty(name, out System.Text.Json.JsonElement value) ||
            (Version.TryParse(value.GetString(), out Version? bound) &&
             (minimum ? requested >= bound : requested <= bound));
    }

    private static IEnumerable<string> SdkNames(string directory)
    {
        string sdkPath = Path.Combine(directory, "Platforms", "MacOSX.platform", "Developer", "SDKs");
        if (directory == CommandLineTools)
        {
            sdkPath = Path.Combine(directory, "SDKs");
        }

        return Directory.Exists(sdkPath)
            ? Directory.EnumerateDirectories(sdkPath, "MacOSX*.sdk").Select(path =>
                    "macosx" + Path.GetFileNameWithoutExtension(path)["MacOSX".Length..])
                .Prepend("macosx").Distinct(StringComparer.Ordinal)
            : ["macosx"];
    }

    private static string NormalizeDeveloperDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("The selected developer directory must be absolute.", nameof(path));
        }

        string full = Path.GetFullPath(path);
        return full.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(full, "Contents", "Developer")
            : full;
    }

    private static string Id(string path) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));

    private static IEnumerable<ProvisioningContribution> Deployment(string? value) => value is null
        ? []
        : [new(ProvisioningContributionKind.Variable, "MACOSX_DEPLOYMENT_TARGET", value)];
}