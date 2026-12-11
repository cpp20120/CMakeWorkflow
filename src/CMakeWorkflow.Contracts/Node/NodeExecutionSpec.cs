using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

/// <summary>Node.js semantics applied after durable scheduling has authorized this node.</summary>
public sealed record NodeExecutionSpec(string Project, string ToolchainLock, NodeOperationKind Kind)
{
    public string? Entry { get; init; }
    public NodeLifecyclePolicy Lifecycle { get; init; }
    public NodeNetworkPolicy Network { get; init; }
    public NodeDiagnosticProfile Profile { get; init; }
    public ImmutableArray<NodeExecutionInput> Inputs { get; init; } = [];
    public ImmutableArray<NodeExecutionArtifact> Artifacts { get; init; } = [];
    public bool Cache { get; init; }
    public bool AuthorizePublication { get; init; }
    public string? Registry { get; init; }
    public VsCodeExecutionSpec? VsCode { get; init; }
}
