using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Sources;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Host.Sessions;

public sealed partial class DoctorSession
{
    /// <summary>Checks the staged experiment and plans, installs or verifies its pinned dependencies.</summary>
    public Task<ExperimentDependencyResult> ExperimentDependenciesAsync(ExperimentDependencyRequest request,
        CancellationToken ct) => ApplicationCallAsync(request, async (paths, token) =>
    {
        if (!OperatingSystem.IsLinux() || !IsStageHash(request.ExperimentId) ||
            !IsStageHash(request.SourceSnapshotId) ||
            !IsStageHash(request.ManifestSha256) || (request.VerifyInstalled && request.ApprovalSha256 is not null))
        {
            throw new ArgumentException("Invalid experiment dependency request.");
        }

        ManagedEnvironmentLocks.RequireDigest(request.PlanSha256);
        if (request.ApprovalSha256 is { } approval &&
            !string.Equals(approval, request.PlanSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The dependency approval SHA-256 differs from the approved experiment plan.");
        }

        string stage = Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "experiments", request.ExperimentId);
        string manifest =
            RequireStagePath(paths, Path.Combine(stage, request.Binary ? "workflow.capnp" : "workflow.json"));
        string source = RequireStagePath(paths, Path.Combine(stage, "source"));
        string binding = RequireStagePath(paths, Path.Combine(stage, "source.sha256"));
        paths.Read(manifest);
        paths.Read(binding);
        byte[] workflowBytes = await File.ReadAllBytesAsync(manifest, token);
        if (Convert.ToHexString(SHA256.HashData(workflowBytes)) != request.ManifestSha256 ||
            await File.ReadAllTextAsync(binding, token) != request.SourceSnapshotId)
        {
            throw new InvalidDataException("Staged experiment identity differs from the dependency request.");
        }

        LoreSnapshotStore lore = new(SourceStorePaths.ForWorkspace(paths.WorkspaceDirectory));
        SnapshotManifest snapshot = await lore.InspectAsync(request.SourceSnapshotId, token);
        await WorkflowSourceSnapshotExecution.VerifyExistingMaterializationAsync(snapshot, source, token);
        VcpkgProjectPlan plan =
            await VcpkgProjects.PlanSnapshotAsync(source, request.Commit, request.SourceSnapshotId, token);
        WorkflowDocument workflow = request.Binary
            ? VerifyFrame(workflowBytes, request.ManifestSha256)
            : JsonSerializer.Deserialize(workflowBytes, WorkflowJson.Default.WorkflowDocument)
              ?? throw new InvalidDataException("Missing staged workflow.");
        if (workflow.Contexts.Count != 1 ||
            workflow.Contexts.Values.Single().Toolchain is not
            { EnvironmentProfileId: "linux-managed-clang" } tooling ||
            tooling.VcpkgProjectSha256 != request.PlanSha256 || tooling.EnvironmentLockSha256 is not { } environment)
        {
            throw new InvalidDataException(
                "Staged workflow does not bind the approved dependency and environment plan.");
        }

        if (request.Binary)
        {
            _ = await ManagedEnvironmentLocks.ReadBinaryAsync(environment, token);
            plan = plan with { EnvironmentSha256 = environment };
        }

        byte[] bytes = request.Binary ? BinaryVcpkgPlan.Encode(plan) : VcpkgProjects.Serialize(plan);
        if ((request.Binary ? BinaryVcpkgPlan.Identity(bytes) : ManagedEnvironmentLocks.Hash(bytes)) !=
            request.PlanSha256 ||
            environment != plan.EnvironmentSha256)
        {
            throw new InvalidDataException("The dependency plan differs from the staged manifest.");
        }

        if (request.ApprovalSha256 is not null)
        {
            if (request.Binary)
            {
                await VcpkgProjects.InstallBinaryAsync(plan, request.PlanSha256, source, token);
            }
            else
            {
                await VcpkgProjects.InstallAsync(plan, request.PlanSha256, source, token);
            }
        }

        ManagedVcpkgInstallation? installed = request.VerifyInstalled || request.ApprovalSha256 is not null
            ? await VcpkgProjects.ResolveAsync(request.PlanSha256, request.SourceSnapshotId, source, token)
            : null;
        return request.Binary && installed is { BinaryReceiptIdentity: null }
            ? throw new InvalidDataException("The approved native dependency plan has no native receipt.")
            : new ExperimentDependencyResult(request.PlanSha256,
                Encoding.UTF8.GetString(request.Binary ? VcpkgProjects.Serialize(plan) : bytes),
                installed?.PackageTreeSha256)
            {
                DownloadTreeSha256 = installed?.DownloadTreeSha256,
                BinaryPlan = request.Binary ? (ReadOnlyMemory<byte>)bytes : null,
                ReceiptIdentity = installed?.BinaryReceiptIdentity
            };
    }, ct);
}