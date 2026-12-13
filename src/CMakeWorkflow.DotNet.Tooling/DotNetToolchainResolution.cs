using System.Collections.Immutable;
using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.DotNet.Tooling;

public sealed record DotNetToolchainResolution(
    int SchemaVersion,
    string CatalogRevision,
    ProvisioningHost Host,
    string? SdkVersion,
    string? SelectionSha256,
    ImmutableArray<ProvisioningOutcome> Availability,
    ImmutableArray<DotNetToolchainDiagnostic> Diagnostics,
    string? Rationale)
{
    public DotNetRuntimeKind? Runtime { get; init; }
    public string? RuntimeVersion { get; init; }
    public DotNetSdkWorkload? Workload { get; init; }

    public bool OfflineAvailable => SelectionSha256 is not null && Availability.Length > 0 &&
                                    Availability.All(item =>
                                        item.Observation.State == ProvisioningState.AlreadySatisfied);
}

public sealed record DotNetToolchainDiagnostic(string Code, string Message, bool IsError = true);