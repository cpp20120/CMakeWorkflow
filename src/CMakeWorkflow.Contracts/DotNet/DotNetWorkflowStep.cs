using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.DotNet;

public sealed record DotNetWorkflowStep(string Id, DotNetExecutionSpec DotNet)
{
    public ImmutableArray<string> Arguments { get; init; } = [];
    public ImmutableArray<string> Dependencies { get; init; } = [];
    public ImmutableSortedDictionary<string, string>? Environment { get; init; }
    public ImmutableArray<string> Resources { get; init; } = [];
    public bool Exclusive { get; init; }
    public int? TimeoutSeconds { get; init; }
}
