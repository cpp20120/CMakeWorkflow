using System.Security.Cryptography;
using CMakeWorkflow.Tooling.VisualStudio;

namespace CMakeWorkflow.Tooling.Provisioning;

internal sealed class VisualStudioProvisioningProvider(
    IVisualStudioSetupBackend backend,
    Func<CancellationToken, Task<VisualStudioSetupPlan>> plan) : IProvisioningProvider
{
    public ProvisioningProviderId Id => new("visual-studio-installer");

    public ProvisioningCapabilities Capabilities =>
        ProvisioningCapabilities.Install | ProvisioningCapabilities.Reconcile;

    internal ProvisioningCandidate Candidate(VisualStudioSetupRequest request, ProvisioningHost host) =>
        new(new("visual-studio"), Id, "requested-instance", "selected-instance", host, null, [],
            [
                new("instance", request.InstanceId ?? ""), new("bootstrapper", request.BootstrapperPath ?? ""),
                new("install-path", request.InstallPath ?? ""),
                new("edition", request.BuildTools ? "build-tools" : "ide"),
                .. request.Profiles.Select(profile => new ProvisioningValue("profile", profile))
            ],
            ["approved Visual Studio instance and component inventory"], VersionIsExact: false);

    public async Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate,
        CancellationToken cancellationToken)
    {
        VisualStudioSetupPlan current = await plan(cancellationToken);
        return current.Ready
            ? new(ProvisioningState.AlreadySatisfied, new(candidate.Component, Id, Identify(current.InstallPath),
                "selected-instance", [
                    new("instance", current.InstanceId!), new("install-path", current.InstallPath),
                    .. current.Components.Select(component => new ProvisioningValue("component", component))
                ]))
            : new(current.InstallerPath.Length == 0 ? ProvisioningState.Unsupported : ProvisioningState.Incomplete,
                Diagnostic: current.Diagnostic);
    }

    public async Task<ProvisioningAction?> PlanAsync(ProvisioningCandidate candidate,
        CancellationToken cancellationToken)
    {
        VisualStudioSetupPlan current = await plan(cancellationToken);
        if (current.Ready || current.InstallerPath.Length == 0)
        {
            return null;
        }

        ProvisioningAction action = CreateAction(current);
        if (backend is SystemVisualStudioSetupBackend)
        {
            string digest = await InstallerHashAsync(current.InstallerPath, cancellationToken);
            action = action with { Inputs = action.Inputs.Add(new("installer-sha256", digest)) };
        }

        return action;
    }

    internal static ProvisioningAction CreateAction(VisualStudioSetupPlan plan) =>
        new(ProvisioningMechanism.SystemInstaller, plan.Mode, plan.InstallerPath, [.. plan.Arguments],
            [
                new("snapshot", plan.ApprovalSha256), new("instance", plan.InstanceId ?? ""),
                new("install-path", plan.InstallPath),
                .. plan.Components.Select(component => new ProvisioningValue("component", component))
            ],
            [.. plan.MissingComponents], ProvisioningPrivilege.InstallerManaged,
            [ProvisioningResources.VisualStudioInstaller],
            Identify(plan.InstallPath), ProvisioningRecovery.InspectOnly);

    private Task<int> RunInstallerAsync(ProvisioningAction action, CancellationToken cancellationToken)
    {
        ProvisioningExecution.ValidateAction(action);
        return backend.RunInstallerAsync(action.Executable!, action.Arguments, cancellationToken);
    }

    public async Task<ProvisioningObservation> ApplyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken)
    {
        ProvisioningValue? fingerprint = action.Inputs.SingleOrDefault(value => value.Name == "installer-sha256");
        if (fingerprint is not null &&
            !string.Equals(await InstallerHashAsync(action.Executable!, cancellationToken), fingerprint.Value,
                StringComparison.Ordinal))
        {
            return new(ProvisioningState.RequiresUserAction,
                Diagnostic: "The Visual Studio Installer changed after review.");
        }

        int exitCode = await RunInstallerAsync(action, cancellationToken);
        // 3010 / 1641 are Windows restart status codes. Inspect again after restart.
        ProvisioningState state = exitCode switch
        {
            0 => ProvisioningState.Installed,
            3010 or 1641 => ProvisioningState.RequiresRestart,
            _ => ProvisioningState.Failed
        };
        return new(state, Diagnostic: exitCode == 0 ? null : $"Visual Studio Installer returned {exitCode}.",
            NativeExitCode: exitCode);
    }

    public Task<ProvisioningObservation> VerifyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken) => ReconcileAsync(candidate, action, cancellationToken);

    public async Task<ProvisioningObservation> ReconcileAsync(ProvisioningCandidate candidate,
        ProvisioningAction action,
        CancellationToken cancellationToken)
    {
        // Inspect the approved target and requirements; the original request may
        // now select a different default instance or workload.
        string installPath = action.Inputs.Single(value => value.Name == "install-path").Value;
        string originalInstance = action.Inputs.Single(value => value.Name == "instance").Value;
        IReadOnlyList<Toolchains.VisualStudioInstance> installed = await backend.DiscoverAsync(cancellationToken);
        Toolchains.VisualStudioInstance? instance = installed.SingleOrDefault(item =>
            string.Equals(Identify(item.InstallationPath), Identify(installPath), StringComparison.Ordinal) &&
            (originalInstance.Length == 0 || item.Id.Equals(originalInstance, StringComparison.OrdinalIgnoreCase)));
        if (instance is null)
        {
            return new(ProvisioningState.UnknownExternalOutcome,
                Diagnostic: "The approved Visual Studio instance was not found.");
        }

        foreach (string component in action.Inputs.Where(value => value.Name == "component")
                     .Select(value => value.Value))
        {
            if (!await backend.HasComponentAsync(instance.Id, component, cancellationToken))
            {
                return new(ProvisioningState.Incomplete, Diagnostic: $"Approved component '{component}' is missing.");
            }
        }

        return new(ProvisioningState.AlreadySatisfied, new(candidate.Component, Id, Identify(installPath),
            instance.Version,
            [new("instance", instance.Id), new("install-path", installPath)]));
    }

    private static string Identify(string path) => Path.GetFullPath(path).ToUpperInvariant();

    private static async Task<string> InstallerHashAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
    }
}