using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Toolchains;

namespace CMakeWorkflow.CMake.Execution;

// A bounded immutable dispatch record. Secrets remain in the resolved runtime.
internal static class WorkflowDispatchBinding
{
    internal static byte[] Encode(string operationId, string workspaceId, string requestDigest,
        string documentId, string blobId, string? canonicalDigest, string manifestPath, string resultsDirectory,
        int jobs, WorkflowPlan plan, IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains,
        IReadOnlyDictionary<string, CompilerCacheProfile> cache, string? sourceSnapshotId, bool documentPlan)
    {
        DispatchArtifactBinding? artifacts =
            plan.Nodes.FirstOrDefault(node => node.ManifestArtifacts is not null)?.ManifestArtifacts is { } bound
                ? new(bound.OutputRoot, bound.InputPrefix)
                : null;
        Dictionary<string, string> environmentHashes = new(WorkflowPlanner.PathComparer);
        if (plan.Nodes.Count > WorkflowDispatchBindingCodec.MaxNodes)
        {
            throw new ArgumentOutOfRangeException(nameof(plan), "Dispatch binding exceeds the node limit.");
        }

        List<DispatchBindingNode> nodes = new(plan.Nodes.Count);
        foreach (PlannedNode node in plan.Nodes)
        {
            string? fingerprint = node.CompilerCacheProfile is { } profile &&
                                  cache.TryGetValue(profile, out CompilerCacheProfile? found)
                ? found.Fingerprint
                : null;
            DispatchRuntimeBinding? projected = null;
            if (toolchains.TryGetValue(node.Target.BuildDirectory, out WorkflowToolchainRuntime? runtime))
            {
                if (!environmentHashes.TryGetValue(node.Target.BuildDirectory, out string? environment))
                {
                    environment = EnvironmentDigest(runtime.Variables);
                    environmentHashes.Add(node.Target.BuildDirectory, environment);
                }

                DispatchDependencyBinding? dependency = runtime.Vcpkg is { } vcpkg
                    ? new(vcpkg.Triplet, vcpkg.ManifestRoot, vcpkg.InstalledDirectory,
                        vcpkg.VcpkgToolchain, vcpkg.ChainloadToolchain)
                    : null;
                projected = new(runtime.Fingerprint, environment, runtime.Linux?.EnvironmentLockSha256,
                    runtime.Linux?.VcpkgProjectSha256, runtime.VcpkgReceiptIdentity, dependency);
            }

            nodes.Add(new(node.Definition.Id, node.Definition.Kind, node.Target, node.Requested,
                node.WorkingDirectory, node.Dependencies, fingerprint, projected));
        }

        return WorkflowDispatchBindingCodec.Encode(operationId, workspaceId, requestDigest, documentId, blobId,
            canonicalDigest, manifestPath, resultsDirectory, jobs, nodes, artifacts, sourceSnapshotId, documentPlan);
    }

    internal static string Identity(ReadOnlySpan<byte> bytes, bool documentPlan = false) =>
        WorkflowDispatchBindingCodec.Identity(bytes, documentPlan);

    private static string EnvironmentDigest(IReadOnlyDictionary<string, string> variables)
    {
        using MemoryStream bytes = new();
        using BinaryWriter writer = new(bytes, Encoding.UTF8, leaveOpen: true);
        foreach ((string name, string value) in variables.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            writer.Write(name);
            writer.Write(value);
        }

        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
    }
}