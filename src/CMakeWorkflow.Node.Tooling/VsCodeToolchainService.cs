using System.Runtime.InteropServices;
using System.Text.Json;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Node.Tooling;

/// <summary>Provisions exact Microsoft archives in the existing managed tool store.</summary>
public sealed class VsCodeToolchainService
{
    private static readonly ProvisioningProviderId Provider = new("vscode-managed-archive");
    private readonly string store = ManagedToolStore.GetRoot();
    private readonly SystemToolingRuntime runtime = new();

    public async Task<VsCodeToolchainStatus> PlanAsync(VsCodeChannel channel, CancellationToken cancellationToken)
    {
        VsCodeDistribution distribution = Find(channel);
        (ProvisioningEngine engine, ProvisioningRequest request) = Engine(distribution);
        ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
        ProvisioningObservation observed = plan.Entries.Single().Before;
        bool installed = observed.State == ProvisioningState.AlreadySatisfied;
        return new(1, Identity(distribution), distribution, installed, installed ? Executable(distribution) : null,
            observed.Diagnostic);
    }

    public async Task<VsCodeToolchainStatus> SetupAsync(VsCodeChannel channel, string selectionSha256,
        CancellationToken cancellationToken)
    {
        VsCodeDistribution distribution = Find(channel);
        if (!string.Equals(selectionSha256, Identity(distribution), StringComparison.Ordinal))
        {
            throw new InvalidDataException("VS Code setup requires the exact reviewed selection digest.");
        }

        using FileStream deployment = ManagedToolStore.OpenMaintenanceLease(store);
        string locks = Path.Combine(store, "locks");
        ManagedToolStore.EnsureDirectory(locks);
        string gate = Path.Combine(locks, "vscode-toolchain.lock");
        ManagedToolStore.RejectLink(new FileInfo(gate));
        await using FileStream lease = await ManagedToolStore.LockAsync(gate, cancellationToken);
        (ProvisioningEngine engine, ProvisioningRequest request) = Engine(distribution);
        ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
        ProvisioningResult result =
            await engine.ApplyAsync(plan, ProvisioningEngine.ApprovalSha256(plan), cancellationToken);
        if (result.Binding is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("VS Code managed installation failed: " +
                                           string.Join(" ",
                                               result.Outcomes.Select(item => item.Observation.Diagnostic)));
        }

        string digest =
            await ManagedEnvironmentLocks.PublishEcosystemAsync(Document(distribution), store, cancellationToken);
        return new(1, digest, distribution, true, Executable(distribution), null);
    }

    public async Task<VsCodeToolchainStatus> VerifyAsync(string lockSha256, CancellationToken cancellationToken)
    {
        RequirePlatform();
        EcosystemEnvironmentLock approved =
            await ManagedEnvironmentLocks.ReadEcosystemAsync(lockSha256, store, cancellationToken);
        VsCodeDistribution distribution =
            VsCodeDistributionCatalog.Releases.FirstOrDefault(candidate => Document(candidate) == approved)
            ?? throw new InvalidDataException("VS Code lock differs from the admitted distribution catalog.");
        (ProvisioningEngine engine, ProvisioningRequest request) = Engine(distribution);
        _ = await engine.BindInstalledAsync(request, cancellationToken) ??
            throw new InvalidDataException("The locked VS Code distribution is missing or has drifted.");
        await VerifyLayoutAsync(ManagedToolStore.Location(store, distribution.Release), distribution,
            cancellationToken);
        return new(1, lockSha256, distribution, true, Executable(distribution), null);
    }

    private static string Identity(VsCodeDistribution distribution) =>
        BinaryEcosystemEnvironmentLock.Identity(BinaryEcosystemEnvironmentLock.Encode(Document(distribution)));

    private static EcosystemEnvironmentLock Document(VsCodeDistribution distribution) =>
        new("vscode", VsCodeDistributionCatalog.Revision, new(ToolPlatform.Linux, "x64"),
            distribution.Release, null, distribution.Channel.ToString(), distribution.Version, distribution.Executable,
            "resources/app/product.json", true, false, distribution.ExpandedByteLimit);

    private string Executable(VsCodeDistribution distribution) =>
        Path.Combine(ManagedToolStore.Location(store, distribution.Release), distribution.Executable);

    private static VsCodeDistribution Find(VsCodeChannel channel)
    {
        RequirePlatform();
        return VsCodeDistributionCatalog.Releases.FirstOrDefault(distribution => distribution.Channel == channel) ??
               throw new PlatformNotSupportedException("No VS Code archive is admitted for this channel and platform.");
    }

    private static void RequirePlatform()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException("The admitted VS Code desktop distributions require Linux x64.");
        }
    }

    private (ProvisioningEngine Engine, ProvisioningRequest Request) Engine(VsCodeDistribution distribution)
    {
        ProvisioningHost host = new(ToolPlatform.Linux, "x64");
        ManagedToolRelease release = distribution.Release;
        Dictionary<string, ManagedArchiveLayout> layouts = new(StringComparer.Ordinal)
        {
            [release.Sha256] = new(ComponentArchive.TarGzip, true, host, [],
                (root, token) => VerifyLayoutAsync(root, distribution, token), _ => [],
                distribution.ExpandedByteLimit == 0 ? null : distribution.ExpandedByteLimit)
        };
        ManagedArchiveProvider provider = new(runtime, new VerifiedCMakeInstaller(), store, [release], Provider,
            layouts: layouts);
        return (new(host, [provider], provider.Catalog, Path.Combine(store, "locks", "provisioning-resources")),
            new(Guid.NewGuid(), new("vscode-managed", VsCodeDistributionCatalog.Revision),
                [new(new(release.Id), release.Version, Provider, CandidateId: release.Sha256)]));
    }

    private static async Task VerifyLayoutAsync(string root, VsCodeDistribution expected,
        CancellationToken cancellationToken)
    {
        string executable = Path.Combine(root, expected.Executable);
        ManagedToolStore.RejectLink(new FileInfo(executable));
        await using FileStream product = File.OpenRead(Path.Combine(root, "resources/app/product.json"));
        await using FileStream package = File.OpenRead(Path.Combine(root, "resources/app/package.json"));
        using JsonDocument metadata = await JsonDocument.ParseAsync(product, cancellationToken: cancellationToken);
        using JsonDocument manifest = await JsonDocument.ParseAsync(package, cancellationToken: cancellationToken);
        string packageVersion = manifest.RootElement.GetProperty("version").GetString() ?? "";
        if (!File.Exists(executable) || metadata.RootElement.GetProperty("commit").GetString() != expected.Commit ||
            (packageVersion != expected.Version && packageVersion + "-insider" != expected.Version))
        {
            throw new InvalidDataException(
                "VS Code archive does not contain its pinned executable, version and build.");
        }
    }
}