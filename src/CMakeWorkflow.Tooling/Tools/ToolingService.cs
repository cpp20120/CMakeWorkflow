using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Toolchains;
using System.Runtime.InteropServices;

namespace CMakeWorkflow.Tooling.Tools;

public sealed partial class ToolingService(IToolingRuntime runtime, ICMakeInstaller installer)
{
    private readonly IToolingRuntime runtime = runtime;
    private readonly ICMakeInstaller installer = installer;

    /// <summary>Registers built-in archives and the selected package manager alongside trusted extensions.</summary>
    public ProvisioningEngine CreateProvisioningEngine(IEnumerable<IProvisioningProvider>? providers = null,
        IEnumerable<ProvisioningCandidate>? catalog = null, PackageManagerKind manager = PackageManagerKind.Auto,
        string? resourceDirectory = null) =>
        CreateProvisioningEngine(null, providers, catalog, manager, resourceDirectory);

    /// <summary>Registers reviewed alternate acquisition sources keyed by the original archive SHA-256.</summary>
    public ProvisioningEngine CreateProvisioningEngine(IReadOnlyDictionary<string, ArtifactSource>? sources,
        IEnumerable<IProvisioningProvider>? providers, IEnumerable<ProvisioningCandidate>? catalog,
        PackageManagerKind manager, string? resourceDirectory)
    {
        ProvisioningHost host = new(runtime.Platform, RuntimeInformation.ProcessArchitecture.ToString());
        ManagedArchiveProvider managed = ManagedArchiveProvider.ForHost(runtime, installer as VerifiedCMakeInstaller,
            ManagedToolStore.GetRoot(), ManagedArchitecture, sources);
        List<IProvisioningProvider> registered = [managed, .. providers ?? []];
        List<ProvisioningCandidate> components = [.. managed.Catalog, .. catalog ?? []];
        if (runtime.Platform == ToolPlatform.Windows && ManagedArchitecture == Architecture.X64)
        {
            ManagedArchiveProvider sdk = WindowsSdkProvider.Create(runtime, installer as VerifiedCMakeInstaller,
                ManagedToolStore.GetRoot(), sources);
            registered.Add(sdk);
            components.AddRange(sdk.Catalog);
        }

        PackageManagerKind detected = DetectManager(manager, "");
        if (detected != PackageManagerKind.None)
        {
            SystemPackageProvider packages = new(runtime, detected, "", ProbeAsync);
            registered.Add(packages);
            components.AddRange(packages.Catalog);
        }

        return new(host, registered, components, resourceDirectory);
    }

    public async Task<ToolingPlan> PlanAsync(IReadOnlyList<string> requestedProfiles,
        PackageManagerKind requestedManager, bool allowFallback,
        string? installDirectory, CancellationToken ct, Func<ToolStatus, Task>? onTool = null,
        ToolResolutionPolicy? resolutionPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(requestedProfiles);
        if (resolutionPolicy is { } policy)
        {
            return await PlanManagedAsync(requestedProfiles, requestedManager, installDirectory, policy, onTool, ct);
        }


        string[] profiles = requestedProfiles.Count == 0
            ? ["cmake"]
            :
            [
                .. requestedProfiles.Select(x => ToolCatalog.CanonicalProfileId(x.Trim()))
                    .Distinct(StringComparer.Ordinal)
            ];

        string directory = Path.GetFullPath(installDirectory ?? Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".local", "bin"));
        PackageManagerKind manager = DetectManager(requestedManager, directory);
        SystemPackageProvider packages = new(runtime, manager, directory, ProbeAsync);
        IReadOnlyList<ToolDefinition> definitions = ToolCatalog.ResolveProfiles(profiles, runtime.Platform);
        List<ToolStatus> statuses = new(definitions.Count);
        List<ToolingStep> steps = [];
        bool aptUpdate = false;
        foreach (ToolDefinition tool in definitions)
        {
            ToolStatus status = await ProbeAsync(tool, directory, ct);
            statuses.Add(status);
            if (onTool is not null)
            {
                await onTool(status);
            }

            if (status.Installed)
            {
                continue;
            }

            if (tool.Packages.ContainsKey(manager))
            {
                if (manager == PackageManagerKind.Apt && !aptUpdate)
                {
                    aptUpdate = true;
                    steps.Add(SystemPackageProvider.AptIndexStep with
                    {
                        Arguments = [.. SystemPackageProvider.AptIndexStep.Arguments]
                    });
                }

                steps.Add(packages.PackageStep(tool));
            }

            if (allowFallback && tool.StandaloneCMake && runtime.Platform == ToolPlatform.Linux)
            {
                steps.Add(new(tool.Id, "verified-release", null, [],
                    VerifiedReleaseProvider.Source, "Requires a published SHA-256 asset digest."));
            }

            if (!steps.Any(x => x.Tool == tool.Id))
            {
                steps.Add(new(tool.Id, "manual", null, [], null,
                    tool.ManualHint ?? "No supported installer for this tool on this platform."));
            }
        }

