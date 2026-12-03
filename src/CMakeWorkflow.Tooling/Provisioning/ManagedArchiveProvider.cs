using System.Collections.Immutable;
using System.Runtime.InteropServices;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal sealed class ManagedArchiveProvider(IToolingRuntime runtime, VerifiedCMakeInstaller? installer,
    string directory, IEnumerable<ManagedToolRelease> releases) : IProvisioningProvider
{
    internal static readonly ProvisioningProviderId ProviderId = new("managed-release");

    private readonly Dictionary<string, ManagedToolRelease> releases =
        releases.Distinct().ToDictionary(release => release.Sha256, StringComparer.Ordinal);

    public ProvisioningProviderId Id => ProviderId;
    public ProvisioningCapabilities Capabilities =>
        ProvisioningCapabilities.Install | ProvisioningCapabilities.Bind | ProvisioningCapabilities.Reconcile;

    internal static ManagedArchiveProvider ForHost(IToolingRuntime runtime, VerifiedCMakeInstaller? installer,
        string directory, Architecture architecture)
    {
        IEnumerable<ManagedToolRelease> releases = ManagedToolStore.Supports(runtime.Platform, architecture)
            ? ManagedComponentCatalog.Components.Select(component => component.Release)
            : [];
        if (ManagedCMakeFormatter.ForHost(runtime.Platform, architecture) is { } formatter)
        {
            releases = releases.Append(formatter);
        }

        return new(runtime, installer, directory, releases);
    }

    internal IEnumerable<ProvisioningCandidate> Catalog => releases.Values.Select(Candidate);

    internal ProvisioningCandidate Candidate(ManagedToolRelease release)
    {
        ManagedComponent? metadata = ManagedComponentCatalog.Find(release.Id, release.Version);
        ToolchainTarget? target = metadata?.Targets.SingleOrDefault();
        return new(new(release.Id), Id, release.Sha256, release.Version,
            null, target is null ? null : new(target.Os, target.Architecture, target.Abi),
            metadata is null ? [] : [.. metadata.Requires.Select(requirement =>
                new ProvisioningRequirement(new(requirement.Id), requirement.Version, ProviderId))],
            [new("store", directory), new("source", release.Source), new("archive-sha256", release.Sha256),
                new("tree-sha256", release.TreeSha256), new("archive-root", release.TarRoot ?? ""),
                .. (metadata?.RuntimeRequirements ?? []).Select(requirement => new ProvisioningValue("runtime-requirement", requirement))],
            ["immutable-content", "release-layout"]);
    }

    public async Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken)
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

        return await ManagedToolStore.IsInstalledAsync(directory, release, cancellationToken)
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
            throw new InvalidOperationException("Managed tools require the verified release installer.");
        await new ManagedToolStore(verified).InstallAsync(directory, releases[candidate.CandidateId], runtime, cancellationToken);
        return new(ProvisioningState.Installed);
    }

    public Task<ProvisioningObservation> ReconcileAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken) => ProvisioningExecution.InspectAsync(this, candidate, cancellationToken);

    public Task<ImmutableArray<ProvisioningContribution>> BindAsync(ProvisioningCandidate candidate,
        ProvisioningInstance instance, CancellationToken cancellationToken)
    {
        ImmutableArray<ProvisioningContribution>.Builder contributions = ImmutableArray.CreateBuilder<ProvisioningContribution>();
        string bin = Path.Combine(instance.InstanceId, "bin");
        if (Directory.Exists(bin))
        {
            contributions.Add(new(ProvisioningContributionKind.ExecutablePath, candidate.Component.Value, bin));
        }

        if (candidate.Component.Value == "sysroot")
        {
            contributions.Add(new(ProvisioningContributionKind.SdkRoot, "sysroot", instance.InstanceId));
        }
        else if (candidate.Component.Value == "llvm")
        {
            contributions.Add(new(ProvisioningContributionKind.Compiler, "c", Path.Combine(bin, "clang")));
            contributions.Add(new(ProvisioningContributionKind.Compiler, "c++", Path.Combine(bin, "clang++")));
            contributions.Add(new(ProvisioningContributionKind.Linker, "lld", Path.Combine(bin, "ld.lld")));
        }

        return Task.FromResult(contributions.ToImmutable());
    }
}
