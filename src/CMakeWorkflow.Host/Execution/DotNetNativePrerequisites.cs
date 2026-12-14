using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.Host.Execution;

internal static class DotNetNativePrerequisites
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);
    private static readonly string[] LinuxRequiredLibraries = ["libc.so", "libz.so", "libstdc++.so", "crt1.o"];

    internal static async Task<ProcessArtifactEvidence?> BindAsync(DotNetExecutionSpec spec, ProcessStartInfo launch,
        WorkspaceReadPaths paths, string output, string log, CancellationToken cancellationToken)
    {
        if (!spec.NativeAot)
        {
            return null;
        }

        string rid = RequireHostRuntime(spec.RuntimeIdentifier, RuntimeInformation.RuntimeIdentifier);
        if (spec.GlobalProperties?.Keys.Any(OverridesPrerequisites) == true)
        {
            throw new InvalidDataException(
                "NativeAOT compiler, SDK, runtime and restore locations cannot override Host admission.");
        }

        DotNetNativeRestoreIdentity restored = await DotNetNativePacks.VerifyAsync(spec, paths, rid, cancellationToken);
        DotNetNativePlatformIdentity platform = OperatingSystem.IsLinux()
            ? await BindLinuxAsync(launch, rid, cancellationToken)
            : OperatingSystem.IsWindows() && rid == "win-arm64"
                ? await BindWindowsArm64Async(launch, cancellationToken)
                : await BindPlatformSdkAsync(launch, rid, cancellationToken);
        DotNetNativePrerequisiteReport report = new(1, rid, spec.ToolchainLock, platform, restored);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(report,
            DotNetNativePrerequisitesJson.Default.DotNetNativePrerequisiteReport);
        string leaf = "process-artifact-" + Path.GetFileNameWithoutExtension(log) + "-dotnet-native-prerequisites.json";
        await using FileStream artifact = new(paths.Require(Path.Combine(output, leaf)), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        await artifact.WriteAsync(bytes, cancellationToken);
        return new("dotnet.diagnostics.native-prerequisites", leaf, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes.Length);
    }

    internal static string RequireHostRuntime(string? target, string host)
    {
        return target is null
            ? throw new InvalidDataException("Typed NativeAOT publishing requires an explicit RuntimeIdentifier.")
            : target == host &&
               target is "linux-x64" or "linux-arm64" or "osx-x64" or "osx-arm64" or "win-x64" or "win-arm64"
            ? target
            : throw new InvalidDataException(
                $"NativeAOT target '{target}' cannot run on execution host '{host}'. Use a host with the matching native runtime identifier.");
    }

    private static bool OverridesPrerequisites(string name) =>
        name.StartsWith("Ilc", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Cpp", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("RuntimeIdentifier", StringComparison.OrdinalIgnoreCase) || name.ToUpperInvariant() is
            "SYSROOT" or "TARGETTRIPLE" or "LINKERFLAVOR" or "MSBUILDPROJECTEXTENSIONSPATH" or "PROJECTASSETSFILE" or
            "BASEINTERMEDIATEOUTPUTPATH" or "PUBLISHAOT" or "SELFCONTAINED" or "ILCOMPILERTARGETSPATH";

    private static async Task<DotNetNativePlatformIdentity> BindPlatformSdkAsync(ProcessStartInfo launch, string rid,
        CancellationToken cancellationToken)
    {
        bool windows = OperatingSystem.IsWindows();
        string arch = rid.EndsWith("arm64", StringComparison.Ordinal) ? "arm64" : "x64";
        ProvisioningTarget target = windows
            ? new("windows", arch, "msvc") { Triple = "x86_64-pc-windows-msvc" }
            : new("macos", arch, "darwin")
            {
                Triple = arch == "x64" ? "x86_64-apple-darwin" : "arm64-apple-darwin"
            };
        NativeToolchainProvisioning provisioned = await NativeToolchainProvisioning.DiscoverAsync(
            new(Guid.NewGuid(), target, windows ? NativeCompiler.Msvc : NativeCompiler.AppleClang,
                SdkPolicy: NativeSdkPolicy.SystemOnly), cancellationToken);
        (ProvisioningBinding? binding, NativeToolchainVerification verified) =
            await provisioned.VerifyInstalledAsync(cancellationToken);
        if (binding is null)
        {
            throw new InvalidDataException("NativeAOT requires a verified installed native SDK and linker. " +
                                           verified.Probes.LastOrDefault()?.Evidence);
        }

        string compiler = binding.Contributions
            .Single(item => item.Kind == ProvisioningContributionKind.Compiler && item.Name == "c").Value;
        string linker = binding.Contributions
            .Single(item => item.Kind == ProvisioningContributionKind.Linker && item.Name == "platform").Value;
        string sdk = binding.Contributions
            .Single(item => item.Kind == ProvisioningContributionKind.SdkRoot && item.Name == "platform").Value;
        binding.ApplyTo(launch);
        if (windows)
        {
            BindMsvcArguments(launch, linker,
                binding.Contributions.Single(item =>
                    item.Kind == ProvisioningContributionKind.PlatformMetadata && item.Name == "ar").Value);
        }
        else
        {
            BindUnixArguments(launch, compiler, linker, sdk);
        }

        ProvisioningInstance compilerInstance =
            binding.Instances.Single(item => item.Component.Value == "native-compiler");
        ProvisioningInstance sdkInstance = binding.Instances.Single(item => item.Component.Value == "native-sdk");
        return new(windows ? "MSVC" : "AppleClang", compilerInstance.Version, sdkInstance.Version,
            verified.ExecutionFingerprint, await FingerprintsAsync(compiler, linker,
                binding.Contributions.Where(item => item.Kind == ProvisioningContributionKind.VerificationFile)
                    .Select(item => (item.Name, item.Value)), cancellationToken));
    }

    private static async Task<DotNetNativePlatformIdentity> BindLinuxAsync(ProcessStartInfo launch, string rid,
        CancellationToken cancellationToken)
    {
        string compiler = RequireExecutable(launch.Environment["PATH"], "clang");
        string triple = await ProbeAsync(compiler, ["-dumpmachine"], launch, cancellationToken);
        string expected = rid == "linux-x64" ? "x86_64-" : "aarch64-";
        if (!triple.StartsWith(expected, StringComparison.Ordinal) ||
            !triple.Contains("linux", StringComparison.Ordinal) ||
            triple.Contains("musl", StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "Installed Clang does not target the selected Linux NativeAOT architecture and libc.");
        }

        string linker = await ProbeAsync(compiler, ["-print-prog-name=ld.bfd"], launch, cancellationToken);
        if (!Path.IsPathFullyQualified(linker) || !File.Exists(linker))
        {
            linker = RequireExecutable(launch.Environment["PATH"], "ld.lld");
        }

        IReadOnlyList<(string, string)> libraries = await Task.WhenAll(
            LinuxRequiredLibraries
                .Select(async name => (name,
                    await ProbeAsync(compiler, ["--sysroot=/", "-print-file-name=" + name], launch,
                        cancellationToken))));
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-nativeaot-");
        try
        {
            string source = Path.Combine(temp.FullName, "probe.c");
            await File.WriteAllTextAsync(source, "int main(void) { return 0; }\n", cancellationToken);
            _ = await ProbeAsync(compiler, [
                "--sysroot=/", "-fuse-ld=" + linker, source, "-lz", "-lstdc++", "-o",
                Path.Combine(temp.FullName, "probe")
            ], launch, cancellationToken);
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        BindUnixArguments(launch, compiler, linker, "/");
        return new("Clang", FirstLine(await ProbeAsync(compiler, ["--version"], launch, cancellationToken)),
            "host glibc (/)", null,
            await FingerprintsAsync(compiler, linker, libraries, cancellationToken));
    }

    private static async Task<DotNetNativePlatformIdentity> BindWindowsArm64Async(ProcessStartInfo launch,
        CancellationToken cancellationToken)
    {
        IDictionary<string, string?> env = launch.Environment;
        if (!env.TryGetValue("VSCMD_ARG_TGT_ARCH", out string? target) || target != "arm64" ||
            !env.TryGetValue("VSCMD_ARG_HOST_ARCH", out string? host) || host is not ("arm64" or "x64") ||
            !env.TryGetValue("VCToolsInstallDir", out string? toolset) || string.IsNullOrEmpty(toolset) ||
            !env.TryGetValue("WindowsSdkDir", out string? sdk) || string.IsNullOrEmpty(sdk) ||
            !env.TryGetValue("WindowsSDKVersion", out string? rawVersion) || string.IsNullOrEmpty(rawVersion) ||
            !Path.IsPathFullyQualified(toolset) || !Path.IsPathFullyQualified(sdk))
        {
            throw new InvalidDataException(
                "NativeAOT on Windows ARM64 requires the installed MSVC ARM64 developer environment and Windows SDK.");
        }

        string sdkVersion = rawVersion.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Version.TryParse(sdkVersion, out _))
        {
            throw new InvalidDataException("Invalid Windows SDK version in the MSVC ARM64 developer environment.");
        }

        string bin = Path.Combine(toolset, "bin", "Host" + host, "arm64");
        string compiler = Path.Combine(bin, "cl.exe");
        string linker = Path.Combine(bin, "link.exe");
        string archiver = Path.Combine(bin, "lib.exe");
        string crt = Path.Combine(toolset, "lib", "arm64");
        string um = Path.Combine(sdk, "Lib", sdkVersion, "um", "arm64");
        string ucrt = Path.Combine(sdk, "Lib", sdkVersion, "ucrt", "arm64");
        env["LIB"] = string.Join(Path.PathSeparator, crt, um, ucrt);
        env["PATH"] = bin + Path.PathSeparator + env["PATH"];
        ImmutableArray<DotNetNativeFileIdentity> fingerprints = await FingerprintsAsync(compiler, linker,
        [
            ("archiver", archiver), ("msvc-crt", Path.Combine(crt, "libcmt.lib")),
            ("msvc-c++", Path.Combine(crt, "libcpmt.lib")),
            ("kernel32", Path.Combine(um, "kernel32.lib")), ("ucrt", Path.Combine(ucrt, "ucrt.lib"))
        ], cancellationToken);
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-nativeaot-");
        try
        {
            string source = Path.Combine(temp.FullName, "probe.c");
            string obj = Path.Combine(temp.FullName, "probe.obj");
            string executable = Path.Combine(temp.FullName, "probe.exe");
            await File.WriteAllTextAsync(source,
                "#ifndef _M_ARM64\n#error Expected MSVC ARM64\n#endif\nint main(void) { return 0; }\n",
                cancellationToken);
            _ = await ProbeAsync(compiler, ["/nologo", "/c", "/MT", "/Fo" + obj, source], launch, cancellationToken);
            _ = await ProbeAsync(linker,
                ["/nologo", "/MACHINE:ARM64", "/OUT:" + executable, obj, "kernel32.lib", "ucrt.lib"], launch,
                cancellationToken);
            using PEReader image = new(File.OpenRead(executable));
            if (image.PEHeaders.CoffHeader.Machine != Machine.Arm64)
            {
                throw new InvalidDataException("The selected MSVC tools did not link a Windows ARM64 executable.");
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        BindMsvcArguments(launch, linker, archiver);
        _ = env.TryGetValue("VCToolsVersion", out string? toolsVersion);
        return new("MSVC", toolsVersion?.TrimEnd('\\', '/'), sdkVersion, null, fingerprints);
    }

    private static void BindMsvcArguments(ProcessStartInfo launch, string linker, string archiver)
    {
        launch.ArgumentList.Add("-p:IlcUseEnvironmentalTools=true");
        launch.ArgumentList.Add("-p:CppLinker=" + CommandPath(linker));
        launch.ArgumentList.Add("-p:CppLibCreator=" + CommandPath(archiver));
    }

    private static void BindUnixArguments(ProcessStartInfo launch, string compiler, string linker, string sysroot)
    {
        if (linker.Any(char.IsWhiteSpace))
        {
            throw new InvalidDataException("The Unix NativeAOT linker path cannot contain whitespace.");
        }

        launch.ArgumentList.Add("-p:CppCompilerAndLinker=" + CommandPath(compiler));
        launch.ArgumentList.Add("-p:LinkerFlavor=" + CommandPath(linker));
        launch.ArgumentList.Add("-p:SysRoot=" + CommandPath(sysroot));
    }

    private static string CommandPath(string path) => Path.IsPathFullyQualified(path) &&
                                                      !path.Any(character =>
                                                          char.IsControl(character) ||
                                                          character is '"' or ';' or ',' or '`' or '$' or '%')
        ? path
        : throw new InvalidDataException(
            "A native toolchain path cannot be represented safely as an MSBuild property.");

    private static string RequireExecutable(string? path, string name) => (path ?? string.Empty)
                                                                          .Split(Path.PathSeparator,
                                                                              StringSplitOptions.RemoveEmptyEntries)
                                                                          .Where(Path.IsPathFullyQualified)
                                                                          .Select(directory =>
                                                                              Path.Combine(directory, name))
                                                                          .FirstOrDefault(File.Exists)
                                                                          ?? throw new InvalidDataException(
                                                                              $"NativeAOT requires '{name}' on the execution host PATH.");

    private static async Task<string> ProbeAsync(string executable, string[] arguments, ProcessStartInfo launch,
        CancellationToken cancellationToken)
    {
        CommandResult command = await CommandExecution.RunAsync(executable, arguments, launch.WorkingDirectory,
            ProbeTimeout,
            (IReadOnlyDictionary<string, string?>?)launch.Environment, cancellationToken);
        return command.TimedOut || command.ExitCode != 0
            ? throw new InvalidDataException(
                "NativeAOT compiler or link probe failed. Verify the installed target runtime and SDK prerequisites.")
            : (command.Stdout ?? string.Empty).Trim();
    }

    private static async Task<ImmutableArray<DotNetNativeFileIdentity>> FingerprintsAsync(string compiler,
        string linker,
        IEnumerable<(string Name, string Path)> platformFiles, CancellationToken cancellationToken)
    {
        ImmutableArray<DotNetNativeFileIdentity>.Builder fingerprints = ImmutableArray.CreateBuilder<DotNetNativeFileIdentity>();
        foreach ((string name, string path) in new[] { ("compiler", compiler), ("linker", linker) }
                     .Concat(platformFiles)
                     .OrderBy(item => item.Item1, StringComparer.Ordinal))
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            {
                throw new InvalidDataException($"NativeAOT host prerequisite '{name}' is missing.");
            }

            fingerprints.Add(new(name, await CommandExecution.Sha256Async(path, cancellationToken)));
        }

        return fingerprints.ToImmutable();
    }

    private static string FirstLine(string value) => value.Split('\n', 2)[0].TrimEnd('\r');
}

internal sealed record DotNetNativeFileIdentity(string Role, string Sha256);

internal sealed record DotNetNativePlatformIdentity(
    string Compiler,
    string? CompilerVersion,
    string Sdk,
    string? ProvisioningFingerprint,
    ImmutableArray<DotNetNativeFileIdentity> Files);

internal sealed record DotNetNativePrerequisiteReport(
    int SchemaVersion,
    string RuntimeIdentifier,
    string ToolchainLock,
    DotNetNativePlatformIdentity Platform,
    DotNetNativeRestoreIdentity Restore);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DotNetNativePrerequisiteReport))]
internal sealed partial class DotNetNativePrerequisitesJson : JsonSerializerContext;