using System.Diagnostics;
using System.Runtime.InteropServices;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.DotNet.Tooling;

/// <summary>Resolves and verifies managed .NET SDK installations through shared provisioning.</summary>
public sealed class DotNetToolchainService
{
    private static readonly ProvisioningProviderId Provider = new("dotnet-managed-archive");
    private readonly string store;
    private readonly SystemToolingRuntime runtime = new();
    private readonly VerifiedCMakeInstaller installer = new();
    private readonly ProvisioningHost host;

    public DotNetToolchainService(string? managedToolStore = null)
    {
        store = ProvisioningResources.NormalizeDirectory(managedToolStore ?? ManagedToolStore.GetRoot());
        ManagedToolStore.CheckDirectoryPath(store);
        host = new(runtime.Platform, ManagedComponentCatalog.ArchitectureName(RuntimeInformation.ProcessArchitecture));
    }

    public async Task<DotNetToolchainResolution> ResolveAsync(DotNetToolchainRequirements requirements,
        string? existingLockSha256, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        cancellationToken.ThrowIfCancellationRequested();
        string rid = HostRid();
        EcosystemEnvironmentLock? required = existingLockSha256 is null
            ? null
            : await ReadLockAsync(existingLockSha256, cancellationToken);
        string requested = requirements.SdkVersion ?? required?.Runtime.Version ?? DotNetReleaseCatalog.SdkVersion;
        ManagedToolRelease? selectedRelease = DotNetReleaseCatalog.FindSdk(rid, requested);
        if (selectedRelease is null)
        {
            return Failure("unsupported-dotnet-sdk",
                $"SDK {requested} is not admitted for host {rid}. Available releases: " +
                string.Join(", ", DotNetReleaseCatalog.Distributions.Where(x => x.Kind == DotNetDistributionKind.Sdk &&
                    x.Release.Platform == rid).Select(x => x.Release.Version)));
        }

        ManagedToolRelease sdk = selectedRelease;
        if (requirements.WorkingDirectory is { } workspace && !Directory.Exists(workspace))
        {
            return Failure("invalid-workspace-directory",
                "The .NET workspace directory must exist before SDK resolution.");
        }

        DotNetCatalogDistribution? runtimeDistribution = requirements.Runtime is { } runtimeKind
            ? DotNetReleaseCatalog.Find(ToDistributionKind(runtimeKind), rid,
                requirements.RuntimeVersion ?? DotNetReleaseCatalog.RuntimeVersion)
            : null;
        if (requirements.Runtime is not null && runtimeDistribution is null)
        {
            return Failure("unsupported-dotnet-runtime",
                $"The requested {requirements.Runtime} runtime is not admitted for host {rid}.");
        }

        if (requirements.Runtime is null && requirements.RuntimeVersion is not null)
        {
            return Failure("runtime-version-without-kind", "Select a runtime kind when specifying a runtime version.");
        }

        string? workloadRequest = requirements.Workload ?? required?.SdkWorkload;
        DotNetSdkWorkload? workload = workloadRequest is null
            ? null
            : DotNetSdkWorkload.Select(workloadRequest, sdk.Version, rid, locked: requirements.Workload is null);
        if (workloadRequest is not null && workload is null)
        {
            return Failure("unsupported-dotnet-workload",
                $"Workload {workloadRequest} is unavailable for SDK {sdk.Version} on {rid}. The catalog supports wasi-experimental with SDK 10.0.405 on Linux x64.");
        }

        EcosystemEnvironmentLock document = Document(sdk, runtimeDistribution, workload);
        if (required is not null && required != document)
        {
            return Failure("conflicting-dotnet-toolchain-lock",
                "The existing .NET environment lock differs from the requested SDK.");
        }

        string selectionDigest =
            BinaryEcosystemEnvironmentLock.Identity(BinaryEcosystemEnvironmentLock.Encode(document));
        (ProvisioningEngine engine, ProvisioningRequest request) = Engine(sdk);
        ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
        DotNetWorkloadProvider? workloadProvider = workload is null ? null : new(store, host, sdk, workload, installer);
        ProvisioningPlan? workloadPlan = null;
        if (workloadProvider is not null)
        {
            (ProvisioningEngine workloadEngine, ProvisioningRequest workloadRequirements) = Engine(workloadProvider);
            workloadPlan = await workloadEngine.PlanAsync(workloadRequirements, cancellationToken);
        }

        bool installed =
            (workloadPlan ?? plan).Entries.All(item => item.Before.State == ProvisioningState.AlreadySatisfied);
        if (requirements.WorkingDirectory is { } directory && installed)
        {
            DotNetSdkSelection selection = await DotNetSdkResolver.ResolveAsync(
                Path.Combine(workloadProvider?.Location ?? ManagedToolStore.Location(store, sdk), MuxerName), directory,
                cancellationToken);
            if (!selection.Ready || selection.Version != requested)
            {
                return Failure(selection.DiagnosticCode ?? "sdk-requirement-conflict",
                    selection.DiagnosticMessage ??
                    $"Workspace SDK resolution selected {selection.Version}, not {requested}.");
            }
        }

        List<ProvisioningOutcome> availability =
            [.. plan.Entries.Select(item => new ProvisioningOutcome(item.Candidate.Component, item.Before))];
        if (workloadPlan is not null)
        {
            availability.AddRange(workloadPlan.Entries.Select(item =>
                new ProvisioningOutcome(item.Candidate.Component, item.Before)));
        }

        if (runtimeDistribution is not null)
        {
            (ProvisioningEngine runtimeEngine, ProvisioningRequest runtimeRequest) =
                Engine(runtimeDistribution.Release);
            ProvisioningPlan runtimePlan = await runtimeEngine.PlanAsync(runtimeRequest, cancellationToken);
            availability.AddRange(runtimePlan.Entries.Select(item =>
                new ProvisioningOutcome(item.Candidate.Component, item.Before)));
        }

        return new DotNetToolchainResolution(1, DotNetReleaseCatalog.Revision, host, requested, selectionDigest,
            [.. availability], [],
            existingLockSha256 is null
                ? "Selected exact admitted official releases."
                : "Existing lock matches the admitted release set.")
        {
            Runtime = requirements.Runtime,
            RuntimeVersion = runtimeDistribution?.Release.Version,
            Workload = workload
        };

        DotNetToolchainResolution Failure(string code, string message) => new(1, DotNetReleaseCatalog.Revision,
            host, null, null, [], [new(code, message)], null);
    }

