using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.CMake.Build;

/// <summary>Source discovery for the CMake provider. Configured trees use CMakeInspection.</summary>
public sealed class CMakeEcosystemProvider : IEcosystemProvider
{
    public EcosystemId Id => EcosystemId.CMake;

    public EcosystemCapabilities Capabilities => EcosystemCapabilities.Discovery | EcosystemCapabilities.Inspection |
                                                 EcosystemCapabilities.ToolchainRequirements |
                                                 EcosystemCapabilities.ManagedProvisioning |
                                                 EcosystemCapabilities.EnvironmentBinding |
                                                 EcosystemCapabilities.TypedExecution;

    public EcosystemProject? Discover(EcosystemWorkspace workspace, string directory)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        string manifest = Path.Combine(directory, "CMakeLists.txt");
        return workspace.HasFile(manifest)
            ? new(new(workspace.Id, Id, workspace.Relative(directory)), workspace.Relative(manifest), Capabilities)
            : null;
    }
}