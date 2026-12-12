using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.DotNet;

public sealed record DotNetWorkflowDefinition(ImmutableArray<DotNetWorkflowStep> Nodes)
{
    public int SchemaVersion { get; init; } = 1;
    public string Domain { get; init; } = "process";
}
