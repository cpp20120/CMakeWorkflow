using System.Collections.Immutable;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodeToolchainRequirements(
    NodePackageManager? Manager,
    string ManagerSource,
    ImmutableArray<NodeVersionRequirement> Runtime,
    ImmutableArray<NodeVersionRequirement> PackageManager,
    ImmutableArray<EcosystemDiagnostic> Diagnostics)
{
    public ImmutableArray<string> PackageManagerIntegrity { get; init; } = [];
    public bool YarnClassicLock { get; init; }
    public bool YarnModernLock { get; init; }
}