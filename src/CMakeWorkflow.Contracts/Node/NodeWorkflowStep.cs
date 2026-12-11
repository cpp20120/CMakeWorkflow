using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

/// <summary>One Node.js step in the durable process workflow domain.</summary>
public sealed record NodeWorkflowStep(string Id, NodeExecutionSpec Node)
{
    public ImmutableArray<string> Arguments { get; init; } = [];
    public ImmutableArray<string> Dependencies { get; init; } = [];
    public ImmutableSortedDictionary<string, string>? Environment { get; init; }
    public ImmutableArray<string> Resources { get; init; } = [];
    public bool Exclusive { get; init; }
    public int? TimeoutSeconds { get; init; }
}
