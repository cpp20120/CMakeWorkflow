using System.Collections.Immutable;
using System.Runtime.InteropServices;
using CMakeWorkflow.Tooling.Tools;
using CMakeWorkflow.Tooling.VisualStudio;

namespace CMakeWorkflow.Tooling.Provisioning;

/// <summary>Build-system-independent SDK selection and verification using the provisioning engine.</summary>
public sealed class NativeToolchainProvisioning
{
    private readonly ProvisioningEngine engine;
    private readonly NativeToolchainOptions options;
    private readonly ProvisioningRequest request;

    private NativeToolchainProvisioning(ProvisioningEngine engine, NativeToolchainOptions options,
        ProvisioningRequest request)
    {
        this.engine = engine;
        this.options = options;
        this.request = request;
    }

    public static Task<NativeToolchainProvisioning> DiscoverAsync(NativeToolchainOptions options,
        CancellationToken cancellationToken) => DiscoverAsync(options, null, cancellationToken);

    public static async Task<NativeToolchainProvisioning> DiscoverAsync(NativeToolchainOptions options,
        IReadOnlyDictionary<string, ArtifactSource>? sources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        SystemToolingRuntime runtime = new();
        string architecture = ManagedComponentCatalog.ArchitectureName(RuntimeInformation.ProcessArchitecture);
        ProvisioningHost host = new(runtime.Platform, architecture);
        Validate(options, host);
        string store = ManagedToolStore.GetRoot();
        VerifiedCMakeInstaller installer = new();
        bool apple = host.Platform == ToolPlatform.MacOS;
        NativeInstalledProvider platform = apple
            ? await AppleToolchainProvider.DiscoverAsync(options, host, runtime, cancellationToken)
            : await WindowsNativeToolchainProvider.DiscoverAsync(options, host, runtime, cancellationToken);
        ManagedArchiveProvider managed = ManagedArchiveProvider.ForHost(runtime, installer, store,
            RuntimeInformation.ProcessArchitecture, sources);
        List<IProvisioningProvider> providers = [managed, platform];
        List<ProvisioningCandidate> catalog = [.. managed.Catalog, .. platform.Catalog];
        ProvisioningRequirement compiler = new(new("native-compiler"),
            options.UseManagedCompiler ? null : options.CompilerVersion, platform.Id, options.Target);
        List<ProvisioningRequirement> requirements = [compiler];
        bool compatible = platform.Catalog.Any(item => item.Component == compiler.Component &&
                                                       (options.UseManagedCompiler || options.CompilerVersion is null ||
                                                        item.Version == options.CompilerVersion));
        if (apple)
        {
            AppleCommandLineToolsProvider clt = new(runtime, host, options.Target, options.AppleCltUpdateLabel);
            providers.Add(clt);
            catalog.Add(clt.Candidate);
            if (!compatible && options.DeveloperDirectory is null && options.Compiler == NativeCompiler.AppleClang &&
                options.CompilerVersion is null && options.SdkVersion is null && options.SdkRange is null &&
                options.DeploymentTarget is null &&
                (await clt.InspectAsync(clt.Candidate, cancellationToken)).State == ProvisioningState.Incomplete)
            {
                requirements[0] = new(clt.Candidate.Component, Provider: clt.Id, Target: options.Target);
            }
        }
        else
        {
            ManagedArchiveProvider sdk = WindowsSdkProvider.Create(runtime, installer, store, sources);
            providers.Add(sdk);
            catalog.AddRange(sdk.Catalog);
            if (options.VisualStudioInstance is not null || options.VisualStudioBootstrapper is not null ||
                options.VisualStudioInstallDirectory is not null)
            {
                VisualStudioSetupService setup = new(new SystemVisualStudioSetupBackend());
                VisualStudioSetupRequest setupRequest = new(
                    options.Compiler == NativeCompiler.ClangCl && !options.UseManagedCompiler
                        ? ["windows-cpp", "windows-cpp-clang"]
                        : ["windows-cpp"],
                    options.VisualStudioInstance, options.VisualStudioBootstrapper,
                    options.VisualStudioInstallDirectory,
                    options.VisualStudioBuildTools);
                (IProvisioningProvider provider, ProvisioningCandidate candidate) =
                    setup.CreateProvisioningRegistration(setupRequest);
                providers.Add(provider);
                catalog.Add(candidate);
                if (!compatible && options.MsvcToolset is null && options.CompilerVersion is null &&
                    options.SdkVersion is null &&
                    options.SdkRange is null && !(await setup.PlanAsync(setupRequest, cancellationToken)).Ready)
                {
                    requirements[0] = new(candidate.Component, Provider: provider.Id);
                }
            }
        }

        if (options.UseManagedCompiler)
        {
            requirements.Add(new(new("llvm"), options.CompilerVersion, ManagedArchiveProvider.ProviderId));
        }

        if (options.IncludeManagedBuildTools)
        {
            requirements.Add(new(new("cmake"), Provider: ManagedArchiveProvider.ProviderId));
            requirements.Add(new(new("ninja"), Provider: ManagedArchiveProvider.ProviderId));
        }

        return new(new(host, providers, catalog), options,
            new(options.OperationId, new("native-toolchain", "1"), [.. requirements]) { PreferInstalled = true });
    }

