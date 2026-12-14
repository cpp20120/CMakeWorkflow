using System.Collections.Immutable;

namespace CMakeWorkflow.Tooling.Provisioning;

internal sealed record NativeInstallation(
    ProvisioningCandidate Candidate,
    ImmutableArray<ProvisioningContribution> Contributions,
    ImmutableArray<ProvisioningValue> Evidence,
    ProvisioningObservation? Blocker = null);

internal sealed class NativeInstalledProvider(ProvisioningProviderId id, IEnumerable<NativeInstallation> installed)
    : IProvisioningProvider
{
    private readonly Dictionary<string, NativeInstallation> installed =
        installed.ToDictionary(item => item.Candidate.CandidateId, StringComparer.Ordinal);

    public ProvisioningProviderId Id => id;
    public ProvisioningCapabilities Capabilities => ProvisioningCapabilities.Bind;
    internal IEnumerable<ProvisioningCandidate> Catalog => installed.Values.Select(item => item.Candidate);

    public Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NativeInstallation item = installed[candidate.CandidateId];
        return Task.FromResult(item.Blocker ?? new ProvisioningObservation(ProvisioningState.AlreadySatisfied,
            new(candidate.Component, Id, candidate.CandidateId, candidate.Version, item.Evidence)));
    }

    public Task<ImmutableArray<ProvisioningContribution>> BindAsync(ProvisioningCandidate candidate,
        ProvisioningInstance instance, CancellationToken cancellationToken) =>
        Task.FromResult(installed[candidate.CandidateId].Contributions);

    internal static NativeInstallation Create(string component, ProvisioningProviderId provider,
        string identity, string version, ProvisioningHost host, ProvisioningTarget target,
        ImmutableArray<ProvisioningRequirement> dependencies, ImmutableArray<ProvisioningContribution> contributions,
        ImmutableArray<ProvisioningValue> evidence, int priority = 0) =>
        new(new(new(component), provider, identity, version, host, target, dependencies, evidence,
            ["installed-layout"], priority)
        {
            Origin = ProvisioningOrigin.System
        }, contributions, evidence);
}