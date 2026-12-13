using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal static class NativeToolchainVerifier
{
    internal static async Task<NativeToolchainVerification> VerifyAsync(ProvisioningBinding binding,
        NativeToolchainOptions options, CancellationToken cancellationToken)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-native-");
        ImmutableArray<NativeToolchainProbe>.Builder probes = ImmutableArray.CreateBuilder<NativeToolchainProbe>();
        bool windows = options.Target.OperatingSystem == "windows";
        string cc = Contribution(ProvisioningContributionKind.Compiler, "c");
        string cxx = Contribution(ProvisioningContributionKind.Compiler, "c++");
        string root = binding.Contributions.SingleOrDefault(value =>
            value.Kind == ProvisioningContributionKind.SdkRoot &&
            value.Name == "platform")?.Value ?? "";
        string arch = options.Target.Architecture == "arm64" ? "arm64" : "x86_64";
        string objectSuffix = windows ? ".obj" : ".o";
        string exe = windows ? "native-probe.exe" : "native-probe";
        string[] macFlags = windows
            ? []
            :
            [
                "-arch", arch, "-isysroot", root,
                .. options.DeploymentTarget is { } deployment ? new[] { "-mmacosx-version-min=" + deployment } : []
            ];
        const string c = """
                         #if defined(_WIN32)
                         #include <windows.h>
                         int platform_probe(void) { return GetCurrentProcessId() != 0; }
                         #else
                         #include <unistd.h>
                         int platform_probe(void) { return getpid() > 0; }
                         #endif
                         """;
        const string cpp = """
                           #include <vector>
                           extern "C" int platform_probe(void);
                           int main() { std::vector<int> values{platform_probe()}; return values.at(0) == 1 ? 0 : 1; }
                           """;
        try
        {
            ToolCommandResult identity = await Run("compiler-identity", cxx,
                [options.Compiler == NativeCompiler.Msvc ? "/?" : "--version"]);
            string identityOutput = identity.Output + identity.Error;
            bool expectedCompiler = options.Compiler switch
            {
                NativeCompiler.Msvc => identityOutput.Contains("Microsoft", StringComparison.OrdinalIgnoreCase),
                NativeCompiler.AppleClang =>
                    identityOutput.StartsWith("Apple clang version ", StringComparison.Ordinal),
                NativeCompiler.Clang or NativeCompiler.ClangCl => identityOutput.StartsWith("clang version ",
                    StringComparison.Ordinal),
                _ => false
            };
            if (!expectedCompiler)
            {
                throw new InvalidDataException(
                    $"Compiler output differs from the selected {options.Compiler} distribution.");
            }

            string fingerprint = await FingerprintAsync(binding, identityOutput, cancellationToken);
            string architectureCheck = arch == "arm64"
                ? "#if !defined(__aarch64__) && !defined(_M_ARM64)"
                : "#if !defined(__x86_64__) && !defined(_M_X64)";
            string architectureGuard = architectureCheck + "\n#error Unexpected target architecture\n#endif\n";
            if (windows)
            {
                string sdkBin = Contribution(ProvisioningContributionKind.ExecutablePath,
                    binding.Instances.Any(item => item.Component.Value == "windows-sdk")
                        ? "windows-sdk-headers"
                        : "windows-sdk");
                await File.WriteAllTextAsync(Path.Combine(temp.FullName, "probe.rc"), "1 RCDATA { 1 }\n",
                    cancellationToken);
                _ = await Run("resource-compiler", Path.Combine(sdkBin, "rc.exe"),
                    ["/nologo", "/fo", "probe.res", "probe.rc"]);
            }

            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "platform.c"), architectureGuard + c,
                cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "main.cpp"), architectureGuard + cpp,
                cancellationToken);
            _ = await Run("compile-c", cc, windows
                ? ["/nologo", "/c", "/MT", "/Foplatform.obj", "platform.c"]
                : [.. macFlags, "-c", "platform.c", "-o", "platform.o"]);
            _ = await Run("compile-cpp", cxx, windows
                ? ["/nologo", "/EHsc", "/c", "/MT", "/Fomain.obj", "main.cpp"]
                : [.. macFlags, "-stdlib=libc++", "-c", "main.cpp", "-o", "main.o"]);
            _ = await Run("link-runtime", windows ? Contribution(ProvisioningContributionKind.Linker, "platform") : cxx,
                windows
                    ?
                    [
                        "/nologo", "/MACHINE:X64", "/OUT:" + exe, "platform.obj", "main.obj", "probe.res",
                        "kernel32.lib"
                    ]
                    :
                    [
                        .. macFlags, "-stdlib=libc++",
                        "-fuse-ld=" + Contribution(ProvisioningContributionKind.Linker, "platform"),
                        "platform" + objectSuffix, "main" + objectSuffix, "-o", exe
                    ]);

            string executable = Path.Combine(temp.FullName, exe);
            if (!HasExecutableArchitecture(executable, options.Target))
            {
                throw new InvalidDataException(
                    "The linked executable format or architecture differs from the selected target.");
            }

            probes.Add(new("executable-format", true, windows ? "PE32+ AMD64" : "Mach-O " + arch));
            if (ManagedComponentCatalog.ExecutionHost().Architecture == options.Target.Architecture)
            {
                _ = await Run("execute", executable, []);
            }

            if (options.IncludeManagedBuildTools)
            {
                string cmakeBin = Contribution(ProvisioningContributionKind.ExecutablePath, "cmake");
                string ninjaBin = Contribution(ProvisioningContributionKind.ExecutablePath, "ninja");
                string suffix = windows ? ".exe" : "";
                await File.WriteAllTextAsync(Path.Combine(temp.FullName, "CMakeLists.txt"), """
                    cmake_minimum_required(VERSION 3.26)
                    project(NativeProbe LANGUAGES C CXX)
                    enable_testing()
                    add_executable(probe platform.c main.cpp)
                    add_test(NAME probe COMMAND probe)
                    """, cancellationToken);
                string[] cache = CMakeToolchainArguments(binding, options);
                foreach (string generator in new[] { "Ninja", "Ninja Multi-Config" })
                {
                    string build = generator == "Ninja" ? "single" : "multi";
                    _ = await Run("cmake-configure-" + build, Path.Combine(cmakeBin, "cmake" + suffix),
                    [
                        "-S", ".", "-B", build, "-G", generator,
                        "-DCMAKE_MAKE_PROGRAM=" + Path.Combine(ninjaBin, "ninja" + suffix), .. cache
                    ]);
                    _ = await Run("cmake-build-" + build, Path.Combine(cmakeBin, "cmake" + suffix),
                        ["--build", build, "--config", "Release"]);
                    if (ManagedComponentCatalog.ExecutionHost().Architecture == options.Target.Architecture)
                    {
                        _ = await Run("ctest-" + build, Path.Combine(cmakeBin, "ctest" + suffix),
                            ["--test-dir", build, "-C", "Release", "--output-on-failure"]);
                    }
                }
            }

            return new(true, probes.ToImmutable(), fingerprint);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException
                                          or BadImageFormatException or
                                          TimeoutException or System.ComponentModel.Win32Exception
                                          or UnauthorizedAccessException)
        {
            probes.Add(new("verification", false, error.Message));
            return new(false, probes.ToImmutable(), null);
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        string Contribution(ProvisioningContributionKind kind, string name) =>
            binding.Contributions.Single(item => item.Kind == kind && item.Name == name).Value;

        async Task<ToolCommandResult> Run(string step, string executable, string[] arguments)
        {
            ProcessStartInfo start = new(executable)
            {
                UseShellExecute = false,
                WorkingDirectory = temp.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            binding.ApplyTo(start);
            ToolCommandResult result =
                await SystemToolingRuntime.RunAsync(start, TimeSpan.FromMinutes(2), cancellationToken);
            if (result.ExitCode != 0)
            {
                string output = result.Output + "\n" + result.Error;
                throw new InvalidDataException($"{step} exited {result.ExitCode}: {output.Trim()}");
            }

            probes.Add(
                new(step, true, step == "compiler-identity" ? (result.Output + result.Error).Trim() : executable));
            return result;
        }
    }

    internal static string[] CMakeToolchainArguments(ProvisioningBinding binding, NativeToolchainOptions options)
    {
        string cc = binding.Contributions
            .Single(item => item.Kind == ProvisioningContributionKind.Compiler && item.Name == "c").Value;
        string cxx = binding.Contributions
            .Single(item => item.Kind == ProvisioningContributionKind.Compiler && item.Name == "c++").Value;
        string[] compilers = ["-DCMAKE_C_COMPILER=" + cc, "-DCMAKE_CXX_COMPILER=" + cxx];
        if (options.Target.OperatingSystem == "windows")
        {
            return compilers;
        }

        string sdk = binding.Contributions
            .Single(item => item.Kind == ProvisioningContributionKind.SdkRoot && item.Name == "platform").Value;
        string architecture = options.Target.Architecture == "x64" ? "x86_64" : options.Target.Architecture;
        return
        [
            .. compilers, "-DCMAKE_OSX_SYSROOT=" + sdk, "-DCMAKE_OSX_ARCHITECTURES=" + architecture,
            .. options.DeploymentTarget is { } value ? new[] { "-DCMAKE_OSX_DEPLOYMENT_TARGET=" + value } : []
        ];
    }

    internal static bool HasExecutableArchitecture(string path, ProvisioningTarget target)
    {
        using FileStream stream = File.OpenRead(path);
        if (target.OperatingSystem == "windows")
        {
            using PEReader reader = new(stream);
            return reader.PEHeaders.CoffHeader.Machine == Machine.Amd64 &&
                   reader.PEHeaders.PEHeader?.Magic == PEMagic.PE32Plus &&
                   (reader.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0;
        }

        Span<byte> header = stackalloc byte[16];
        stream.ReadExactly(header);
        return BinaryPrimitives.ReadUInt32LittleEndian(header) == 0xfeedfacf &&
               BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) ==
               (target.Architecture == "arm64" ? 0x0100000c : 0x01000007) &&
               BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) == 2;
    }

    internal static async Task<string> FingerprintAsync(ProvisioningBinding binding, string identity,
        CancellationToken cancellationToken)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(identity));
        HashSet<string> files =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (ProvisioningContribution contribution in binding.Contributions.OrderBy(item => item.Kind)
                     .ThenBy(item => item.Name, StringComparer.Ordinal))
        {
            hash.AppendData(
                Encoding.UTF8.GetBytes($"\0{contribution.Kind}\0{contribution.Name}\0{contribution.Value}"));
            if (contribution.Kind is ProvisioningContributionKind.Compiler or ProvisioningContributionKind.Linker or
                    ProvisioningContributionKind.VerificationFile && files.Add(contribution.Value))
            {
                await using FileStream executable = File.OpenRead(contribution.Value);
                hash.AppendData(await SHA256.HashDataAsync(executable, cancellationToken));
            }
        }

        foreach (ProvisioningInstance item in binding.Instances.OrderBy(item => item.Component.Value,
                     StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"\0{item.Component.Value}\0{item.InstanceId}\0{item.Version}"));
            foreach (ProvisioningValue value in item.Evidence.OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                hash.AppendData(Encoding.UTF8.GetBytes($"\0{value.Name}\0{value.Value}"));
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}