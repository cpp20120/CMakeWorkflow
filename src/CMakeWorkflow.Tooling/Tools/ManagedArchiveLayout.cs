using System.Collections.Immutable;
using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.Tooling.Tools;

/// <summary>Trusted static layout and probes for a managed release.</summary>
internal sealed record ManagedArchiveLayout(
    ComponentArchive Format,
    bool AllowLinks,
    ProvisioningHost Host,
    ImmutableArray<ProvisioningRequirement> Dependencies,
    Func<string, CancellationToken, Task> Probe,
    Func<string, ImmutableArray<ProvisioningContribution>> Bind,
    long? MaximumExpandedBytes = null);