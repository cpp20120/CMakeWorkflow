using System.Security.Cryptography;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Execution.Persistence;

namespace CMakeWorkflow.Host.Sessions;

public sealed partial class DoctorSession
{
    /// <summary>Validate the typed SDK request once and stage its binary source, not a JSON snapshot.</summary>
    public Task<WorkflowManifestPreparationReceipt> PrepareDockerAsync(DockerWorkflowPreparation request,
        CancellationToken ct) => ApplicationCallAsync(request, async (paths, token) =>
    {
        ArgumentNullException.ThrowIfNull(request.Workflow);
        ProcessWorkflowManifest plan = ProcessWorkflowDomain.ValidatePlan(
            ProcessWorkflowDomain.FromDockerDefinition(request.Workflow), paths);
        foreach (ProcessWorkflowNode step in plan.Nodes)
        {
            if (step.Node is { } node)
            {
                string project = paths.Require(Path.Combine(paths.WorkspaceDirectory, node.Project));
                await NodeProcessAdapter.VerifyInputsAsync(node, project, paths, token);
            }
            else if (step.DotNet is { } dotnet)
            {
                await DotNetProcessAdapter.VerifyInputsAsync(dotnet, paths, token);
            }
        }

        byte[] frame = NativeProcessInput.EncodeDockerSubmission(plan);
        if (frame.Length > WorkflowManifestPreparation.MaximumBytes)
        {
            throw new InvalidDataException("Docker process frame exceeds 1 MiB.");
        }

        string workspace = paths.WorkspaceDirectory;
        string directory = WorkspaceRelativePath(workspace, request.ManifestBase);
        if (!WorkflowPlanner.PathComparer.Equals(paths.Require(directory), directory))
        {
            throw new ApplicationRefusal("path_not_allowed", "Manifest base must not traverse a redirected directory.");
        }

        string results = string.IsNullOrWhiteSpace(request.ResultsDirectory)
            ? throw new ArgumentException("A Host results directory is required.")
            : paths.Require(Path.IsPathFullyQualified(request.ResultsDirectory)
                ? request.ResultsDirectory
                : WorkspaceRelativePath(workspace, request.ResultsDirectory));
        string digest = Convert.ToHexStringLower(SHA256.HashData(frame));
        string name = ".cmwf-process-" + digest + ".capnp";
        string destination = Path.Combine(directory, name);
        if (WorkflowLedgerPath.InBinaryMetadata(workspace, destination) || WorkflowLedgerPath.InBinaryMetadata(workspace, results))
        {
            throw new ApplicationRefusal("path_not_allowed", "Submission and results paths must be outside execution metadata.");
        }

        await OperationArtifactFile.PublishManifestAsync(workspace, directory, name, frame, digest, token);
        return new WorkflowManifestPreparationReceipt(1, destination, digest, results);
    }, ct);
}
