namespace CMakeWorkflow.Contracts.Docker;

/// <summary>Public typed RPC boundary for staging a canonical binary Docker process graph.</summary>
public sealed record DockerWorkflowPreparation(
    string ManifestBase,
    string ResultsDirectory,
    DockerWorkflowDefinition Workflow);
