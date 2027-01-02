using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core;
using CMakeWorkflow.Tooling.Tools;
using CMakeWorkflow.Tooling.Provisioning;
using System.Diagnostics;

namespace CMakeWorkflow.CMake.Toolchains;

public sealed class WorkflowToolchainProvider : IWorkflowToolchainProvider
{
    private readonly string? snapshotId;
    private readonly string? snapshotRoot;
    private readonly Dictionary<string, IWorkflowToolchainProfileProvider> profiles = new(StringComparer.Ordinal);

    public WorkflowToolchainProvider() : this(null, null, [])
    {
    }

    public WorkflowToolchainProvider(IEnumerable<IWorkflowToolchainProfileProvider> extensions)
        : this(null, null, extensions)
    {
    }

    internal WorkflowToolchainProvider(string? snapshotId, string? snapshotRoot)
        : this(snapshotId, snapshotRoot, [])
    {
    }

    internal WorkflowToolchainProvider(string? snapshotId, string? snapshotRoot,
        IEnumerable<IWorkflowToolchainProfileProvider> extensions)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        this.snapshotId = snapshotId;
        this.snapshotRoot = snapshotRoot;
        Register(new BuiltInProfile("native-provisioned", ResolveNativeLockAsync));
        Register(new BuiltInProfile("linux-managed-clang", (binding, ct) => ResolveLinuxAsync(binding, ToolResolutionPolicy.ManagedOnly, ct)));
        Register(new BuiltInProfile("macos-appleclang", ResolveAppleClangAsync));
        Register(new BuiltInProfile("linux-ambient-gcc", (binding, ct) => ResolveLinuxAsync(binding, ToolResolutionPolicy.AllowSystem, ct)));
        Register(new BuiltInProfile("linux-ambient-clang", (binding, ct) => ResolveLinuxAsync(binding, ToolResolutionPolicy.AllowSystem, ct)));
        Register(new BuiltInProfile("linux-managed-tools-system-compiler", (binding, ct) => ResolveLinuxAsync(binding, ToolResolutionPolicy.ManagedOnly, ct)));
        Register(new BuiltInProfile("linux-allow-system-tools", (binding, ct) => ResolveLinuxAsync(binding, ToolResolutionPolicy.AllowSystem, ct)));
        foreach (IWorkflowToolchainProfileProvider provider in extensions)
        {
            ArgumentNullException.ThrowIfNull(provider);
            if (string.IsNullOrWhiteSpace(provider.ProfileId) || !provider.ProfileId.StartsWith("extension.", StringComparison.Ordinal) ||
                provider.ProfileId.Length <= "extension.".Length)
            {
                throw new ArgumentException("External toolchain profile IDs must be namespaced under extension.", nameof(extensions));
            }

            Register(provider);
        }
    }

    private void Register(IWorkflowToolchainProfileProvider provider)
    {
        if (!profiles.TryAdd(provider.ProfileId, provider))
        {
            throw new InvalidOperationException($"Duplicate toolchain profile '{provider.ProfileId}'.");
        }
    }

    public Task<WorkflowToolchainRuntime> ResolveAsync(WorkflowToolchainBinding binding, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binding);
        // Existing lock fields cannot be reassigned to an arbitrary extension.
        // Perform the same policy refusal before extension or platform dispatch.
        return binding.EnvironmentProfileId is not ("native-provisioned" or "linux-managed-clang") &&
               (binding.EnvironmentLockSha256 is not null || binding.VcpkgProjectSha256 is not null)
            ? throw new InvalidOperationException("Linux environment and vcpkg digests require linux-managed-clang.")
            : ResolveProfileAsync(binding, ct);
    }

    private Task<WorkflowToolchainRuntime> ResolveProfileAsync(WorkflowToolchainBinding binding, CancellationToken ct) =>
        binding.EnvironmentProfileId is { } id && profiles.TryGetValue(id, out IWorkflowToolchainProfileProvider? provider)
            ? (provider is BuiltInProfile ? provider.ResolveAsync(binding, ct) : ResolveExtensionAsync(provider, binding, ct))
            : new WindowsWorkflowToolchainProvider().ResolveAsync(binding, ct);

    private static async Task<WorkflowToolchainRuntime> ResolveExtensionAsync(IWorkflowToolchainProfileProvider provider,
        WorkflowToolchainBinding binding, CancellationToken ct)
    {
        WorkflowToolchainRuntime runtime = await provider.ResolveAsync(binding, ct);
        return string.Equals(runtime.EnvironmentProfileId, binding.EnvironmentProfileId, StringComparison.Ordinal)
            ? runtime
            : throw new InvalidDataException("Extension toolchain returned a different profile identity.");
    }

    private sealed class BuiltInProfile(string profileId, Func<WorkflowToolchainBinding, CancellationToken, Task<WorkflowToolchainRuntime>> resolve)
        : IWorkflowToolchainProfileProvider
    {
        public string ProfileId => profileId;
        public Task<WorkflowToolchainRuntime> ResolveAsync(WorkflowToolchainBinding binding, CancellationToken ct) => resolve(binding, ct);
    }

    private static async Task<WorkflowToolchainRuntime> ResolveNativeLockAsync(WorkflowToolchainBinding request,
        CancellationToken ct)
    {
        if (request.EnvironmentLockSha256 is not { } digest || request.VcpkgProjectSha256 is not null ||
            request.CMakeCandidateId is not null || request.NinjaCandidateId is not null ||
            request.CompilerCandidateId is not null ||
            request.SdkCandidateId is not null || request.Generator is not ("Ninja" or "Ninja Multi-Config"))
        {
            throw new InvalidDataException(
                "A native-provisioned workflow requires a verified native lock and a Ninja generator.");
        }

        (ProvisioningBinding binding, NativeToolchainOptions options, string fingerprint) =
            await NativeToolchainProvisioning.BindLockAsync(digest, ct);
        if (!options.IncludeManagedBuildTools || request.TargetArchitecture != options.Target.Architecture ||
            request.HostArchitecture != ManagedComponentCatalog.ExecutionHost().Architecture)
        {
            throw new InvalidDataException("The locked host, target and build tools do not match the workflow.");
        }

        bool apple = options.Target.OperatingSystem == "macos";
        string suffix = apple ? "" : ".exe";
        string cmakeBin = Required(ProvisioningContributionKind.ExecutablePath, "cmake");
        string cmake = Path.Combine(cmakeBin, "cmake" + suffix);
        string ctest = Path.Combine(cmakeBin, "ctest" + suffix);
        string ninja = Path.Combine(Required(ProvisioningContributionKind.ExecutablePath, "ninja"), "ninja" + suffix);
        string cc = Required(ProvisioningContributionKind.Compiler, "c");
        string cxx = Required(ProvisioningContributionKind.Compiler, "c++");
        string sdk = Required(ProvisioningContributionKind.SdkRoot,
            options.SdkPolicy == NativeSdkPolicy.ManagedOnly ? "windows-sdk" : "platform");
        ProcessStartInfo start = new();
        start.Environment.Clear();
        if (Environment.GetEnvironmentVariable("PATH") is { } path)
        {
            start.Environment["PATH"] = path;
        }

        binding.ApplyTo(start);
        Dictionary<string, string> variables = start.Environment.Where(item => item.Value is not null)
            .ToDictionary(item => item.Key, item => item.Value!,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return new(cmake, ninja, cxx, sdk, request.EnvironmentProfileId, request.Generator, fingerprint, variables)
        {
            CCompiler = cc,
            CTest = ctest,
            RequireConfiguredFingerprint = true,
            AppleArchitecture = apple ? options.Target.Architecture == "arm64" ? "arm64" : "x86_64" : null,
            AppleDeploymentTarget = options.DeploymentTarget
        };

        string Required(ProvisioningContributionKind kind, string name) =>
            binding.Contributions.Single(item => item.Kind == kind && item.Name == name).Value;
    }

    private static async Task<WorkflowToolchainRuntime> ResolveAppleClangAsync(WorkflowToolchainBinding binding,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
        {
            throw new PlatformNotSupportedException("The AppleClang Kit requires a macOS ARM64 Host.");
        }

        if (binding.HostArchitecture != "arm64" || binding.TargetArchitecture != "arm64" ||
            binding.Generator is not ("Ninja" or "Ninja Multi-Config") ||
            binding.CMakeCandidateId is not null || binding.NinjaCandidateId is not null ||
            binding.CompilerCandidateId is not null || binding.SdkCandidateId is not null)
        {
            throw new InvalidDataException(
                "The AppleClang Kit requires native ARM64 and host-discovered Ninja and Xcode tools.");
        }

        ToolingService tooling = new(new SystemToolingRuntime(), new VerifiedCMakeInstaller());
        ToolingPlan plan = await tooling.PlanAsync(["cmake-ninja"], PackageManagerKind.None, false, null, ct);
        if (!plan.Ready)
        {
            throw new InvalidOperationException("The AppleClang Kit requires CMake, CTest and Ninja on the Host.");
        }

        string cmake = AppleExecutable(plan, "cmake");
        string ctest = AppleExecutable(plan, "ctest");
        string ninja = AppleExecutable(plan, "ninja");
        string cc = await ReadAppleToolAsync(["--sdk", "macosx", "--find", "clang"], ct);
        string cxx = await ReadAppleToolAsync(["--sdk", "macosx", "--find", "clang++"], ct);
        string sdk = await ReadAppleToolAsync(["--sdk", "macosx", "--show-sdk-path"], ct);
        if (!Path.IsPathFullyQualified(cc) || !File.Exists(cc) || !Path.IsPathFullyQualified(cxx) ||
            !File.Exists(cxx) ||
            !Path.IsPathFullyQualified(sdk) || !Directory.Exists(sdk))
        {
            throw new InvalidOperationException("xcrun did not resolve a usable AppleClang compiler and macOS SDK.");
        }

        sdk = new DirectoryInfo(sdk).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? sdk;
        Dictionary<string, string> variables = CreateEnvironment(cmake, ninja, cc, cxx, binding.Generator);
        variables["SDKROOT"] = sdk;
        variables["MACOSX_DEPLOYMENT_TARGET"] = Environment.GetEnvironmentVariable("MACOSX_DEPLOYMENT_TARGET") ?? "";
        Dictionary<string, string?> environment =
            variables.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
        List<string> identity =
            [binding.Generator, sdk, await ReadAppleToolAsync(["--sdk", "macosx", "--show-sdk-version"], ct)];
        string settings = Path.Combine(sdk, "SDKSettings.json");
        if (File.Exists(settings))
        {
            identity.Add(await CommandExecution.Sha256Async(settings, ct));
        }

        foreach (string compiler in new[] { cc, cxx })
        {
            CommandResult version = await CommandExecution.RunAsync(compiler, ["--version"], "",
                TimeSpan.FromSeconds(15), environment, ct);
            if (version.ExitCode != 0 || version.Stdout is not { } output ||
                !output.StartsWith("Apple clang version ", StringComparison.Ordinal) ||
                !output.Contains("Target: arm64-apple-", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The selected compiler is not native ARM64 AppleClang.");
            }

            identity.Add(output);
        }

        foreach (string tool in new[] { cc, cxx, cmake, ctest, ninja })
        {
            identity.Add(tool);
            identity.Add(await CommandExecution.Sha256Async(tool, ct));
        }

        identity.AddRange(variables.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + pair.Value));
        string fingerprint =
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', identity))));
        return new(cmake, ninja, cxx, sdk, binding.EnvironmentProfileId, binding.Generator, fingerprint, variables)
        {
            CCompiler = cc,
            CTest = ctest,
            RequireConfiguredFingerprint = true
        };
    }

    private static string AppleExecutable(ToolingPlan plan, string id)
    {
        FileInfo command = new(plan.Tools.Single(tool => tool.Id == id).Command!);
        return command.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? command.FullName;
    }

    private static async Task<string> ReadAppleToolAsync(string[] args, CancellationToken ct)
    {
        CommandResult result =
            await CommandExecution.RunAsync("/usr/bin/xcrun", args, "", TimeSpan.FromSeconds(15), null, ct);
        return result.ExitCode == 0 && result.Stdout is { } output && !string.IsNullOrWhiteSpace(output)
            ? output.Trim()
            : throw new InvalidOperationException("xcrun could not resolve AppleClang and the macOS SDK.");
    }

    private async Task<WorkflowToolchainRuntime> ResolveLinuxAsync(WorkflowToolchainBinding binding,
        ToolResolutionPolicy policy, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException("The managed tools execution profile requires Linux x86-64.");
        }

        bool explicitAmbient = binding.EnvironmentProfileId is "linux-ambient-gcc" or "linux-ambient-clang";
        bool managedCompiler = binding.EnvironmentProfileId == "linux-managed-clang";
        if (binding.HostArchitecture != "x64" || binding.TargetArchitecture != "x64" ||
            binding.Generator is not ("Ninja" or "Ninja Multi-Config") ||
            (!managedCompiler && (binding.CompilerCandidateId is not (null or "system") ||
                                  binding.SdkCandidateId is not null)))
        {
            throw new InvalidOperationException(
                "This profile requires native x64 and Ninja. Use linux-managed-clang to select a managed compiler or SDK identity.");
        }

        SystemToolingRuntime runtime = new();
        ToolchainEnvironmentLock? locked = binding.EnvironmentLockSha256 is { } environmentLock
            ? await ManagedEnvironmentLocks.ReadAsync(environmentLock, ct)
            : null;
        if (locked is not null && locked.Generator != binding.Generator)
        {
            throw new InvalidOperationException("The workflow generator differs from its approved environment lock.");
        }

        if (locked is not null && binding.VcpkgProjectSha256 is not null &&
            locked.Components.Any(component => component.Distribution != ToolCatalog.ManagedRelease(
                ManagedComponentCatalog.Find(component.Id, component.Version)!.Tools[0])))
        {
            throw new InvalidOperationException(
                "The vcpkg project requires the existing pinned Linux toolchain releases.");
        }

        ToolingService tooling = new(runtime, new VerifiedCMakeInstaller())
        {
            FindManagedRelease = tool =>
                locked is null ? ToolCatalog.ManagedRelease(tool) : ToolchainEnvironment.ReleaseForTool(locked, tool)
        };
        string profile = managedCompiler ? "linux-clang" : "cmake-ninja";
        ToolingPlan plan = await tooling.PlanAsync([profile], PackageManagerKind.None, false, null, ct,
            resolutionPolicy: explicitAmbient ? null : policy);
        if (!plan.Ready)
        {
            string pending = string.Join(", ",
                plan.Tools.Where(tool => !tool.Installed).Select(tool => tool.DisplayName));
            throw new InvalidOperationException(
                $"Missing tools or SDK: {pending}. Review tooling plan --profile {profile} --tool-policy {policy} and apply it explicitly.");
        }

        ToolStatus cmake = plan.Tools.Single(t => t.Id == "cmake");
        ToolStatus ctest = plan.Tools.Single(t => t.Id == "ctest");
        ToolStatus ninja = plan.Tools.Single(t => t.Id == "ninja");
        if (!MatchesCandidate(binding.CMakeCandidateId, cmake) || !MatchesCandidate(binding.NinjaCandidateId, ninja))
        {
            throw new InvalidOperationException("The resolved tool differs from the requested managed release digest.");
        }

        ToolStatus? clang = managedCompiler ? plan.Tools.Single(t => t.Id == "clang++") : null;
        ToolStatus? sdk = managedCompiler ? plan.Tools.Single(t => t.Id == "sysroot") : null;
        ToolStatus? linker = managedCompiler ? plan.Tools.Single(t => t.Id == "ld.lld") : null;
        if ((clang is not null && !MatchesCandidate(binding.CompilerCandidateId, clang)) ||
            (sdk is not null && !MatchesCandidate(binding.SdkCandidateId, sdk)))
        {
            throw new InvalidOperationException(
                "The selected compiler or SDK differs from the requested managed digest.");
        }

        bool gcc = binding.EnvironmentProfileId == "linux-ambient-gcc";
        string cName = explicitAmbient ? gcc ? "gcc" : "clang" : "cc";
        string cxxName = explicitAmbient ? gcc ? "g++" : "clang++" : "c++";
        string cc = managedCompiler
            ? plan.Tools.Single(t => t.Id == "clang").Command!
            : runtime.Resolve(cName, "") ??
              throw new InvalidOperationException("The execution profile requires an installed " + cName + ".");
        string cxx = clang?.Command ?? runtime.Resolve(cxxName, "") ??
            throw new InvalidOperationException("The execution profile requires an installed " + cxxName + ".");
        Dictionary<string, string> environment =
            CreateEnvironment(cmake.Command!, ninja.Command!, cc, cxx, binding.Generator);
        LinuxCompilerConfiguration? compiler = null;
        string triple = managedCompiler ? ManagedLinuxSdk.TargetTriple : await ReadTargetAsync(cxx, environment, ct);
        if (sdk?.Command is { } sysroot && linker?.Command is { } ld)
        {
            string bin = Path.GetDirectoryName(ld) ??
                         throw new InvalidDataException("Missing managed LLVM bin directory.");
            compiler = new(sysroot, triple, ld, Path.Combine(bin, "llvm-ar"), Path.Combine(bin, "llvm-ranlib"),
                ManagedLinuxSdk.DriverFlags(sysroot, ld));
            ConfigureManagedEnvironment(environment, bin);
        }
        else if (await ReadTargetAsync(cc, environment, ct) != triple)
        {
            throw new InvalidOperationException("The host C and C++ compilers report different target triples.");
        }

        string? ambientVersion = explicitAmbient
            ? await VerifyAmbientCompilerAsync(
                cc, cxx, gcc, triple, environment, ct)
            : null;
        ManagedVcpkgInstallation? packages = binding.VcpkgProjectSha256 is { } dependencyPlan
            ? await VcpkgProjects.ResolveAsync(dependencyPlan, snapshotId, snapshotRoot, ct)
            : null;
        if (packages?.BinaryReceiptIdentity is not null && packages.EnvironmentSha256 != binding.EnvironmentLockSha256)
        {
            throw new InvalidDataException("The native vcpkg receipt binds another managed environment.");
        }

        LinuxToolchainIdentity linux = new(await IdentifyAsync(cmake, ct), await IdentifyAsync(ctest, ct),
            await IdentifyAsync(ninja, ct), cc, await CommandExecution.Sha256Async(cc, ct),
            await CommandExecution.Sha256Async(cxx, ct), triple)
        {
            CompilerVersion = clang?.Version ?? ambientVersion,
            CompilerArtifactSha256 = clang?.Sha256,
            SdkArtifactSha256 = sdk?.Sha256,
            Linker = linker is null ? null : await IdentifyAsync(linker, ct),
            Runtime = managedCompiler ? ManagedLinuxSdk.Runtime : null,
            EnvironmentLockSha256 = binding.EnvironmentLockSha256,
            VcpkgProjectSha256 = binding.VcpkgProjectSha256,
            VcpkgPackageTreeSha256 = packages?.PackageTreeSha256,
            VcpkgDownloadTreeSha256 = packages?.DownloadTreeSha256
        };
        List<string> paths = [cmake.Command!, ctest.Command!, ninja.Command!];
        if (compiler is not null)
        {
            paths.AddRange(
                [compiler.Sysroot, compiler.Linker, compiler.Archiver, compiler.Ranlib, compiler.DriverFlags]);
        }

        WorkflowVcpkgConfiguration? vcpkg = null;
        if (packages is not null)
        {
            vcpkg = new(packages.ManifestRoot, packages.InstalledDirectory, packages.VcpkgToolchain,
                packages.ChainloadToolchain, packages.Triplet);
            paths.AddRange([
                packages.ManifestRoot, packages.InstalledDirectory, packages.VcpkgToolchain, packages.ChainloadToolchain
            ]);
        }

        string fingerprint = Fingerprint(linux, binding, paths, environment, packages?.BinaryReceiptIdentity);
        return new(cmake.Command!, ninja.Command, cxx, sdk?.Command, binding.EnvironmentProfileId, binding.Generator,
            fingerprint,
            environment.ToFrozenDictionary(StringComparer.Ordinal))
        {
            Vcpkg = vcpkg,
            VcpkgReceiptIdentity = packages?.BinaryReceiptIdentity,
            LinuxCompiler = compiler,
            Linux = linux,
            CCompiler = cc,
            CTest = ctest.Command,
            RequireConfiguredFingerprint = true
        };
    }

    private static string Fingerprint(LinuxToolchainIdentity linux, WorkflowToolchainBinding binding,
        IEnumerable<string> executables, IReadOnlyDictionary<string, string> environment, string? binaryReceipt)
    {
        using MemoryStream identity = new();
        using (BinaryWriter writer = new(identity, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(binding.EnvironmentProfileId!);
            writer.Write(binding.Generator);
            writer.Write(JsonSerializer.Serialize(linux, WorkflowJson.Default.LinuxToolchainIdentity));
            foreach (string path in executables)
            {
                writer.Write(path);
            }

            foreach ((string key, string value) in environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.Write(key);
                writer.Write(value);
            }

            // Preserve every legacy key. Native vcpkg installations also bind the verified
            // receipt used for this toolchain, even when its package tree is unchanged.
            if (binaryReceipt is not null)
            {
                writer.Write("cmwf-native-vcpkg-receipt-v1");
                writer.Write(binaryReceipt);
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(identity.GetBuffer().AsSpan(0, (int)identity.Length)));
    }

    private static bool MatchesCandidate(string? candidate, ToolStatus tool) =>
        candidate is null || (tool.Sha256 is not null && candidate == "sha256:" + tool.Sha256);

    private static async Task<WorkflowToolSelection> IdentifyAsync(ToolStatus tool, CancellationToken ct) =>
        new(tool.Origin, tool.Version, tool.Sha256, await CommandExecution.Sha256Async(tool.Command!, ct));

    private static Dictionary<string, string> CreateEnvironment(string cmake, string ninja, string cc, string cxx,
        string generator)
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        IEnumerable<string> systemPaths = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified);
        string childPath = string.Join(Path.PathSeparator, new[]
        {
            Path.GetDirectoryName(cmake), Path.GetDirectoryName(ninja)
        }.Concat(systemPaths).Distinct(StringComparer.Ordinal));
        Dictionary<string, string> environment = new(StringComparer.Ordinal)
        {
            ["PATH"] = childPath,
            ["CC"] = cc,
            ["CXX"] = cxx,
            ["CMAKE_TOOLCHAIN_FILE"] = "",
            ["CMAKE_GENERATOR"] = generator,
            ["CMAKE_GENERATOR_PLATFORM"] = "",
            ["CMAKE_GENERATOR_TOOLSET"] = "",
            ["CMAKE_GENERATOR_INSTANCE"] = ""
        };
        foreach (string key in new[]
                 {
                     "CFLAGS", "CXXFLAGS", "LDFLAGS", "CMAKE_PREFIX_PATH", "CPATH",
                     "C_INCLUDE_PATH", "CPLUS_INCLUDE_PATH", "LIBRARY_PATH", "COMPILER_PATH", "GCC_EXEC_PREFIX",
                     "LD_PRELOAD", "LD_LIBRARY_PATH", "LD_AUDIT"
                 })
        {
            if (Environment.GetEnvironmentVariable(key) is { } value)
            {
                environment.Add(key, value);
            }
        }

        return environment;
    }

    private static void ConfigureManagedEnvironment(Dictionary<string, string> environment, string bin)
    {
        environment["PATH"] = bin + Path.PathSeparator + environment["PATH"];
        foreach (string key in new[] { "CFLAGS", "CXXFLAGS", "LDFLAGS", "CMAKE_PREFIX_PATH", "GCC_EXEC_PREFIX" })
        {
            environment[key] = "";
        }

        foreach (string key in new[]
                     { "CPATH", "C_INCLUDE_PATH", "CPLUS_INCLUDE_PATH", "LIBRARY_PATH", "COMPILER_PATH" })
        {
            environment[key] = "/dev/null";
        }
    }

    private static async Task<string> VerifyAmbientCompilerAsync(string cc, string cxx, bool gcc, string triple,
        Dictionary<string, string> environment, CancellationToken ct)
    {
        if (!triple.EndsWith("-gnu", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Ambient Linux Kits require a GNU ABI compiler.");
        }

        string? version = null;
        Dictionary<string, string?> variables =
            environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
        foreach ((string compiler, string language) in new[] { (cc, "c"), (cxx, "c++") })
        {
            CommandResult macros = await CommandExecution.RunAsync(compiler, ["-dM", "-E", "-x", language, "/dev/null"],
                "", TimeSpan.FromSeconds(15), variables, ct);
            string[] lines = (macros.Stdout ?? "").Split('\n');
            bool clang = lines.Any(line => line.StartsWith("#define __clang__ ", StringComparison.Ordinal));
            bool gnu = lines.Any(line => line.StartsWith("#define __GNUC__ ", StringComparison.Ordinal));
            string header = gcc ? "#define __VERSION__ " : "#define __clang_version__ ";
            string? observed =
                lines.FirstOrDefault(line => line.StartsWith(header, StringComparison.Ordinal))?[header.Length..]
                    .Trim();
            if (macros.ExitCode != 0 || (gcc ? clang || !gnu : !clang) || string.IsNullOrWhiteSpace(observed) ||
                (version is not null && version != observed))
            {
                throw new InvalidOperationException(
                    "The selected C and C++ compilers do not match the Kit compiler family and version.");
            }

            version = observed;
        }

        return version!;
    }

    private static async Task<string> ReadTargetAsync(string compiler, Dictionary<string, string> environment,
        CancellationToken ct)
    {
        CommandResult result = await CommandExecution.RunAsync(compiler, ["-dumpmachine"], "",
            TimeSpan.FromSeconds(15),
            environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal), ct);
        string triple = result.Stdout?.Trim() ?? "";
        return result.ExitCode == 0 && triple.StartsWith("x86_64-", StringComparison.Ordinal) &&
               triple.Contains("-linux", StringComparison.Ordinal) &&
               triple.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? triple
            : throw new InvalidOperationException(
                $"The host compiler does not report a native x86-64 Linux target: {compiler}.");
    }
}