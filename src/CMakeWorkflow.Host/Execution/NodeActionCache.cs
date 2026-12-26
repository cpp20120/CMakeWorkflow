using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Contracts.DotNet;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

internal sealed class NodeActionCache(CasActions actions, string key, string destination)
{
    internal string Key => key;

    internal Task<bool> RestoreAsync(CancellationToken cancellationToken) =>
        actions.TryRestoreAsync(key, destination, cancellationToken, requireWritableOnMiss: true);

    internal Task PublishAsync(string snapshot, string hash, CancellationToken cancellationToken) =>
        actions.PublishAsync(key, snapshot, hash, cancellationToken);

    internal static NodeActionCache Open(ProcessWorkflowNode step, ProcessStartInfo launch, WorkspaceReadPaths paths)
    {
        if (Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TRUST_DECLARED_NODE_CACHE") != "1" ||
            Environment.GetEnvironmentVariable("CMAKEWORKFLOW_ARTIFACT_CAS") is not { } store ||
            !Path.IsPathFullyQualified(store))
        {
            throw new InvalidOperationException(
                "Node.js Action Cache requires Host trust in declared inputs and a configured CAS.");
        }

        NodeExecutionSpec node = step.Node!;
        string runInput = launch.Environment["CMWF_ARTIFACT_DIRECTORY"]!;
        string output = paths.Require(NodeArtifactPublisher.Source(node.Artifacts[0], paths, runInput));
        using MemoryStream data = new();
        using BinaryWriter bytes = new(data, Encoding.UTF8, leaveOpen: true);
        bytes.Write("cmakeworkflow-node-action-v1");
        bytes.Write(RuntimeInformation.OSDescription);
        bytes.Write(RuntimeInformation.OSArchitecture.ToString());
        bytes.Write(Environment.MachineName);
        bytes.Write(launch.FileName);
        bytes.Write(launch.WorkingDirectory);
        bytes.Write(node.ToolchainLock);
        bytes.Write(node.Artifacts[0].Path);
        bytes.Write(launch.ArgumentList.Count);
        foreach (string argument in launch.ArgumentList)
        {
            bytes.Write(argument);
        }

        bytes.Write(node.Inputs.Length);
        foreach (NodeExecutionInput input in node.Inputs.OrderBy(input => input.Path, StringComparer.Ordinal))
        {
            bytes.Write(input.Path);
            bytes.Write(input.Sha256);
        }

        bytes.Write(launch.Environment.Count);
        foreach ((string name, string? value) in launch.Environment.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            bytes.Write(name);
            bytes.Write(value?.Replace(runInput, "@run", StringComparison.Ordinal) ?? "");
        }

        bytes.Flush();
        string digest = Convert.ToHexStringLower(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
        return new(new CasActions(new ArtifactStoreFiles(store)), digest, output);
    }

    internal static async Task<NodeActionCache?> OpenDotNetAsync(ProcessWorkflowNode step, ProcessStartInfo launch,
        WorkspaceReadPaths paths, CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TRUST_DECLARED_DOTNET_CACHE") != "1" ||
            Environment.GetEnvironmentVariable("CMAKEWORKFLOW_ARTIFACT_CAS") is not { } store ||
            !Path.IsPathFullyQualified(store))
        {
            throw new InvalidOperationException(
                ".NET Action Cache requires Host trust in the declared closed inputs and a configured CAS.");
        }

        DotNetExecutionSpec dotnet = step.DotNet!;
        IReadOnlyList<NodeExecutionInput>? verified =
            await DotNetPackCacheClosure.InspectAsync(dotnet, launch, paths, cancellationToken);
        if (verified is null)
        {
            return null;
        }

        DotNetPackCacheClosure.BindEnvironment(launch);
        string runInput = launch.Environment["CMWF_ARTIFACT_DIRECTORY"]!;
        string runRoot = Path.GetDirectoryName(runInput)!;
        string output = paths.Require(NodeArtifactPublisher.Source(dotnet.Artifacts[0], paths, runInput));
        using MemoryStream data = new();
        using BinaryWriter bytes = new(data, Encoding.UTF8, leaveOpen: true);
        bytes.Write("cmakeworkflow-dotnet-action-v2");
        bytes.Write(RuntimeInformation.OSDescription);
        bytes.Write(RuntimeInformation.OSArchitecture.ToString());
        bytes.Write(Environment.MachineName);
        bytes.Write(launch.FileName);
        bytes.Write(launch.WorkingDirectory.Replace(paths.WorkspaceDirectory, "@workspace", StringComparison.Ordinal));
        bytes.Write(dotnet.ToolchainLock);
        bytes.Write(dotnet.Kind.ToString());
        bytes.Write(dotnet.Artifacts[0].Path);
        bytes.Write(launch.ArgumentList.Count);
        foreach (string argument in launch.ArgumentList)
        {
            bytes.Write(argument.Replace(runRoot, "@run", StringComparison.Ordinal)
                .Replace(paths.WorkspaceDirectory, "@workspace", StringComparison.Ordinal));
        }

        bytes.Write(dotnet.Inputs.Length + verified.Count);
        foreach (NodeExecutionInput input in dotnet.Inputs.Concat(verified).OrderBy(input => input.Path, StringComparer.Ordinal))
        {
            bytes.Write(input.Path);
            bytes.Write(input.Sha256);
        }

        bytes.Write(launch.Environment.Count);
        foreach ((string name, string? value) in launch.Environment.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            bytes.Write(name);
            bytes.Write(value?.Replace(runRoot, "@run", StringComparison.Ordinal)
                .Replace(paths.WorkspaceDirectory, "@workspace", StringComparison.Ordinal) ?? "");
        }

        bytes.Flush();
        string digest = Convert.ToHexStringLower(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
        return new(new CasActions(new ArtifactStoreFiles(store)), digest, output);
    }
}
