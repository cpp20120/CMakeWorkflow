using CMakeWorkflow.Client.Experiments;
using CMakeWorkflow.Contracts.Node;

namespace CMakeWorkflow.Client.DotNet;

/// <summary>Captures a source tree as one declared input for a typed .NET operation.</summary>
public static class DotNetInputTrees
{
    /// <summary>Fingerprints a Workspace-relative directory without executing tools or writing files.</summary>
    /// <remarks>Scope the declaration to the source-bearing directories the operation uses. The tree excludes
    /// <c>bin</c>, <c>obj</c>, <c>.git</c>, <c>.cmakeworkflow</c>, and <c>node_modules</c> directories. Declare
    /// generated inputs and files outside the selected trees separately.</remarks>
    public static async Task<NodeExecutionInput> CaptureAsync(string workspace, string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        string digest = await DotNetSourceTree.ComputeAsync(workspace, directory, static file => new FileStream(file,
                FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan),
            cancellationToken);
        return new("@tree/" + directory, digest);
    }
}