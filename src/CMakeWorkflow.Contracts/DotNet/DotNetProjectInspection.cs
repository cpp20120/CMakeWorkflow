using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.DotNet;

public sealed record DotNetProjectInspection(int SchemaVersion, Guid Workspace,
    ImmutableArray<DotNetProjectSummary> Projects, ImmutableArray<DotNetProjectDiagnostic> Diagnostics,
    bool EvaluationAuthorized, bool EvaluationCompleted,
    ImmutableArray<DotNetProjectGraphEdge> GraphEdges = default)
{
    public ImmutableArray<string> WorkspaceConfigurationFiles { get; init; } = [];
    public ImmutableArray<DotNetSolutionProject> SolutionProjects { get; init; } = [];
}

public sealed record DotNetProjectSummary(string Identity, string ProjectPath, string? Configuration,
    ImmutableDictionary<string, string> GlobalProperties, ImmutableDictionary<string, string> EvaluatedProperties,
    ImmutableArray<DotNetProjectItem> ProjectReferences, ImmutableArray<DotNetProjectItem> PackageReferences,
    ImmutableArray<DotNetProjectItem> FrameworkReferences, ImmutableArray<DotNetProjectItem> RuntimeReferences,
    ImmutableArray<string> ImportedProjects, ImmutableArray<string> SolutionFiles, bool IsOuterBuild);

public sealed record DotNetProjectItem(string Include, ImmutableDictionary<string, string> Metadata);
public sealed record DotNetProjectGraphEdge(string From, string To, string Kind, bool IsDynamic = false);
public sealed record DotNetSolutionProject(string SolutionFile, string ProjectFile,
    ImmutableDictionary<string, string> ConfigurationMappings);
public sealed record DotNetProjectDiagnostic(string Code, string Path, string Message, bool IsError = false);
