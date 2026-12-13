using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.Tooling.Tools;

/// <summary>Portable receipt for an installed managed runtime and package manager.</summary>
internal sealed record EcosystemEnvironmentLock(
    string Ecosystem,
    string CatalogRevision,
    ProvisioningHost Host,
    ManagedToolRelease Runtime,
    ManagedToolRelease? ManagerDistribution,
    string ManagerId,
    string ManagerVersion,
    string RuntimeExecutable,
    string ManagerEntryPoint,
    bool RuntimeAllowsLinks,
    bool ManagerAllowsLinks,
    long RuntimeExpandedByteLimit = 0)
{
    internal string? SdkWorkload { get; init; }
}