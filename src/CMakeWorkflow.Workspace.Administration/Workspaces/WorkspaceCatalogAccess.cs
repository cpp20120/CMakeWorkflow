using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Developer.Workspaces;

/// <summary>Opens the existing controller-side workspace catalog authority.</summary>
public static class WorkspaceCatalogAccess
{
    /// <summary>Uses the explicit directory, configured catalog environment, or platform data directory in that order.</summary>
    public static WorkspaceCatalog Open(string? directory = null)
    {
        string catalog = directory ?? Environment.GetEnvironmentVariable("CMAKEWORKFLOW_WORKSPACE_CATALOG") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "CMakeWorkflow.Workspaces");
        return new(catalog, static (boundary, token) => RecoveryFaults.HitAsync(boundary, null, token));
    }
}
