using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.DotNet;

public sealed record DotNetMsBuildWorkerRequest(
    ImmutableArray<string> EntryProjects,
    ImmutableDictionary<string, string> GlobalProperties,
    string WorkspaceRoot)
{
    public ImmutableArray<string> SolutionPaths { get; init; } = [];
}

public sealed record DotNetMsBuildWorkerResponse(
    ImmutableArray<DotNetProjectSummary> Projects,
    ImmutableArray<DotNetProjectGraphEdge> Edges,
    ImmutableArray<DotNetProjectDiagnostic> Diagnostics)
{
    public ImmutableArray<DotNetSolutionProject> SolutionProjects { get; init; } = [];
    public bool EvaluationCompleted { get; init; } = true;
}