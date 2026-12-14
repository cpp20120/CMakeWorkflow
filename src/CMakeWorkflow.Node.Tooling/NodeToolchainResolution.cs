using System.Collections.Immutable;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.Node.Tooling;

public sealed record NodeToolchainResolution(
    int SchemaVersion,
    string CatalogRevision,
    ProvisioningHost Host,
    NodeRuntimeDistribution? Runtime,
    NodeManagerDistribution? PackageManager,
    string? SelectionSha256,
    ImmutableArray<ProvisioningOutcome> Availability,
    ImmutableArray<EcosystemDiagnostic> Diagnostics,
    string? Rationale)
{
    public bool OfflineAvailable => SelectionSha256 is not null && Availability.Length > 0 &&
                                    Availability.All(item =>
                                        item.Observation.State == ProvisioningState.AlreadySatisfied);
}