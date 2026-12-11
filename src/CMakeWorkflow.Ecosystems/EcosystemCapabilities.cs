namespace CMakeWorkflow.Ecosystems;

[Flags]
public enum EcosystemCapabilities
{
    None = 0,
    Discovery = 1,
    Inspection = 2,
    ToolchainRequirements = 4,
    ManagedProvisioning = 8,
    EnvironmentBinding = 16,
    TypedExecution = 32
}
