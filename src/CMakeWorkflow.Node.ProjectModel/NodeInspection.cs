using System.Collections.Immutable;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodeInspection(
    int SchemaVersion,
    Guid Workspace,
    EcosystemCapabilities Capabilities,
    ImmutableArray<NodePackage> Packages,
    NodePackageGraph PackageGraph,
    ImmutableArray<TypeScriptConfiguration> TypeScript,
    ImmutableArray<EcosystemDiagnostic> Diagnostics);