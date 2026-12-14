using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal sealed class AppleCommandLineToolsProvider(
    IToolingRuntime runtime,
    ProvisioningHost host,
    ProvisioningTarget target,
    string? updateLabel,
    string installRoot = AppleToolchainProvider.CommandLineTools) : IProvisioningProvider
{
    private const string XcodeSelect = "/usr/bin/xcode-select";
    public ProvisioningProviderId Id { get; } = new("apple-clt");

    public ProvisioningCapabilities Capabilities =>
        ProvisioningCapabilities.Install | ProvisioningCapabilities.Reconcile;

    internal ProvisioningCandidate Candidate => new(new("apple-command-line-tools"), Id, "apple-command-line-tools",
        "apple-distribution", host, target, [], updateLabel is null ? [] : [new("softwareupdate-label", updateLabel)],
        ["apple-sdk-layout"], VersionIsExact: false)
    {
        Origin = ProvisioningOrigin.System
    };

    public async Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate,
        CancellationToken cancellationToken)
    {
        ToolCommandResult package = await runtime.RunAsync("/usr/sbin/pkgutil",
            ["--pkg-info", "com.apple.pkg.CLTools_Executables"], TimeSpan.FromSeconds(10), cancellationToken);
        string? version =
            package.Output.Split('\n')
                .FirstOrDefault(line => line.StartsWith("version: ", StringComparison.Ordinal))?[9..].Trim();
        return package.ExitCode == 0 && !string.IsNullOrEmpty(version) &&
               File.Exists(Path.Combine(installRoot, "usr", "bin", "clang")) &&
               Directory.Exists(Path.Combine(installRoot, "SDKs")) &&
               Directory.EnumerateDirectories(Path.Combine(installRoot, "SDKs"), "MacOSX*.sdk")
                   .Any(AppleToolchainProvider.HasSdkLayout)
            ? new(ProvisioningState.AlreadySatisfied,
                new(candidate.Component, Id, installRoot, version, [new("receipt", version)]))
            : new(ProvisioningState.Incomplete, Diagnostic: "Apple Command Line Tools need installation or repair.");
    }

    public Task<ProvisioningAction?> PlanAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken) =>
        Task.FromResult<ProvisioningAction?>(updateLabel is null
            ? new(ProvisioningMechanism.SystemInstaller, "request-apple-clt", XcodeSelect, ["--install"],
                candidate.Inputs,
                ["Request the Apple Command Line Tools installer UI"], ProvisioningPrivilege.InstallerManaged,
                ["apple-software-install"], installRoot, ProvisioningRecovery.InspectOnly)
            : new(ProvisioningMechanism.SystemInstaller, "install-apple-clt", "/usr/sbin/softwareupdate",
                ["--install", updateLabel], candidate.Inputs, ["Install the selected Apple Command Line Tools update"],
                ProvisioningPrivilege.Administrator, ["apple-software-install"], installRoot,
                ProvisioningRecovery.InspectOnly));

    public async Task<ProvisioningObservation> ApplyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken)
    {
        if (updateLabel is not null && !runtime.IsAdministrator)
        {
            return new(ProvisioningState.RequiresElevation,
                Diagnostic: "The selected Apple update requires administrator privileges.");
        }

        ToolCommandResult result = await runtime.RunAsync(action.Executable!, action.Arguments,
            updateLabel is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(45), cancellationToken);
        return updateLabel is not null && result.ExitCode == 0
            ? new(ProvisioningState.Installed)
            : new(ProvisioningState.RequiresUserAction, Diagnostic:
                $"Complete Apple’s installer or authorization steps, then reconcile. {action.Executable} exited {result.ExitCode}. {result.Error.Trim()}",
                NativeExitCode: result.ExitCode);
    }

    public async Task<ProvisioningObservation> ReconcileAsync(ProvisioningCandidate candidate,
        ProvisioningAction action,
        CancellationToken cancellationToken)
    {
        ProvisioningObservation observation = await InspectAsync(candidate, cancellationToken);
        return observation.Instance is not null
            ? observation
            : new(ProvisioningState.UnknownExternalOutcome,
                Diagnostic: "The approved Apple installer has no verified CLT receipt and SDK layout yet.");
    }
}