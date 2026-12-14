using System.Collections.Immutable;
using System.Runtime.InteropServices;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal sealed class ManagedArchiveProvider(
    IToolingRuntime runtime,
    VerifiedCMakeInstaller? installer,
    string directory,
    IEnumerable<ManagedToolRelease> releases,
    ProvisioningProviderId? providerId = null,
    IReadOnlyDictionary<string, ArtifactSource>? sources = null,
    IReadOnlyDictionary<string, ManagedArchiveLayout>? layouts = null) : IProvisioningProvider
{
    internal static readonly ProvisioningProviderId ProviderId = new("managed-release");

    private readonly Dictionary<string, ManagedToolRelease> releases =
        releases.Distinct().ToDictionary(release => release.Sha256, StringComparer.Ordinal);

    private readonly Dictionary<string, ArtifactSource> sourceOverrides =
        sources is null ? [] : new(sources, StringComparer.Ordinal);

    public ProvisioningProviderId Id => providerId ?? ProviderId;

    public ProvisioningCapabilities Capabilities =>
        ProvisioningCapabilities.Install | ProvisioningCapabilities.Bind | ProvisioningCapabilities.Reconcile;

    internal static ManagedArchiveProvider ForHost(IToolingRuntime runtime, VerifiedCMakeInstaller? installer,
        string directory, Architecture architecture, IReadOnlyDictionary<string, ArtifactSource>? sources = null)
    {
        ToolchainHost host =
            ManagedComponentCatalog.Host(runtime.Platform, ManagedComponentCatalog.ArchitectureName(architecture));
        IEnumerable<ManagedToolRelease> releases = ManagedComponentCatalog.Components
            .Where(component => component.Host == host && component.Provider == ProviderId.Value)
            .Select(component => component.Release);
        if (ManagedCMakeFormatter.ForHost(runtime.Platform, architecture) is { } formatter)
        {
            releases = releases.Append(formatter);
        }

        return new(runtime, installer, directory, releases, sources: sources);
    }

    internal IEnumerable<ProvisioningCandidate> Catalog => releases.Values.Select(Candidate);

    internal ProvisioningCandidate Candidate(ManagedToolRelease release)
    {
        ManagedComponent? metadata = ManagedComponentCatalog.Find(release);
        ProvisioningTarget? target = ToProvisioningTarget(metadata?.Targets, release.Platform);
        ManagedArchiveLayout? layout = Layout(release);
        return new(new(release.Id), Id, release.Sha256, release.Version, layout?.Host, target,
            layout?.Dependencies ?? (metadata is null
                ? []
                :
                [
                    .. metadata.Requires.Select(requirement =>
                        new ProvisioningRequirement(new(requirement.Id), requirement.Version, Id))
                ]),
            [
                new("store", directory), new("source", release.Source), new("archive-sha256", release.Sha256),
                new("tree-sha256", release.TreeSha256), new("archive-root", release.TarRoot ?? ""),
                .. sourceOverrides.TryGetValue(release.Sha256, out ArtifactSource? source)
                    ? new ProvisioningValue[]
                    {
                        new("acquisition-source", source.Location.AbsoluteUri),
                        new("acquisition-kind", source.Kind.ToString())
                    }
                    : [],
                .. (metadata?.RuntimeRequirements ?? []).Select(requirement =>
                    new ProvisioningValue("runtime-requirement", requirement))
            ],
            ["immutable-content", "release-layout"])
        {
            Origin = layout is null && release.Platform == "linux-x64" ? null : ProvisioningOrigin.Managed,
            CompatibleTargets = metadata is { Targets.Length: > 1 }
                ?
                [
                    .. metadata.Targets.Select(item => new ProvisioningTarget(item.Os, item.Architecture, item.Abi)
                    {
                        Triple = item.Triple
                    })
                ]
                : default
        };
    }

    private static ProvisioningTarget? ToProvisioningTarget(ToolchainTarget[]? targets, string platform) =>
        targets is { Length: 1 }
            ? new(targets[0].Os, targets[0].Architecture, targets[0].Abi)
            {
                Triple = platform == "linux-x64" ? null : targets[0].Triple
            }
            : null;

    public async Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate,
        CancellationToken cancellationToken)
    {
        ManagedToolRelease release = releases[candidate.CandidateId];
        if (candidate.Target is { OperatingSystem: "linux", Architecture: "x64", Abi: "gnu" })
        {
            try
            {
                ManagedLinuxSdk.RequireHostAbi();
            }
            catch (PlatformNotSupportedException error)
            {
                return new(ProvisioningState.Unsupported, Diagnostic: error.Message);
            }
        }

        return await ManagedToolStore.IsInstalledAsync(directory, release, cancellationToken,
            allowLinks: Layout(release)?.AllowLinks,
            maximumExpandedBytes: Layout(release)?.MaximumExpandedBytes)
            ? new(ProvisioningState.AlreadySatisfied, new(candidate.Component, Id,
                ManagedToolStore.Location(directory, release), candidate.Version,
                [new("tree-sha256", release.TreeSha256), new("archive-sha256", release.Sha256)]))
            : new(ProvisioningState.Incomplete);
    }

    public Task<ProvisioningAction?> PlanAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken)
    {
        ManagedToolRelease release = releases[candidate.CandidateId];
        return Task.FromResult<ProvisioningAction?>(new(ProvisioningMechanism.ManagedArchive, "publish", null,
            [], candidate.Inputs, ["publish verified immutable release"], ProvisioningPrivilege.CurrentUser, [],
            ManagedToolStore.Location(directory, release), ProvisioningRecovery.AtomicPublication));
    }

    public async Task<ProvisioningObservation> ApplyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken)
    {
        VerifiedCMakeInstaller verified = installer ??
                                          throw new InvalidOperationException(
                                              "Managed tools require the verified release installer.");
        ManagedToolRelease release = releases[candidate.CandidateId];
        await new ManagedToolStore(verified).InstallAsync(directory, release, runtime, cancellationToken,
            sourceOverrides.GetValueOrDefault(release.Sha256), Layout(release));
        return new(ProvisioningState.Installed);
    }

    public Task<ProvisioningObservation> ReconcileAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken) => ProvisioningExecution.InspectAsync(this, candidate, cancellationToken);

    private ManagedArchiveLayout? Layout(ManagedToolRelease release) => layouts?.GetValueOrDefault(release.Sha256);

    public Task<ImmutableArray<ProvisioningContribution>> BindAsync(ProvisioningCandidate candidate,
        ProvisioningInstance instance, CancellationToken cancellationToken)
    {
        ImmutableArray<ProvisioningContribution>.Builder contributions =
            ImmutableArray.CreateBuilder<ProvisioningContribution>();
        ManagedToolRelease release = releases[candidate.CandidateId];
        if (Layout(release) is { } layout)
        {
            return Task.FromResult(layout.Bind(instance.InstanceId));
        }

        string bin =
            Path.GetDirectoryName(ManagedToolStore.ReleaseExecutable(instance.InstanceId, release, release.Id))!;
        if (candidate.Component.Value != PortableMsvcProvider.Component && Directory.Exists(bin))
        {
            contributions.Add(new(ProvisioningContributionKind.ExecutablePath, candidate.Component.Value, bin));
        }

        if (candidate.Component.Value is "windows-sdk" or "windows-sdk-headers")
        {
            contributions.AddRange(WindowsSdkLayout.Contributions(candidate.Component.Value, instance.InstanceId));
        }
        else if (candidate.Component.Value == PortableMsvcProvider.Component)
        {
            contributions.AddRange(PortableMsvcProvider.Contributions(instance.InstanceId));
        }
        else if (candidate.Component.Value == ManagedAppleSdkProvider.Component)
        {
            contributions.AddRange(ManagedAppleSdkProvider.Contributions(instance.InstanceId));
        }
        else if (candidate.Component.Value == "sysroot")
        {
            contributions.Add(new(ProvisioningContributionKind.SdkRoot, "sysroot", instance.InstanceId));
        }
        else if (candidate.Component.Value == "llvm")
        {
            bool windows = release.Platform == "win-x64";
            contributions.Add(new(ProvisioningContributionKind.Compiler, "c",
                ManagedToolStore.ReleaseExecutable(instance.InstanceId, release, windows ? "clang-cl" : "clang")));
            contributions.Add(new(ProvisioningContributionKind.Compiler, "c++",
                ManagedToolStore.ReleaseExecutable(instance.InstanceId, release, windows ? "clang-cl" : "clang++")));
            if (release.Platform == "linux-x64")
            {
                contributions.Add(new(ProvisioningContributionKind.Linker, "lld", Path.Combine(bin, "ld.lld")));
            }
        }

        return Task.FromResult(contributions.ToImmutable());
    }
}