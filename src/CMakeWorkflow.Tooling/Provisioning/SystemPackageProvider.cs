using System.Collections.Immutable;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal sealed class SystemPackageProvider(
    IToolingRuntime runtime,
    PackageManagerKind manager,
    string directory,
    Func<ToolDefinition, string, CancellationToken, Task<ToolStatus>> probe) : IProvisioningProvider
{
    internal static ToolingStep AptIndexStep { get; } = new("*", "package-index", "apt-get", ["update"], null, null);

    public ProvisioningProviderId Id { get; } = new(manager switch
    {
        PackageManagerKind.Apt => "apt",
        PackageManagerKind.Dnf => "dnf",
        PackageManagerKind.Pacman => "pacman",
        PackageManagerKind.Brew => "homebrew",
        PackageManagerKind.Winget => "winget",
        PackageManagerKind.Auto or PackageManagerKind.None => "no-package-manager",
        _ => "no-package-manager"
    });

    public ProvisioningCapabilities Capabilities =>
        ProvisioningCapabilities.Install | ProvisioningCapabilities.Bind | ProvisioningCapabilities.Reconcile;

    internal IEnumerable<ProvisioningCandidate> Catalog => ToolCatalog.Definitions
        .Where(tool => tool.Packages.ContainsKey(manager)).Select(Candidate);

    internal ProvisioningCandidate Candidate(ToolDefinition tool) =>
        new(new(tool.Id), Id, tool.Id, "distribution", null, null, [],
            [
                new("location", directory), new("minimum-version", tool.MinimumVersion?.ToString() ?? ""),
                .. tool.Packages[manager].Select(package => new ProvisioningValue("package", package))
            ],
            ["compatible executable probe"], VersionIsExact: false);

    internal ToolingStep PackageStep(ToolDefinition tool)
    {
        (string command, string[] arguments) = ToolingService.InstallCommand(manager, tool.Packages[manager]);
        return new(tool.Id, "package", command, arguments, null, null);
    }

    public async Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate,
        CancellationToken cancellationToken)
    {
        ToolStatus status = await probe(ToolCatalog.GetTool(candidate.Component.Value), directory, cancellationToken);
        return status.Installed
            ? new(ProvisioningState.AlreadySatisfied, new(candidate.Component, Id, InstanceId(candidate),
                status.Version ?? "unknown", [new("executable", status.Command!)]))
            : new(ProvisioningState.Incomplete, Diagnostic: status.Diagnostic);
    }

    public Task<ProvisioningAction?> PlanAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken)
    {
        ToolingStep step = PackageStep(ToolCatalog.GetTool(candidate.Component.Value));
        return Task.FromResult<ProvisioningAction?>(CreateAction(candidate, step,
            updateIndex: manager == PackageManagerKind.Apt));
    }

    internal ProvisioningAction CreateAction(ProvisioningCandidate candidate, ToolingStep step, bool updateIndex)
    {
        ProvisioningInvocation invocation = Invocation(step);
        return new(ProvisioningMechanism.PackageManager, step.Method, invocation.Executable, invocation.Arguments,
            candidate.Inputs,
            updateIndex
                ? ["refresh package index", "install packages"]
                : [step.Method == "package-index" ? "refresh package index" : "install packages"],
            runtime.Platform == ToolPlatform.Linux
                ? ProvisioningPrivilege.Administrator
                : ProvisioningPrivilege.InstallerManaged,
            [ProvisioningResources.SystemPackages], InstanceId(candidate), ProvisioningRecovery.InspectOnly,
            updateIndex ? Invocation(AptIndexStep) : null);
    }

    private ProvisioningInvocation Invocation(ToolingStep step)
    {
        string command = runtime.Resolve(step.Executable!, "") ??
                         throw new InvalidOperationException($"Package manager '{step.Executable}' is unavailable.");
        return runtime.Platform == ToolPlatform.Linux && !runtime.IsAdministrator
            ? new(runtime.Resolve("sudo", "") ?? "", ["-n", command, .. step.Arguments])
            : new(command, [.. step.Arguments]);
    }

    public async Task<ProvisioningObservation> ApplyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(action.Executable) || action.Preparation?.Executable.Length == 0)
        {
            return new(ProvisioningState.RequiresElevation, Diagnostic: "sudo is required for package installation.");
        }

        if (action.Preparation is { } preparation)
        {
            ProvisioningObservation updated = await RunAsync(preparation, cancellationToken);
            if (updated.State != ProvisioningState.Installed)
            {
                return updated;
            }
        }

        return await RunAsync(new(action.Executable, action.Arguments), cancellationToken);
    }

    private async Task<ProvisioningObservation> RunAsync(ProvisioningInvocation invocation,
        CancellationToken cancellationToken)
    {
        ToolCommandResult result = await runtime.RunAsync(invocation.Executable, invocation.Arguments,
            TimeSpan.FromMinutes(15), cancellationToken);
        if (result.ExitCode == 0)
        {
            return new(ProvisioningState.Installed, NativeExitCode: result.ExitCode);
        }

        string diagnostic = $"Package command exited {result.ExitCode}: {result.Error.Trim()}";
        if (runtime.Platform == ToolPlatform.Linux && invocation.Arguments is ["-n", _, ..])
        {
            diagnostic +=
                "\nInstallation uses sudo -n and cannot prompt for a password. If authorization is required, install the reviewed packages in a terminal, then run Doctor again.";
        }

        return new(ProvisioningState.Failed, Diagnostic: diagnostic, NativeExitCode: result.ExitCode);
    }

    public async Task<ProvisioningObservation> ReconcileAsync(ProvisioningCandidate candidate,
        ProvisioningAction action, CancellationToken cancellationToken)
    {
        ProvisioningObservation observed = await ProvisioningExecution.InspectAsync(this, candidate, cancellationToken);
        return observed.State == ProvisioningState.Incomplete
            ? new(ProvisioningState.UnknownExternalOutcome, Diagnostic: observed.Diagnostic)
            : observed;
    }

    public Task<ImmutableArray<ProvisioningContribution>> BindAsync(ProvisioningCandidate candidate,
        ProvisioningInstance instance, CancellationToken cancellationToken)
    {
        string? path = Path.GetDirectoryName(instance.Evidence.Single(value => value.Name == "executable").Value);
        return Task.FromResult<ImmutableArray<ProvisioningContribution>>(string.IsNullOrEmpty(path)
            ? []
            : [new(ProvisioningContributionKind.ExecutablePath, candidate.Component.Value, path)]);
    }

    private static string InstanceId(ProvisioningCandidate candidate) => "system:" + candidate.Component.Value;
}