namespace CMakeWorkflow.CMake.Toolchains;

/// <summary>A trusted resolver for a named toolchain profile at the existing workflow admission boundary.</summary>
/// <remarks>External profile IDs are namespaced under extension.* and cannot override built-in identity/lock policies.
/// A provider must be safe to share across concurrent resolutions and return self-contained runtime evidence.</remarks>
public interface IWorkflowToolchainProfileProvider : IWorkflowToolchainProvider
{
    string ProfileId { get; }
}
