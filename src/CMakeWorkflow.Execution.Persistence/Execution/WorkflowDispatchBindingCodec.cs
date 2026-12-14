using System.Security.Cryptography;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using Binding = Capnp.Generated.ExecutionBinding;

namespace CMakeWorkflow.CMake.Execution;

// Wire-only projection: no resolved environment, planner or executor types cross this boundary.
internal sealed record DispatchArtifactBinding(string OutputRoot, string InputPrefix);

internal sealed record DispatchDependencyBinding(
    string Triplet,
    string ManifestRoot,
    string InstalledDirectory,
    string VcpkgToolchain,
    string ChainloadToolchain);

internal sealed record DispatchRuntimeBinding(
    string Fingerprint,
    string EnvironmentSha256,
    string? EnvironmentLockIdentity,
    string? DependencyPlanIdentity,
    string? DependencyReceiptIdentity,
    DispatchDependencyBinding? Vcpkg);

internal sealed record DispatchBindingNode(
    string Id,
    string Kind,
    CMakeTargetRef Target,
    RequestedBuildContext Requested,
    string WorkingDirectory,
    IReadOnlyList<string> Dependencies,
    string? CompilerCacheFingerprint,
    DispatchRuntimeBinding? Runtime);

// A bounded immutable dispatch record. Secrets remain in the resolved runtime.
internal static class WorkflowDispatchBindingCodec
{
    internal const int MaxNodes = 16_384;

    internal static byte[] Encode(string operationId, string workspaceId, string requestDigest,
        string documentId, string blobId, string? canonicalDigest, string manifestPath, string resultsDirectory,
        int jobs, IReadOnlyList<DispatchBindingNode> planNodes, DispatchArtifactBinding? artifacts,
        string? sourceSnapshotId, bool documentPlan)
    {
        MessageBuilder message = new(new MessageLimits
        {
            MaxListElements = MaxNodes,
            MaxTextBytes = 16_384
        });
        Binding.DispatchBinding.Builder root = Binding.DispatchBinding.InitRoot(message);
        root.SetVersion(1);
        root.SetOperationId(operationId);
        root.SetWorkspaceId(workspaceId);
        root.SetRequestDigest(requestDigest);
        root.SetDocumentId(documentId);
        root.SetBlobId(blobId);
        root.SetCanonicalDigest(canonicalDigest);
        root.SetManifestPath(manifestPath);
        root.SetResultsDirectory(resultsDirectory);
        root.SetJobs((uint)jobs);
        root.SetSourceSnapshotId(sourceSnapshotId);
        if (artifacts is not null)
        {
            root.SetManifestArtifactPolicy(1);
            root.SetManifestArtifactRoot(artifacts.OutputRoot);
            root.SetManifestInputPrefix(artifacts.InputPrefix);
        }

        Binding.DispatchBinding.NodesListBuilder nodes = root.InitNodes(planNodes.Count);
        for (int i = 0; i < nodes.Count; i++)
        {
            DispatchBindingNode node = planNodes[i];
            Binding.NodeBinding.Builder value = nodes[i];
            value.SetId(node.Id);
            value.SetKind(node.Kind);
            value.SetTarget(node.Target.Target);
            value.SetBuildDirectory(node.Target.BuildDirectory);
            value.SetRequestedConfiguration(node.Requested.Configuration);
            value.SetWorkingDirectory(node.WorkingDirectory);
            value.SetSourceDirectory(node.Requested.SourceDirectory);
            value.SetConfigurePreset(node.Requested.ConfigurePreset);
            value.SetMode(node.Requested.Mode);
            value.SetGenerator(node.Requested.Generator);
            value.SetProvenancePolicy(node.Requested.ProvenancePolicy);
            if (node.CompilerCacheFingerprint is { } fingerprint)
            {
                value.SetCompilerCacheFingerprint(fingerprint);
            }

            Binding.NodeBinding.DependenciesListBuilder dependencies = value.InitDependencies(node.Dependencies.Count);
            for (int j = 0; j < dependencies.Count; j++)
            {
                dependencies.Set(j, node.Dependencies[j]);
            }

            if (node.Runtime is { } runtime)
            {
                value.SetRuntimeFingerprint(runtime.Fingerprint);
                value.SetManagedEnvironmentSha256(runtime.EnvironmentSha256);
                if (documentPlan)
                {
                    value.SetEnvironmentLockIdentity(runtime.EnvironmentLockIdentity);
                    value.SetDependencyPlanIdentity(runtime.DependencyPlanIdentity);
                    value.SetDependencyReceiptIdentity(runtime.DependencyReceiptIdentity);
                }

                if (runtime.Vcpkg is { } vcpkg)
                {
                    value.SetDependencyTriplet(vcpkg.Triplet);
                    value.SetDependencyManifestRoot(vcpkg.ManifestRoot);
                    value.SetDependencyInstalledDirectory(vcpkg.InstalledDirectory);
                    value.SetDependencyToolchain(vcpkg.VcpkgToolchain);
                    value.SetDependencyChainloadToolchain(vcpkg.ChainloadToolchain);
                }
            }
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    internal static string Identity(ReadOnlySpan<byte> bytes, bool documentPlan = false)
    {
        using IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(documentPlan
            ? "cmwf-cmake-dispatch-binding-v2\n"u8
            : "cmwf-cmake-dispatch-binding-v1\n"u8);
        digest.AppendData(bytes);
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }
}