using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.DotNet;

public sealed record DotNetMsBuildWorkerRequest(ImmutableArray<string> EntryProjects,
    ImmutableDictionary<string, string> GlobalProperties, string WorkspaceRoot);

public sealed record DotNetMsBuildWorkerResponse(ImmutableArray<DotNetProjectSummary> Projects,
    ImmutableArray<DotNetProjectGraphEdge> Edges, ImmutableArray<DotNetProjectDiagnostic> Diagnostics);
