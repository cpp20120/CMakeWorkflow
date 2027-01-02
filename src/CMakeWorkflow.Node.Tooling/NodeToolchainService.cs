using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Node.Tooling;

/// <summary>Resolves, provisions and verifies exact managed Node.js toolchains.</summary>
public sealed class NodeToolchainService
{
    private static readonly ProvisioningProviderId Provider = new("node-managed-archive");
    private readonly string store;
    private readonly SystemToolingRuntime runtime = new();
    private readonly VerifiedCMakeInstaller installer;
    private readonly ProvisioningHost host;
    private readonly ImmutableArray<NodeRuntimeDistribution> catalog;
    private readonly Func<NodeRuntimeDistribution, ImmutableArray<NodeManagerDistribution>> managerCatalog;
    private readonly IReadOnlyDictionary<string, ArtifactSource>? sources;
    private readonly Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<ToolCommandResult>> execute;

    public NodeToolchainService(string? managedToolStore = null) : this(managedToolStore, new VerifiedCMakeInstaller())
    {
    }

    public NodeToolchainService(string? managedToolStore, VerifiedCMakeInstaller installer) : this(
        managedToolStore ?? ManagedToolStore.GetRoot(), NodeReleaseCatalog.Runtimes, NodeReleaseCatalog.Managers,
        installer, null)
    {
        ArgumentNullException.ThrowIfNull(installer);
    }

    internal NodeToolchainService(string managedToolStore, ImmutableArray<NodeRuntimeDistribution> runtimes,
        Func<NodeRuntimeDistribution, ImmutableArray<NodeManagerDistribution>> managers,
        VerifiedCMakeInstaller installer,
        IReadOnlyDictionary<string, ArtifactSource>? sources,
        Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<ToolCommandResult>>? execute = null)
    {
        store = ProvisioningResources.NormalizeDirectory(managedToolStore);
        ManagedToolStore.CheckDirectoryPath(store);
        host = new(runtime.Platform, ManagedComponentCatalog.ArchitectureName(RuntimeInformation.ProcessArchitecture));
        catalog = runtimes;
        managerCatalog = managers;
        this.installer = installer;
        this.sources = sources;
        this.execute = execute ?? SystemToolingRuntime.RunAsync;
    }