        return new(1, runtime.Platform, profiles, directory, manager,
            statuses.All(x => x.Installed), statuses, steps);
    }

    public async Task<ToolingResult> ExecuteAsync(ToolingPlan plan, CancellationToken ct,
        Func<ToolingExecutionProgress, Task>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.ResolutionPolicy is { } policy)
        {
            return await ExecuteManagedAsync(plan, policy, onProgress, ct);
        }

        plan = plan with
        {
            Profiles = [.. plan.Profiles],
            Tools = [.. plan.Tools],
            Steps = [.. plan.Steps.Select(step => step with { Arguments = [.. step.Arguments] })]
        };
        SystemPackageProvider packages = new(runtime, plan.PackageManager, plan.InstallDirectory, ProbeAsync);
        ValidateSystemPlan(plan, packages);
        using ProvisioningResources lease = await ProvisioningResources.AcquireAsync(
            ProvisioningResources.DefaultDirectory,
            plan.Steps.Any(step => step.Method == "package") ? [ProvisioningResources.SystemPackages] : [], ct);

        Task Progress(string tool, string stage, string? message = null) =>
            onProgress?.Invoke(new(tool, stage, message)) ?? Task.CompletedTask;

        List<string> ready = [];
        List<string> failed = [];
        List<string> diagnostics = [];
        bool? aptUpdated = null;
        foreach (ToolStatus status in plan.Tools)
        {
            ct.ThrowIfCancellationRequested();
            ToolDefinition definition = ToolCatalog.GetTool(status.Id);
            if ((await ProbeAsync(definition, plan.InstallDirectory, ct)).Installed)
            {
                ready.Add(status.Id);
                await Progress(status.Id, "tool_ready");
                continue;
            }

            ToolingStep? packageStep = plan.Steps.FirstOrDefault(x => x.Tool == status.Id && x.Method == "package");
            if (packageStep is not null && aptUpdated != false)
            {
                ProvisioningCandidate candidate = packages.Candidate(definition);
                if (plan.PackageManager == PackageManagerKind.Apt && aptUpdated is null)
                {
                    await Progress(status.Id, "package_index", "Updating package index");
                    ProvisioningAction update = packages.CreateAction(candidate, SystemPackageProvider.AptIndexStep,
                        updateIndex: false);
                    ProvisioningObservation updated;
                    try
                    {
                        updated = await packages.ApplyAsync(candidate, update, ct);
                    }
                    catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                    {
                        updated = new(ProvisioningState.UnknownExternalOutcome, Diagnostic: error.Message);
                    }

                    aptUpdated = updated.State == ProvisioningState.Installed;
                    if (aptUpdated == false)
                    {
                        diagnostics.Add($"{status.Id}: package index update failed: {updated.Diagnostic}");
                    }

                    if (updated.State == ProvisioningState.UnknownExternalOutcome)
                    {
                        failed.AddRange(plan.Tools.Select(tool => tool.Id).Except(ready, StringComparer.Ordinal));
                        break;
                    }
                }

                if (aptUpdated != false)
                {
                    await Progress(status.Id, "package_install", "Installing through " + packageStep.Executable);
                    ProvisioningAction action = packages.CreateAction(candidate, packageStep, updateIndex: false);
                    ProvisioningObservation installed =
                        await ProvisioningExecution.ApplyAsync(packages, candidate, action, ct);
                    ct.ThrowIfCancellationRequested();
                    if (installed.State is ProvisioningState.Installed or ProvisioningState.AlreadySatisfied)
                    {
                        ready.Add(status.Id);
                        await Progress(status.Id, "tool_ready");
                        continue;
                    }

                    diagnostics.Add($"{status.Id}: {installed.Diagnostic ?? installed.State.ToString()}");
                    if (installed.State == ProvisioningState.UnknownExternalOutcome)
                    {
                        failed.AddRange(plan.Tools.Select(tool => tool.Id).Except(ready, StringComparer.Ordinal));
                        break;
                    }
                }
            }

            if (plan.Steps.Any(x => x.Tool == status.Id && x.Method == "verified-release"))
            {
                await Progress(status.Id, "verified_release", "Installing verified CMake release");
                VerifiedReleaseProvider provider = new(installer, plan.InstallDirectory, ProbeAsync);
                ProvisioningCandidate candidate = provider.Candidate(definition);
                ProvisioningAction action = (await provider.PlanAsync(candidate, ct))!;
                ProvisioningObservation installed =
                    await ProvisioningExecution.ApplyAsync(provider, candidate, action, ct);
                ct.ThrowIfCancellationRequested();
                if (installed.State is ProvisioningState.Installed or ProvisioningState.AlreadySatisfied)
                {
                    ready.Add(status.Id);
                    await Progress(status.Id, "tool_ready");
                    continue;
                }

                diagnostics.Add(
                    $"{status.Id}: verified CMake release failed: {installed.Diagnostic ?? installed.State.ToString()}");
                if (installed.State == ProvisioningState.UnknownExternalOutcome)
                {
                    failed.AddRange(plan.Tools.Select(tool => tool.Id).Except(ready, StringComparer.Ordinal));
                    break;
                }
            }

            failed.Add(status.Id);
            await Progress(status.Id, "tool_failed", definition.ManualHint);
            if (definition.ManualHint is { } hint)
            {
                diagnostics.Add($"{status.Id}: {hint}");
            }
        }

        return new(1, failed.Count == 0, [.. ready], [.. failed], [.. diagnostics]);
    }

    private async Task<ToolStatus> ProbeAsync(ToolDefinition tool, string directory, CancellationToken ct)
    {
        ToolStatus? outdated = null;
        // Windows desktop C++ uses the MSVC ABI toolchains. Never let a stray
        // MSYS2/MinGW c++.exe or g++.exe in PATH satisfy the default doctor probe.
        // GNU remains a normal default on Linux; an explicitly requested MinGW
        // workflow is a separate toolchain choice, not a fallback in doctor.
        string[] commands = tool.Id == "cxx" && runtime.Platform == ToolPlatform.Windows
            ? ["cl", "clang-cl", "clang++"]
            : tool.Commands;
        foreach (string? command in commands)
        {
            string? resolved = runtime.Resolve(command, directory);
            if (resolved is null)
            {
                continue;
            }

            string[] args = command == "cl" ? ["/?"] : tool.ProbeArguments;
            try
            {
                ToolCommandResult result = await runtime.RunAsync(resolved, args, TimeSpan.FromSeconds(15), ct);
                if (result.ExitCode != 0 && command != "cl")
                {
                    outdated = new(tool.Id, tool.DisplayName, false, resolved, null, tool.MinimumVersion?.ToString(),
                        $"Version probe exited with code {result.ExitCode}.");
                    continue;
                }

                Version? version = ExtractVersion(result.Output + "\n" + result.Error);
                if (tool.MinimumVersion is null || (version is not null && version >= tool.MinimumVersion))
                {
                    string? diagnostic = null;
                    if (tool.Id == "perf" && runtime is SystemToolingRuntime
                                          && runtime.Platform == ToolPlatform.Linux)
                    {
                        string paranoid;
                        try
                        {
                            paranoid = (await File.ReadAllTextAsync("/proc/sys/kernel/perf_event_paranoid", ct)).Trim();
                        }
                        catch (IOException)
                        {
                            paranoid = "unavailable";
                        }
                        catch (UnauthorizedAccessException)
                        {
                            paranoid = "unavailable";
                        }

                        diagnostic = $"perf executable available; perf_event_paranoid={paranoid}. " +
                                     "PMU counters, sampling, user-space DWARF call chains and scheduler tracepoints " +
                                     "remain independently unverified. Run an explicit bounded profile capture; " +
                                     "scheduler mode may require additional tracepoint permissions.";
                    }

                    return new(tool.Id, tool.DisplayName, true, resolved, version?.ToString(),
                        tool.MinimumVersion?.ToString(), diagnostic);
                }

                outdated = new(tool.Id, tool.DisplayName, false, resolved, version?.ToString(),
                    tool.MinimumVersion.ToString(), version is null
                        ? "Version could not be determined."
                        : $"Requires >= {tool.MinimumVersion}.");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                outdated = new(tool.Id, tool.DisplayName, false, resolved, null,
                    tool.MinimumVersion?.ToString(), error.Message);
            }
        }

        // A Visual Studio install does not imply cl.exe works in this process's
        // uninitialized PATH/INCLUDE/LIB. Report its presence without lying
        // about readiness or implicitly mutating the Host environment.
        if (outdated is null && tool.Id == "cxx" && runtime.Platform == ToolPlatform.Windows
            && runtime is SystemToolingRuntime)
        {
            ToolchainInventory inventory = await WindowsToolchains.DiscoverAsync(ct);
            ToolchainCandidate? msvc = inventory.Candidates.FirstOrDefault(x => x.Role == "compiler"
                && x.Flavor == "msvc" &&
                x.EnvironmentProfileId is not null);
            if (msvc is not null)
            {
                return new(tool.Id, tool.DisplayName, false, msvc.Path, msvc.Version,
                    tool.MinimumVersion?.ToString(),
                    "MSVC is installed but its Developer Command Prompt is not active. " +
                    "Use toolchains/resolve and toolchains/inspectEnvironment; execution environment binding is required.");
            }
        }

        return outdated ?? new(tool.Id, tool.DisplayName, false, null, null,
            tool.MinimumVersion?.ToString(), "Command not found.");
    }

    public static Version? ExtractVersion(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsAsciiDigit(text[i]))
            {
                continue;
            }

            int end = i;
            int dots = 0;
            while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.'))
            {
                if (text[end] == '.')
                {
                    dots++;
                }

                end++;
            }

            if (dots > 0 && Version.TryParse(text[i..end].TrimEnd('.'), out Version? version))
            {
                return version;
            }

            i = end;
        }

        return null;
    }

    private PackageManagerKind DetectManager(PackageManagerKind requested, string directory)
    {
        if (requested == PackageManagerKind.Auto)
        {
            return DetectAutoManager(directory);
        }

        if (requested != PackageManagerKind.None)
        {
            string? command = ManagerCommand(requested);
            return command is null || runtime.Resolve(command, directory) is null
                ? throw new ArgumentException($"Package manager {requested} is not available on this host.")
                : (requested == PackageManagerKind.Brew && runtime.Platform != ToolPlatform.MacOS)
                  || (requested == PackageManagerKind.Winget && runtime.Platform != ToolPlatform.Windows)
                  || (requested is PackageManagerKind.Apt or PackageManagerKind.Pacman or PackageManagerKind.Dnf
                      && runtime.Platform != ToolPlatform.Linux)
                    ? throw new ArgumentException(
                        $"Package manager {requested} is not supported on {runtime.Platform}.")
                    : requested;
        }

        return PackageManagerKind.None;
    }

    public PackageManagerKind DetectAutoManager(string directory)
    {
        PackageManagerKind[] candidates = runtime.Platform switch
        {
            ToolPlatform.Linux => [PackageManagerKind.Apt, PackageManagerKind.Pacman, PackageManagerKind.Dnf],
            ToolPlatform.MacOS => [PackageManagerKind.Brew],
            ToolPlatform.Windows => [PackageManagerKind.Winget],
            _ => [PackageManagerKind.Winget]
        };
        foreach (PackageManagerKind candidate in candidates)
        {
            if (runtime.Resolve(ManagerCommand(candidate)!, directory) is not null)
            {
                return candidate;
            }
        }

        return PackageManagerKind.None;
    }

    public static (string Executable, string[] Arguments) InstallCommand(PackageManagerKind manager,
        string[] packages)
    {
        ArgumentNullException.ThrowIfNull(packages);
        return manager switch
        {
            PackageManagerKind.Apt => ("apt-get", ["install", "-y", .. packages]),
            PackageManagerKind.Pacman => ("pacman", ["-S", "--needed", "--noconfirm", .. packages]),
            PackageManagerKind.Dnf => ("dnf", ["install", "-y", .. packages]),
            PackageManagerKind.Brew => ("brew", ["install", .. packages]),
            PackageManagerKind.Winget => ("winget", [
                "install", "--id", packages[0], "--exact",
                "--accept-package-agreements", "--accept-source-agreements"
            ]),
            PackageManagerKind.Auto => throw new ArgumentException("No package manager selected."),
            PackageManagerKind.None => throw new ArgumentException("No package manager selected."),
            _ => throw new ArgumentException("No package manager selected.")
        };
    }

    private void ValidateSystemPlan(ToolingPlan plan, SystemPackageProvider packages)
    {
        if (plan.SchemaVersion != 1 || plan.Platform != runtime.Platform ||
            !Path.IsPathFullyQualified(plan.InstallDirectory) ||
            plan.PackageManager == PackageManagerKind.Auto ||
            DetectManager(plan.PackageManager, plan.InstallDirectory) != plan.PackageManager)
        {
            throw new InvalidDataException(
                "Tooling plan platform, schema, directory, or package manager is incompatible.");
        }

        Dictionary<string, ToolDefinition> tools = ToolCatalog.ResolveProfiles(plan.Profiles, runtime.Platform)
            .ToDictionary(tool => tool.Id, StringComparer.Ordinal);
        if (!plan.Tools.Select(tool => tool.Id).SequenceEqual(tools.Keys, StringComparer.Ordinal))
        {
            throw new InvalidDataException("Tooling plan contains inconsistent profile members.");
        }

        HashSet<(string Tool, string Method)> actions = [];
        foreach (ToolingStep step in plan.Steps)
        {
            if (step.Release is not null || !actions.Add((step.Tool, step.Method)))
            {
                throw new InvalidDataException("Tooling plan contains an unexpected or duplicate installation action.");
            }

            bool approved = step.Method == "package-index"
                ? plan.PackageManager == PackageManagerKind.Apt && Matches(step, SystemPackageProvider.AptIndexStep)
                : tools.TryGetValue(step.Tool, out ToolDefinition? tool) && step.Method switch
                {
                    "package" => tool.Packages.ContainsKey(plan.PackageManager) &&
                                 Matches(step, packages.PackageStep(tool)),
                    "verified-release" => tool.StandaloneCMake && runtime.Platform == ToolPlatform.Linux &&
                                          step.Executable is null && step.Arguments.Length == 0 &&
                                          string.Equals(step.Source, VerifiedReleaseProvider.Source,
                                              StringComparison.Ordinal),
                    "manual" => step.Executable is null && step.Arguments.Length == 0,
                    _ => false
                };
            if (!approved)
            {
                throw new InvalidDataException($"Unsupported installation action '{step.Method}' for '{step.Tool}'.");
            }
        }

        if (plan.PackageManager == PackageManagerKind.Apt && plan.Steps.Any(step => step.Method == "package") &&
            !actions.Contains(("*", "package-index")))
        {
            throw new InvalidDataException("The required package index refresh was not included in the approved plan.");
        }

        static bool Matches(ToolingStep approved, ToolingStep expected) =>
            string.Equals(approved.Tool, expected.Tool, StringComparison.Ordinal) &&
            string.Equals(approved.Executable, expected.Executable, StringComparison.Ordinal) &&
            approved.Arguments.SequenceEqual(expected.Arguments, StringComparer.Ordinal);
    }

    private static string? ManagerCommand(PackageManagerKind manager) => manager switch
    {
        PackageManagerKind.Apt => "apt-get",
        PackageManagerKind.Pacman => "pacman",
        PackageManagerKind.Dnf => "dnf",
        PackageManagerKind.Brew => "brew",
        PackageManagerKind.Winget => "winget",
        PackageManagerKind.Auto => null,
        PackageManagerKind.None => null,
        _ => null
    };
}