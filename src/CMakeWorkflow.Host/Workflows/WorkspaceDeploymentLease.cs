using CMakeWorkflow.Host.Sessions;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Workflows;

internal static class WorkspaceDeploymentLease
{
    internal const string RelativePath = ".cmakeworkflow/.deployment.lock";

    internal static FileStream Open(string workspace, bool exclusive, bool restoring = false)
    {
        WorkspaceReadPaths paths = new(workspace);
        string file = Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", ".deployment.lock");
        if (!string.Equals(paths.Require(file), file, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Deployment lease path is redirected.");
        }

        if (!restoring)
        {
            DeploymentStorageLease.RequireAvailable(paths.WorkspaceDirectory);
        }
        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        FileStream lease = new(file, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            exclusive ? FileShare.None : FileShare.ReadWrite);
        try
        {
            if (!restoring)
            {
                DeploymentStorageLease.RequireAvailable(paths.WorkspaceDirectory);
            }
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
}