    public async Task<NodeToolchainResolution> ResolveAsync(NodeToolchainRequirements requirements,
        string? existingLockSha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        cancellationToken.ThrowIfCancellationRequested();
        if (requirements.Diagnostics.Any(item => item.IsError) || requirements.Manager is null)
        {
            return Failure("invalid-node-toolchain-requirements",
                "Resolve the package manager and version diagnostics first.");
        }

        EcosystemEnvironmentLock? required = existingLockSha256 is null
            ? null
            : await ReadApprovedAsync(existingLockSha256, cancellationToken);
        string rid = ManagedComponentCatalog.Rid(ManagedComponentCatalog.Host(host.Platform, host.Architecture));
        NodeRuntimeDistribution[] runtimes = [.. catalog.Where(candidate => candidate.Distribution.Platform == rid)];
        if (runtimes.Length == 0)
        {
            return Failure("unsupported-node-platform", "No official runtime is admitted for " + rid + ".");
        }

        if (host.Platform == ToolPlatform.Linux &&
            (!Version.TryParse(ManagedLinuxSdk.ReadGlibcVersion(), out Version? glibc) || glibc < new Version(2, 28)))
        {
            return Failure("unsupported-node-platform",
                "Official Node.js Linux distributions require glibc 2.28 or later.");
        }

        foreach (NodeRuntimeDistribution node in runtimes)
        {
            if (!requirements.Runtime.All(requirement => NodeVersions.Matches(requirement, node.Distribution.Version)))
            {
                continue;
            }

            NodeManagerDistribution? manager = managerCatalog(node).FirstOrDefault(candidate =>
                candidate.Kind == requirements.Manager &&
                requirements.PackageManager.All(requirement => NodeVersions.Matches(requirement, candidate.Version)) &&
                requirements.PackageManagerIntegrity.All(integrity => MatchesIntegrity(candidate, integrity)) &&
                (!requirements.YarnClassicLock || candidate.Flavor == NodeManagerFlavor.YarnClassic) &&
                (!requirements.YarnModernLock || candidate.Flavor == NodeManagerFlavor.YarnModern) &&
                NodeVersions.Matches(NodeVersions.Parse(candidate.RuntimeRange, "catalog"),
                    node.Distribution.Version) &&
                (required is null || Document(node, candidate) == required));
            if (manager is null)
            {
                continue;
            }

            EcosystemEnvironmentLock document = Document(node, manager);
            string digest = BinaryEcosystemEnvironmentLock.Identity(BinaryEcosystemEnvironmentLock.Encode(document));
            (ProvisioningEngine engine, ProvisioningRequest request) = Engine(node, manager);
            ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
            return new(1, NodeReleaseCatalog.Revision, host, node, manager, digest,
                [.. plan.Entries.Select(item => new ProvisioningOutcome(item.Candidate.Component, item.Before))],
                requirements.Diagnostics,
                required is not null
                    ? "Existing lock satisfies the Workspace and package requirements."
                    : $"First compatible admitted runtime and package manager in catalog order. Manager source is {requirements.ManagerSource}.");
        }

        string runtimeConstraints = string.Join(", ", requirements.Runtime.Select(item => item.Expression));
        string managerConstraints = string.Join(", ", requirements.PackageManager.Select(item => item.Expression));
        return Failure(required is null ? "unsatisfied-node-toolchain" : "conflicting-node-toolchain-lock",
            $"No admitted pair satisfies Node.js [{runtimeConstraints}] and {requirements.Manager} [{managerConstraints}] on {rid}.");

        NodeToolchainResolution Failure(string code, string message) => new(1, NodeReleaseCatalog.Revision, host, null,
            null, null, [],
            [.. requirements.Diagnostics, new(code, ".", message)], null);
    }