    public Task<ProvisioningPlan> PlanAsync(CancellationToken cancellationToken) =>
        engine.PlanAsync(request, cancellationToken);

    public Task<ProvisioningResult> ApplyAsync(ProvisioningPlan plan, string approvedSha256,
        CancellationToken cancellationToken) =>
        engine.ApplyAsync(plan, approvedSha256, cancellationToken);

    public Task<ImmutableArray<ProvisioningOutcome>> ReconcileAsync(ProvisioningPlan plan, string approvedSha256,
        CancellationToken cancellationToken) => engine.ReconcileAsync(plan, approvedSha256, cancellationToken);

    /// <summary>Runs C/C++ and link probes in a temporary directory, using only an installed binding.</summary>
    public async Task<(ProvisioningBinding? Binding, NativeToolchainVerification Verification)> VerifyInstalledAsync(
        CancellationToken cancellationToken)
    {
        ProvisioningBinding? binding = await engine.BindInstalledAsync(request, cancellationToken);
        if (binding is null || !binding.Contributions.Any(item => item.Kind == ProvisioningContributionKind.Compiler))
        {
            return (null,
                new(false, [new("installed", false, "The selected compiler and SDK require explicit provisioning.")],
                    null));
        }

        NativeToolchainVerification verified =
            await NativeToolchainVerifier.VerifyAsync(binding, options, cancellationToken);
        return (verified.Ready ? binding : null, verified);
    }

    public async Task<NativeToolchainLockReceipt> PublishLockAsync(CancellationToken cancellationToken)
    {
        (ProvisioningBinding? binding, NativeToolchainVerification verification) =
            await VerifyInstalledAsync(cancellationToken);
        if (binding is null)
        {
            throw new InvalidDataException(verification.Probes.LastOrDefault()?.Evidence ??
                                           "The toolchain is not ready.");
        }

        NativeEnvironmentLock document = Describe(binding, verification.ExecutionFingerprint!);
        string digest = await ManagedEnvironmentLocks.PublishNativeAsync(document, cancellationToken);
        return new(BinaryNativeEnvironmentLock.PortableIdentity(document), digest, document.ExecutionFingerprint);
    }

    internal static async Task<(ProvisioningBinding Binding, NativeToolchainOptions Options, string Fingerprint)>
        BindLockAsync(string digest, CancellationToken cancellationToken)
    {
        NativeEnvironmentLock approved = await ManagedEnvironmentLocks.ReadNativeAsync(digest, cancellationToken);
        ToolchainHost host = ManagedComponentCatalog.ExecutionHost();
        if (approved.Host != new ProvisioningHost(new SystemToolingRuntime().Platform, host.Architecture))
        {
            throw new InvalidDataException("This native environment lock requires a different execution host.");
        }

        NativeToolchainProvisioning selected = await DiscoverAsync(approved.Options, cancellationToken);
        (ProvisioningBinding? binding, NativeToolchainVerification verification) =
            await selected.VerifyInstalledAsync(cancellationToken);
        return binding is not null && approved.ExecutionFingerprint == verification.ExecutionFingerprint &&
               BinaryNativeEnvironmentLock.Encode(selected.Describe(binding, approved.ExecutionFingerprint))
                   .AsSpan().SequenceEqual(BinaryNativeEnvironmentLock.Encode(approved))
            ? (binding, approved.Options, approved.ExecutionFingerprint)
            : throw new InvalidDataException("The selected environment differs from its verified execution lock. " +
                                             (verification.Ready ? "" : verification.Probes.LastOrDefault()?.Evidence));
    }

