namespace CMakeWorkflow.Ecosystems;

/// <summary>A statically registered ecosystem name.</summary>
public readonly record struct EcosystemId(string Value)
{
    public static EcosystemId CMake => new("cmake");
    public static EcosystemId NodeJs => new("nodejs");
}
