using System.Collections.Immutable;

namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodePackageManifest(
    string? Name,
    string? Version,
    bool Private,
    NodeModuleKind ModuleType,
    ImmutableArray<NodeNamedValue> Scripts,
    ImmutableArray<NodeDependency> Dependencies,
    ImmutableArray<NodeNamedValue> Engines,
    NodePackageManagerDeclaration? PackageManager,
    ImmutableArray<string> WorkspacePatterns,
    ImmutableArray<NodeNamedValue> EntryPoints,
    ImmutableArray<NodeNamedValue> Binaries,
    NodeModuleMapping? Exports,
    NodeModuleMapping? Imports)
{
    public VsCodeExtensionManifest? Extension { get; init; }
}