using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Execution;

internal static class DockerResourceIdentity
{
    // Commands addressing an existing container or network must never fall back to a reusable name.
    internal static async Task<string> ResolveAsync(ProcessWorkflowNode node, ProcessWorkflowManifest manifest,
        IReadOnlyDictionary<string, ProcessNodeReport> reports, WorkspaceReadPaths paths, string output,
        string operationId, CancellationToken cancellationToken)
    {
        DockerOperationKind kind = node.Docker!.Kind;
        if (kind == VolumeCreate)
        {
            return Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        }

        if (kind is not (VolumeInspect or VolumeRemove or (>= ContainerStart and <= ContainerExec) or NetworkInspect or NetworkRemove))
        {
            return DockerProcessAdapter.Identity(operationId);
        }

        DockerOperationKind producer = kind is VolumeInspect or VolumeRemove
            ? VolumeCreate
            : kind is NetworkInspect or NetworkRemove ? NetworkCreate : ContainerCreate;
        string parent = DockerProcessContract.RequireProducer(
            manifest.Nodes.ToDictionary(item => item.Id, StringComparer.Ordinal), node, producer);
        if (!reports.TryGetValue(parent, out ProcessNodeReport? report) || report.Status != "succeeded" ||
            report.Artifacts is not [{ Name: "docker.stdout", Length: >= 64 and <= 66 } evidence] ||
            evidence.Leaf != "process-artifact-" + report.Stdout || evidence.Leaf != Path.GetFileName(evidence.Leaf))
        {
            throw new InvalidDataException("Missing Docker creation evidence.");
        }

        await using FileStream file = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory,
            Path.Combine(output, evidence.Leaf));
        byte[] bytes = new byte[evidence.Length];
        await file.ReadExactlyAsync(bytes, cancellationToken);
        if (file.Length != evidence.Length || Convert.ToHexStringLower(SHA256.HashData(bytes)) != evidence.Sha256)
        {
            throw new InvalidDataException("Docker creation evidence changed.");
        }

        string id = Encoding.ASCII.GetString(bytes).TrimEnd('\r', '\n');
        return id.Length == 64 && id.All(char.IsAsciiHexDigitLower)
            ? id
            : throw new InvalidDataException("Expected a complete Docker object ID.");
    }

    internal static string InventoryFilter(DockerExecutionSpec spec, WorkspaceReadPaths paths)
    {
        string prior = spec.InspectOperationId!;
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        if (store.GetDispatchCheckpoint(prior) is not { } dispatch || store.GetDomainKind(prior) != "process" ||
            !store.ReadProcessPlan(prior).Nodes.Any(node => node.Docker is { InspectOperationId: null } source &&
                source.Context == spec.Context && source.Endpoint == spec.Endpoint &&
                (source.Compose is not null) == spec.ComposeLabels))
        {
            throw new InvalidDataException("No matching dispatched Docker workflow in this workspace.");
        }

        string name = DockerProcessAdapter.Identity(store.UsesNativeProcessCheckpoints ? prior : dispatch.RunDirectory);
        if (spec.ComposeLabels)
        {
            ProcessWorkflowNode? project = store.ReadProcessPlan(prior).Nodes.SingleOrDefault(node =>
                node.Docker is { Kind: DockerOperationKind.ComposeUp or DockerOperationKind.ComposeJob, CleanupOnExit: true } docker &&
                docker.Endpoint == spec.Endpoint);
            if (project is not null)
            {
                name = ComposeOwnership.Project(store.DockerIntents(prior, false).Single(item => item.Node == project.Id));
            }
        }

        return spec.ComposeLabels ? "label=com.docker.compose.project=" + name : "label=org.cmakeworkflow.run=" + name;
    }
}