    public async Task<NodeToolchainInstallation> ProvisionAsync(NodeToolchainRequirements requirements,
        string selectionSha256,
        string? existingLockSha256, CancellationToken cancellationToken)
    {
        ManagedEnvironmentLocks.RequireDigest(selectionSha256);
        cancellationToken.ThrowIfCancellationRequested();
        NodeToolchainResolution selection = await ResolveAsync(requirements, existingLockSha256, cancellationToken);
        if (selection.SelectionSha256 != selectionSha256 || selection.Runtime is not { } node ||
            selection.PackageManager is not { } manager)
        {
            throw new InvalidDataException(
                "Approved Node.js tooling selection does not match the current requirements and catalog. " +
                string.Join(" ", selection.Diagnostics.Where(item => item.IsError).Select(item => item.Message)));
        }

        using FileStream deployment = ManagedToolStore.OpenMaintenanceLease(store);
        string locks = Path.Combine(store, "locks");
        ManagedToolStore.EnsureDirectory(locks);
        string gate = Path.Combine(locks, "node-toolchain.lock");
        ManagedToolStore.RejectLink(new FileInfo(gate));
        await using FileStream lease = await ManagedToolStore.LockAsync(gate, cancellationToken);

        (ProvisioningEngine engine, ProvisioningRequest request) = Engine(node, manager);
        ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
        ProvisioningResult result =
            await engine.ApplyAsync(plan, ProvisioningEngine.ApprovalSha256(plan), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        ProvisioningBinding binding = result.Binding ?? throw new InvalidDataException("Node.js provisioning failed. " +
            string.Join(" ", result.Outcomes.Select(item => item.Observation.Diagnostic)));
        NodeEnvironmentBinding environment = Bind(node, manager, binding);
        await VerifyVersionsAsync(node, manager, environment, cancellationToken);
        string digest =
            await ManagedEnvironmentLocks.PublishEcosystemAsync(Document(node, manager), store, cancellationToken);
        return new(digest, host, node, manager, environment);
    }

    public async Task<NodeToolchainInstallation> VerifyAsync(string lockSha256, CancellationToken cancellationToken)
    {
        EcosystemEnvironmentLock document = await ReadApprovedAsync(lockSha256, cancellationToken);
        (NodeRuntimeDistribution node, NodeManagerDistribution manager) = FindApproved(document);
        (ProvisioningEngine engine, ProvisioningRequest request) = Engine(node, manager);
        ProvisioningBinding binding = await engine.BindInstalledAsync(request, cancellationToken) ??
                                      throw new InvalidDataException(
                                          "The locked Node.js release is missing or failed installed-tree verification.");
        NodeEnvironmentBinding environment = Bind(node, manager, binding);
        await VerifyVersionsAsync(node, manager, environment, cancellationToken);
        return new(lockSha256, host, node, manager, environment);
    }

    private async Task<EcosystemEnvironmentLock> ReadApprovedAsync(string digest, CancellationToken cancellationToken)
    {
        EcosystemEnvironmentLock document =
            await ManagedEnvironmentLocks.ReadEcosystemAsync(digest, store, cancellationToken);
        _ = FindApproved(document);
        return document;
    }

    private (NodeRuntimeDistribution Runtime, NodeManagerDistribution Manager) FindApproved(
        EcosystemEnvironmentLock document)
    {
        if (document.Host != host || document.CatalogRevision != NodeReleaseCatalog.Revision)
        {
            throw new InvalidDataException("The Node.js environment lock uses a different host or catalog revision.");
        }

        NodeRuntimeDistribution? node = catalog.FirstOrDefault(candidate => candidate.Distribution == document.Runtime);
        NodeManagerDistribution? manager = node is null
            ? null
            : managerCatalog(node).FirstOrDefault(candidate => Document(node, candidate) == document);
        return node is not null && manager is not null
            ? (node, manager)
            : throw new InvalidDataException("The Node.js environment lock differs from the admitted catalog.");
    }

    private EcosystemEnvironmentLock Document(NodeRuntimeDistribution node, NodeManagerDistribution manager) =>
        new(EcosystemId.NodeJs.Value, NodeReleaseCatalog.Revision, host, node.Distribution, manager.Distribution,
            manager.Flavor.ToString(), manager.Version, node.Executable, manager.EntryPoint,
            host.Platform != ToolPlatform.Windows, false);

    private (ProvisioningEngine Engine, ProvisioningRequest Request) Engine(NodeRuntimeDistribution node,
        NodeManagerDistribution manager)
    {
        ManagedToolRelease nodeRelease = node.Distribution;
        ProvisioningRequirement nodeRequirement = new(new(nodeRelease.Id), nodeRelease.Version, Provider,
            CandidateId: nodeRelease.Sha256);
        bool windows = host.Platform == ToolPlatform.Windows;
        Dictionary<string, ManagedArchiveLayout> layouts = new(StringComparer.Ordinal)
        {
            [nodeRelease.Sha256] = new(windows ? ComponentArchive.ZipTree : ComponentArchive.TarGzip, !windows, host,
                [],
                async (root, ct) =>
                {
                    string executable = Path.Combine(root, node.Executable);
                    await ProbeAsync(executable, null, root, "v" + nodeRelease.Version, ct);
                    await ProbeAsync(executable, null, root, host.Architecture, ct, reportArchitecture: true);
                    await ProbeAsync(executable, Path.Combine(root, node.BundledNpmEntryPoint), root,
                        node.BundledNpmVersion, ct);
                },
                root => NodeEnvironmentBinding.Contributions(Path.Combine(root, node.Executable)))
        };
        List<ManagedToolRelease> releases = [nodeRelease];
        List<ProvisioningRequirement> requirements = [nodeRequirement];
        if (manager.Distribution is { } release)
        {
            releases.Add(release);
            requirements.Add(new(new(release.Id), release.Version, Provider, CandidateId: release.Sha256));
            string executable = Path.Combine(ManagedToolStore.Location(store, nodeRelease), node.Executable);
            layouts.Add(release.Sha256, new(ComponentArchive.TarGzip, false, host, [nodeRequirement],
                (root, ct) => ProbeAsync(executable, Path.Combine(root, manager.EntryPoint), root, manager.Version, ct),
                _ => []));
        }

        ManagedArchiveProvider provider = new(runtime, installer, store, releases, Provider, sources, layouts);
        return (new(host, [provider], provider.Catalog, Path.Combine(store, "locks", "provisioning-resources")), new(
            Guid.NewGuid(), new("node-managed-toolchain", NodeReleaseCatalog.Revision),
            [.. requirements]));
    }

    private NodeEnvironmentBinding Bind(NodeRuntimeDistribution node, NodeManagerDistribution manager,
        ProvisioningBinding binding) =>
        new(Path.Combine(ManagedToolStore.Location(store, node.Distribution), node.Executable),
            Path.Combine(ManagedToolStore.Location(store, manager.Distribution ?? node.Distribution),
                manager.EntryPoint), binding);

    private static bool MatchesIntegrity(NodeManagerDistribution candidate, string requested) =>
        (candidate.Distribution is { } distribution &&
         requested.Equals("sha256." + distribution.Sha256, StringComparison.OrdinalIgnoreCase)) ||
        (candidate.IntegritySha512 is { } sha512 &&
         requested.Equals("sha512." + sha512, StringComparison.OrdinalIgnoreCase));

    private async Task VerifyVersionsAsync(NodeRuntimeDistribution node, NodeManagerDistribution manager,
        NodeEnvironmentBinding binding, CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(binding.RuntimeExecutable)!;
        await ProbeAsync(binding.RuntimeExecutable, null, directory, "v" + node.Distribution.Version,
            cancellationToken);
        await ProbeAsync(binding.RuntimeExecutable, null, directory, host.Architecture, cancellationToken,
            reportArchitecture: true);
        await ProbeAsync(binding.RuntimeExecutable, binding.PackageManagerEntryPoint, directory, manager.Version,
            cancellationToken);
    }

    private async Task ProbeAsync(string executable, string? entryPoint, string directory, string expected,
        CancellationToken cancellationToken, bool reportArchitecture = false)
    {
        ManagedToolStore.RejectLink(new FileInfo(executable));
        if (entryPoint is not null)
        {
            ManagedToolStore.RejectLink(new FileInfo(entryPoint));
        }

        if (!File.Exists(executable) || (entryPoint is not null && !File.Exists(entryPoint)))
        {
            throw new InvalidDataException("Node.js distribution lacks its executable or JavaScript launcher.");
        }

        ProvisioningBinding probeBinding = ProvisioningBinding.Compose(
            OperatingSystem.IsWindows() ? ToolPlatform.Windows : ToolPlatform.Linux,
            NodeEnvironmentBinding.Contributions(executable), []);
        NodeEnvironmentBinding probe = new(executable, entryPoint ?? executable, probeBinding);
        ProcessStartInfo start = probe.CreateStartInfo(entryPoint is not null, directory,
            reportArchitecture ? ["-p", "process.arch"] : ["--version"]);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.Environment["YARN_RC_FILENAME"] = ".cmakeworkflow-disabled-yarnrc";
        start.Environment["NPM_CONFIG_OFFLINE"] = "true";
        start.Environment["NPM_CONFIG_UPDATE_NOTIFIER"] = "false";
        // These distinct paths are absent from the verified distribution. npm
        // rejects reusing one config path for two config levels, even /dev/null.
        start.Environment["NPM_CONFIG_USERCONFIG"] = Path.Combine(directory, ".cmwf-probe-user-npmrc");
        start.Environment["NPM_CONFIG_GLOBALCONFIG"] = Path.Combine(directory, ".cmwf-probe-global-npmrc");
        start.Environment["NPM_CONFIG_LOGS_MAX"] = "0";
        ToolCommandResult version = await execute(start, TimeSpan.FromSeconds(15), cancellationToken);
        if (version.ExitCode != 0 || !string.Equals(version.Output.Trim(), expected, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Managed executable did not report pinned version {expected}. {version.Error.Trim()}");
        }
    }
}