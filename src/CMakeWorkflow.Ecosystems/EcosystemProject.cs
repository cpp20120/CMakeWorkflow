namespace CMakeWorkflow.Ecosystems;

public sealed record EcosystemProject(EcosystemProjectId Id, string Manifest, EcosystemCapabilities Capabilities);
