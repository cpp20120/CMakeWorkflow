using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeProjectInspection(
    int SchemaVersion,
    Guid Workspace,
    ImmutableArray<NodeProjectSummary> Packages,
    ImmutableArray<string> Diagnostics,
    string? SelectionSha256,
    string? RuntimeVersion,
    string? PackageManagerVersion,
    bool OfflineAvailable);