    public async Task<DotNetToolchainInstallation> ProvisionAsync(DotNetToolchainRequirements requirements,
        string selectionSha256, string? existingLockSha256, CancellationToken cancellationToken)
    {
        ManagedEnvironmentLocks.RequireDigest(selectionSha256);
        DotNetToolchainResolution selection = await ResolveAsync(requirements, existingLockSha256, cancellationToken);
        ManagedToolRelease release = selection.SdkVersion is null
            ? throw new InvalidDataException(selection.Diagnostics.FirstOrDefault()?.Message ??
                                             "The .NET SDK selection is unavailable.")
            : DotNetReleaseCatalog.FindSdk(HostRid(), selection.SdkVersion) ??
              throw new InvalidDataException("The selected .NET SDK is no longer present in the admitted catalog.");
        if (selection.SelectionSha256 != selectionSha256 || selection.SdkVersion != release.Version)
        {
            throw new InvalidDataException(
                "Approved .NET SDK selection does not match the current workspace requirements and catalog.");
        }

        using FileStream deployment = ManagedToolStore.OpenMaintenanceLease(store);
        string lockPath = Path.Combine(store, "locks", "dotnet-toolchain.lock");
        ManagedToolStore.EnsureDirectory(Path.GetDirectoryName(lockPath)!);
        ManagedToolStore.RejectLink(new FileInfo(lockPath));
        await using FileStream lease = await ManagedToolStore.LockAsync(lockPath, cancellationToken);
        (ProvisioningEngine engine, ProvisioningRequest request) = Engine(release);
        ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
        ProvisioningResult result =
            await engine.ApplyAsync(plan, ProvisioningEngine.ApprovalSha256(plan), cancellationToken);
        if (result.Binding is null)
        {
            throw new InvalidDataException("Managed .NET SDK provisioning failed. " +
                                           string.Join(" ",
                                               result.Outcomes.Select(item => item.Observation.Diagnostic)));
        }

        string executable = Path.Combine(ManagedToolStore.Location(store, release), MuxerName);
        await VerifyMuxerAsync(executable, release.Version, cancellationToken);
        if (selection.Workload is { } workload)
        {
            DotNetWorkloadProvider provider = new(store, host, release, workload, installer);
            (ProvisioningEngine workloadEngine, ProvisioningRequest workloadRequirements) = Engine(provider);
            ProvisioningPlan workloadPlan = await workloadEngine.PlanAsync(workloadRequirements, cancellationToken);
            ProvisioningResult workloadResult = await workloadEngine.ApplyAsync(workloadPlan,
                ProvisioningEngine.ApprovalSha256(workloadPlan), cancellationToken);
            if (workloadResult.Binding is null)
            {
                throw new InvalidDataException("Managed .NET workload provisioning failed. " +
                                               string.Join(" ",
                                                   workloadResult.Outcomes.Select(item =>
                                                       item.Observation.Diagnostic)));
            }

            executable = Path.Combine(provider.Location, MuxerName);
        }

        if (requirements.WorkingDirectory is { } directory)
        {
            DotNetSdkSelection sdkSelection =
                await DotNetSdkResolver.ResolveAsync(executable, directory, cancellationToken);
            if (!sdkSelection.Ready || sdkSelection.Version != release.Version)
            {
                throw new InvalidDataException(sdkSelection.DiagnosticMessage ??
                                               $"Workspace global.json selected SDK {sdkSelection.Version}, which conflicts with the admitted {release.Version} SDK.");
            }
        }

        DotNetCatalogDistribution? runtimeDistribution = requirements.Runtime is { } runtimeKind
            ? DotNetReleaseCatalog.Find(ToDistributionKind(runtimeKind), HostRid(),
                requirements.RuntimeVersion ?? DotNetReleaseCatalog.RuntimeVersion)
            : null;
        string? runtimeExecutable = null;
        if (runtimeDistribution is not null)
        {
            (ProvisioningEngine runtimeEngine, ProvisioningRequest runtimeRequest) =
                Engine(runtimeDistribution.Release);
            ProvisioningPlan runtimePlan = await runtimeEngine.PlanAsync(runtimeRequest, cancellationToken);
            ProvisioningResult runtimeResult = await runtimeEngine.ApplyAsync(runtimePlan,
                ProvisioningEngine.ApprovalSha256(runtimePlan), cancellationToken);
            if (runtimeResult.Binding is null)
            {
                throw new InvalidDataException("Managed .NET runtime provisioning failed. " +
                                               string.Join(" ",
                                                   runtimeResult.Outcomes.Select(item => item.Observation.Diagnostic)));
            }

            runtimeExecutable = Path.Combine(ManagedToolStore.Location(store, runtimeDistribution.Release),
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            await VerifyRuntimeAsync(runtimeExecutable, runtimeDistribution, cancellationToken);
        }

        string digest =
            await ManagedEnvironmentLocks.PublishEcosystemAsync(
                Document(release, runtimeDistribution, selection.Workload), store, cancellationToken);
        return new DotNetToolchainInstallation(digest, host, release.Version, executable,
            Path.GetDirectoryName(executable)!)
        {
            Runtime = requirements.Runtime,
            RuntimeVersion = runtimeDistribution?.Release.Version,
            RuntimeDotNetExecutable = runtimeExecutable,
            RuntimeRoot = runtimeExecutable is null ? null : Path.GetDirectoryName(runtimeExecutable),
            Workload = selection.Workload
        };
    }

    public async Task<DotNetToolchainInstallation> VerifyAsync(string lockSha256, CancellationToken cancellationToken)
    {
        EcosystemEnvironmentLock document = await ReadLockAsync(lockSha256, cancellationToken);
        ManagedToolRelease release = DotNetReleaseCatalog.FindSdk(HostRid(), document.Runtime.Version) ??
                                     throw new InvalidDataException(
                                         "The locked .NET SDK is absent from the admitted catalog.");
        DotNetCatalogDistribution? runtimeDistribution =
            FindRuntime(document.ManagerId, document.ManagerVersion, document.ManagerDistribution);
        if (document.Host != host || document.CatalogRevision != DotNetReleaseCatalog.Revision ||
            document.Runtime != release || (document.ManagerId != "dotnet-sdk" && runtimeDistribution is null) ||
            document.ManagerDistribution != runtimeDistribution?.Release ||
            document.ManagerVersion != (runtimeDistribution?.Release.Version ?? release.Version))
        {
            throw new InvalidDataException("The .NET environment lock differs from the admitted host or SDK catalog.");
        }

        DotNetSdkWorkload? workload = document.SdkWorkload is null
            ? null
            : DotNetSdkWorkload.Select(document.SdkWorkload, release.Version, HostRid(), locked: true) ??
              throw new InvalidDataException(
                  "The locked workload does not match the admitted SDK, host, or workload catalog.");
        DotNetWorkloadProvider? provider = workload is null ? null : new(store, host, release, workload, installer);
        (ProvisioningEngine engine, ProvisioningRequest request) =
            provider is null ? Engine(release) : Engine(provider);
        _ = await engine.BindInstalledAsync(request, cancellationToken) ??
            throw new InvalidDataException(
                "The locked .NET SDK or SDK workload is missing or failed installed-tree verification.");
        string executable = Path.Combine(provider?.Location ?? ManagedToolStore.Location(store, release), MuxerName);
        await VerifyMuxerAsync(executable, release.Version, cancellationToken);
        string? runtimeExecutable = null;
        if (runtimeDistribution is not null)
        {
            (ProvisioningEngine runtimeEngine, ProvisioningRequest runtimeRequest) =
                Engine(runtimeDistribution.Release);
            _ = await runtimeEngine.BindInstalledAsync(runtimeRequest, cancellationToken) ??
                throw new InvalidDataException(
                    "The locked .NET runtime is missing or failed installed-tree verification.");
            runtimeExecutable = Path.Combine(ManagedToolStore.Location(store, runtimeDistribution.Release),
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            await VerifyRuntimeAsync(runtimeExecutable, runtimeDistribution, cancellationToken);
        }

        return new DotNetToolchainInstallation(lockSha256, host, release.Version, executable,
            Path.GetDirectoryName(executable)!)
        {
            Runtime = runtimeDistribution?.Kind switch
            {
                DotNetDistributionKind.Runtime => DotNetRuntimeKind.MicrosoftNet,
                DotNetDistributionKind.AspNetCoreRuntime => DotNetRuntimeKind.AspNetCore,
                DotNetDistributionKind.WindowsDesktopRuntime => DotNetRuntimeKind.WindowsDesktop,
                DotNetDistributionKind.Sdk => null,
                null => null,
                _ => null
            },
            RuntimeVersion = runtimeDistribution?.Release.Version,
            RuntimeDotNetExecutable = runtimeExecutable,
            RuntimeRoot = runtimeExecutable is null ? null : Path.GetDirectoryName(runtimeExecutable),
            Workload = workload
        };
    }

    private async Task<EcosystemEnvironmentLock> ReadLockAsync(string lockSha256, CancellationToken cancellationToken)
    {
        try
        {
            return await ManagedEnvironmentLocks.ReadEcosystemAsync(lockSha256, store, cancellationToken);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("The .NET toolchain lock is not present in the managed store.", error);
        }
    }

    private EcosystemEnvironmentLock Document(ManagedToolRelease sdk, DotNetCatalogDistribution? runtime,
        DotNetSdkWorkload? workload) =>
        new("dotnet", DotNetReleaseCatalog.Revision, host, sdk, runtime?.Release,
            runtime?.Release.Id ?? "dotnet-sdk", runtime?.Release.Version ?? sdk.Version,
            "dotnet", "dotnet", false, false, runtime?.MaximumExpandedBytes ?? 0)
        { SdkWorkload = workload?.Identity };

    private static string MuxerName => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    private static DotNetDistributionKind ToDistributionKind(DotNetRuntimeKind kind) => kind switch
    {
        DotNetRuntimeKind.MicrosoftNet => DotNetDistributionKind.Runtime,
        DotNetRuntimeKind.AspNetCore => DotNetDistributionKind.AspNetCoreRuntime,
        DotNetRuntimeKind.WindowsDesktop => DotNetDistributionKind.WindowsDesktopRuntime,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static DotNetCatalogDistribution? FindRuntime(string managerId, string managerVersion,
        ManagedToolRelease? managerDistribution)
    {
        if (managerId == "dotnet-sdk" && managerDistribution is null)
        {
            return null;
        }

        if (managerDistribution is null)
        {
            return null;
        }

        DotNetDistributionKind? kind = managerId switch
        {
            "dotnet-runtime" => DotNetDistributionKind.Runtime,
            "dotnet-aspnetcore-runtime" => DotNetDistributionKind.AspNetCoreRuntime,
            "dotnet-windowsdesktop" => DotNetDistributionKind.WindowsDesktopRuntime,
            _ => null
        };
        return kind is null
            ? null
            : DotNetReleaseCatalog.Find(kind.Value, managerDistribution.Platform, managerVersion);
    }

    private string HostRid() => ManagedComponentCatalog.Rid(new(host.Platform switch
    {
        ToolPlatform.Linux => "linux",
        ToolPlatform.Windows => "windows",
        ToolPlatform.MacOS => "macos",
        _ => "unsupported"
    }, host.Architecture));

    private (ProvisioningEngine Engine, ProvisioningRequest Request) Engine(ManagedToolRelease release)
    {
        ProvisioningRequirement requirement =
            new(new(release.Id), release.Version, Provider, CandidateId: release.Sha256);
        ComponentArchive archive = release.Source.EndsWith(".zip", StringComparison.Ordinal)
            ? ComponentArchive.ZipTree
            : ComponentArchive.TarGzip;
        bool isSdk = release.Id == "dotnet-sdk";
        string muxer = release.Platform.StartsWith("win-", StringComparison.Ordinal) ? "dotnet.exe" : "dotnet";
        ManagedArchiveLayout layout = new(archive, false, host, [],
            (root, ct) =>
                isSdk
                    ? VerifyMuxerAsync(Path.Combine(root, muxer), release.Version, ct)
                    : VerifyRuntimeAsync(Path.Combine(root, muxer), FindRuntime(release.Id, release.Version, release)!,
                        ct),
            root =>
            [
                new(ProvisioningContributionKind.ExecutablePath, "dotnet", root),
                new(ProvisioningContributionKind.Variable, "DOTNET_ROOT", root)
            ],
            release.Platform.StartsWith("win-", StringComparison.Ordinal) ? 1024L * 1024 * 1024 : null);
        ManagedArchiveProvider provider = new(runtime, installer, store, [release], Provider, null,
            new Dictionary<string, ManagedArchiveLayout>(StringComparer.Ordinal) { [release.Sha256] = layout });
        return (
            new(new(host.Platform, host.Architecture), [provider], provider.Catalog,
                Path.Combine(store, "locks", "provisioning-resources")),
            new(Guid.NewGuid(), new("dotnet-managed-sdk", DotNetReleaseCatalog.Revision), [requirement]));
    }

    private (ProvisioningEngine Engine, ProvisioningRequest Request) Engine(DotNetWorkloadProvider provider)
    {
        ProvisioningCandidate candidate = provider.Candidate;
        ProvisioningRequirement requirement = new(candidate.Component, candidate.Version, candidate.Provider,
            CandidateId: candidate.CandidateId);
        return (new(host, [provider], [candidate], Path.Combine(store, "locks", "provisioning-resources")),
            new(Guid.NewGuid(), new("dotnet-sdk-workload", DotNetReleaseCatalog.Revision), [requirement]));
    }

    private static async Task VerifyMuxerAsync(string executable, string version, CancellationToken cancellationToken)
    {
        executable = Path.Combine(Path.GetDirectoryName(executable)!,
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        ManagedToolStore.RejectLink(new FileInfo(executable));
        if (!File.Exists(executable))
        {
            throw new InvalidDataException("The .NET SDK distribution lacks dotnet executable.");
        }

        ProcessStartInfo start = new(executable)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--version");
        start.WorkingDirectory = Path.GetTempPath();
        start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(executable)!;
        start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment["DOTNET_CLI_HOME"] = Path.Combine(Path.GetTempPath(), "cmwf-dotnet-probe");
        ToolCommandResult result =
            await SystemToolingRuntime.RunAsync(start, TimeSpan.FromSeconds(15), cancellationToken);
        if (result.ExitCode != 0 || !string.Equals(result.Output.Trim(), version, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Managed dotnet did not report pinned SDK version {version}. {result.Error.Trim()}");
        }
    }

    private static async Task VerifyRuntimeAsync(string executable, DotNetCatalogDistribution distribution,
        CancellationToken cancellationToken)
    {
        executable = Path.Combine(Path.GetDirectoryName(executable)!,
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        ManagedToolStore.RejectLink(new FileInfo(executable));
        if (!File.Exists(executable))
        {
            throw new InvalidDataException("The .NET runtime distribution lacks dotnet executable.");
        }

        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath()
        };
        start.ArgumentList.Add("--list-runtimes");
        start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(executable)!;
        start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        start.Environment["DOTNET_NOLOGO"] = "1";
        ToolCommandResult result =
            await SystemToolingRuntime.RunAsync(start, TimeSpan.FromSeconds(15), cancellationToken);
        string runtimeName = distribution.Kind switch
        {
            DotNetDistributionKind.Runtime => "Microsoft.NETCore.App",
            DotNetDistributionKind.AspNetCoreRuntime => "Microsoft.AspNetCore.App",
            DotNetDistributionKind.WindowsDesktopRuntime => "Microsoft.WindowsDesktop.App",
            DotNetDistributionKind.Sdk => throw new InvalidDataException("The distribution is not a .NET runtime."),
            _ => throw new InvalidDataException("The distribution kind is unknown.")
        };
        bool found = result.Output.Split('\n').Any(line =>
            line.Trim().StartsWith(runtimeName + " " + distribution.Release.Version + " ", StringComparison.Ordinal));
        if (result.ExitCode != 0 || !found)
        {
            throw new InvalidDataException(
                $"Managed dotnet did not report pinned runtime {runtimeName} {distribution.Release.Version}. {result.Error.Trim()}");
        }
    }
}