    private NativeEnvironmentLock Describe(ProvisioningBinding binding, string fingerprint)
    {
        ProvisioningInstance compiler = binding.Instances.Single(item => item.Component.Value == "native-compiler");
        ProvisioningInstance sdk =
            binding.Instances.Single(item => item.Component.Value is "native-sdk" or "windows-sdk");
        bool managedSdk = sdk.Component.Value == "windows-sdk";
        bool apple = options.Target.OperatingSystem == "macos";
        NativeToolchainOptions selected = options with
        {
            SdkVersion = managedSdk ? WindowsSdkLayout.SdkVersion : sdk.Version,
            SdkPolicy = managedSdk ? NativeSdkPolicy.ManagedOnly : NativeSdkPolicy.SystemOnly,
            VisualStudioInstance = Evidence(compiler, "vs-instance"),
            MsvcToolset = Evidence(compiler, "msvc-toolset"),
            DeveloperDirectory = apple
                ? binding.Contributions.Single(item =>
                    item.Kind == ProvisioningContributionKind.Variable && item.Name == "DEVELOPER_DIR").Value
                : null,
            StandaloneCompiler = !options.UseManagedCompiler &&
                                 options.Compiler is NativeCompiler.Clang or NativeCompiler.ClangCl
                ? Evidence(compiler, "compiler")
                : null
        };
        ImmutableArray<NativeComponentIdentity> components =
        [
            .. binding.Instances.Select(item =>
            {
                string? archive = Evidence(item, "archive-sha256");
                return new NativeComponentIdentity(item.Component.Value, item.Provider.Value, item.Version,
                    archive is null ? ProvisioningOrigin.System : ProvisioningOrigin.Managed, archive,
                    Evidence(item, "tree-sha256"));
            })
        ];
        ToolchainHost host = ManagedComponentCatalog.ExecutionHost();
        return new(new(new SystemToolingRuntime().Platform, host.Architecture), selected, components, fingerprint);
    }

    private static string? Evidence(ProvisioningInstance item, string name) =>
        item.Evidence.SingleOrDefault(value => value.Name == name)?.Value;

    internal static bool SupportsSdk(NativeToolchainOptions options, string version) =>
        (options.SdkVersion is null || options.SdkVersion == version) &&
        (options.SdkRange is null || ProvisioningEngine.InRange(version, options.SdkRange));

    internal static void Validate(NativeToolchainOptions options, ProvisioningHost host)
    {
        ArgumentNullException.ThrowIfNull(options.Target);
        ProvisioningTarget target = options.Target;
        if (options.SdkRange is not null)
        {
            _ = ProvisioningEngine.InRange("0.0", options.SdkRange);
        }

        bool windows = host is { Platform: ToolPlatform.Windows, Architecture: "x64" } &&
                       target is
                       {
                           OperatingSystem: "windows", Architecture: "x64", Abi: "msvc",
                           Triple: "x86_64-pc-windows-msvc"
                       } &&
                       options.Compiler is NativeCompiler.Msvc or NativeCompiler.ClangCl;
        bool apple = host is { Platform: ToolPlatform.MacOS, Architecture: "x64" or "arm64" } &&
                     target is { OperatingSystem: "macos", Abi: "darwin" } &&
                     ((target.Architecture == "arm64" && target.Triple == "arm64-apple-darwin") ||
                      (target.Architecture == "x64" && target.Triple == "x86_64-apple-darwin")) &&
                     options.Compiler is NativeCompiler.AppleClang or NativeCompiler.Clang;
        if (!windows && !apple)
        {
            throw new PlatformNotSupportedException(
                $"Unsupported execution host, compiler and target: {host}, {options.Compiler}, {target}.");
        }

        if (!Enum.IsDefined(options.SdkPolicy) || options.OperationId == Guid.Empty ||
            (options.DeploymentTarget is not null && (!apple || !Version.TryParse(options.DeploymentTarget, out _))) ||
            (options.StandaloneCompiler is not null &&
             (!Path.IsPathFullyQualified(options.StandaloneCompiler) ||
              options.Compiler is not (NativeCompiler.Clang or NativeCompiler.ClangCl))) ||
            (options.UseManagedCompiler &&
             (options.StandaloneCompiler is not null ||
              options.Compiler is not (NativeCompiler.Clang or NativeCompiler.ClangCl))) ||
            (apple && options.Compiler == NativeCompiler.Clang && options.StandaloneCompiler is null &&
             !options.UseManagedCompiler) ||
            (apple && options.SdkPolicy == NativeSdkPolicy.ManagedOnly) ||
            (windows && options.Compiler == NativeCompiler.Msvc && options.SdkPolicy == NativeSdkPolicy.ManagedOnly) ||
            (options.AppleCltUpdateLabel is { } label && (!apple ||
                                                          !label.StartsWith("Command Line Tools for Xcode",
                                                              StringComparison.Ordinal) ||
                                                          label.Any(char.IsControl))) ||
            (!windows && (options.VisualStudioInstance is not null || options.MsvcToolset is not null ||
                          options.VisualStudioBootstrapper is not null ||
                          options.VisualStudioInstallDirectory is not null)) ||
            (!apple && options.DeveloperDirectory is not null))
        {
            throw new ArgumentException("Invalid toolchain options or unsupported compiler and SDK policy combination.",
                nameof(options));
        }
    }
}