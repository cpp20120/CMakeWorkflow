namespace CMakeWorkflow.Ecosystems;

/// <summary>Stable identity based on an authoritative Workspace and its relative project directory.</summary>
public readonly record struct EcosystemProjectId(Guid Workspace, EcosystemId Ecosystem, string Directory)
{
    public string? ProjectFile { get; init; }
}
