using System.Collections.Immutable;

namespace CMakeWorkflow.Ecosystems;

public sealed record EcosystemDiscovery(
    int SchemaVersion,
    Guid Workspace,
    ImmutableArray<EcosystemProject> Projects,
    ImmutableArray<EcosystemDiagnostic> Diagnostics);