using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeProjectSummary(
    string Directory,
    string? Name,
    string? Version,
    string? WorkspaceRoot,
    string? PackageManager,
    ImmutableArray<string> Scripts,
    ImmutableArray<string> TypeScriptConfigurations,
    ImmutableArray<NodeExecutionInput> Lockfiles,
    string? VsCodeEngine);