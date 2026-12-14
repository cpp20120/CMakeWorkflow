using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

// Compatibility adapter for the legacy, opt-in CMake release channel.
internal sealed class VerifiedReleaseProvider(
    ICMakeInstaller installer,
    string directory,
    Func<ToolDefinition, string, CancellationToken, Task<ToolStatus>> probe) : IProvisioningProvider
{
    internal const string Source = "https://github.com/Kitware/CMake/releases";
    public ProvisioningProviderId Id => new("verified-release");
    public ProvisioningCapabilities Capabilities => ProvisioningCapabilities.Install;

    internal ProvisioningCandidate Candidate(ToolDefinition tool) =>
        new(new(tool.Id), Id, tool.Id, "verified-channel", null, null, [],
            [new("location", directory), new("source", Source)], ["compatible executable probe"],
            VersionIsExact: false);

    public async Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate,
        CancellationToken cancellationToken)
    {
        ToolStatus status = await probe(ToolCatalog.GetTool(candidate.Component.Value), directory, cancellationToken);
        return status.Installed
            ? new(ProvisioningState.AlreadySatisfied, new(candidate.Component, Id, candidate.Component.Value,
                status.Version ?? "unknown", [new("executable", status.Command!)]))
            : new(ProvisioningState.Incomplete, Diagnostic: status.Diagnostic);
    }

    public Task<ProvisioningAction?> PlanAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken) =>
        Task.FromResult<ProvisioningAction?>(new(ProvisioningMechanism.ManagedArchive, "install-channel-release", null,
            [], candidate.Inputs, ["publish verified release and update executable shims"],
            ProvisioningPrivilege.CurrentUser,
            [], candidate.Component.Value, ProvisioningRecovery.InspectOnly));

    public async Task<ProvisioningObservation> ApplyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken)
    {
        await installer.InstallAsync(directory, cancellationToken);
        return new(ProvisioningState.Installed);
    }
}