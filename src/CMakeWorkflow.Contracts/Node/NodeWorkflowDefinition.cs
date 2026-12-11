using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

public sealed record NodeWorkflowDefinition(ImmutableArray<NodeWorkflowStep> Nodes)
{
    public int SchemaVersion { get; init; } = 1;
    public string Domain { get; init; } = "process";
}
