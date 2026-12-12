namespace CMakeWorkflow.Ecosystems;

/// <summary>Local, non-executing discovery adapter. Typed inspection stays with the provider.</summary>
public interface IEcosystemProvider
{
    EcosystemId Id { get; }
    EcosystemCapabilities Capabilities { get; }
    EcosystemProject? Discover(EcosystemWorkspace workspace, string directory);
}

/// <summary>Provider that can expose more than one project manifest from a directory.</summary>
public interface IEcosystemMultiProjectProvider : IEcosystemProvider
{
    IEnumerable<EcosystemProject> DiscoverProjects(EcosystemWorkspace workspace, string directory);
}
