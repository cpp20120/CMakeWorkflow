using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Contracts.History;
using System.Security.Cryptography;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Host.History;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Sessions;

public sealed partial class DoctorSession
{
    public Task<WorkflowPreflightResult> WorkflowPreflightAsync(WorkflowPreflightRequest request,
        CancellationToken cancellationToken) => ReadAsync(request, async (paths, ct) =>
    {
        if (request.Jobs < 1)
        {
            throw new ApplicationRefusal("invalid_argument", "jobs must be positive.");
        }

        if (request.ManifestSha256 is not { Length: 64 } || !request.ManifestSha256.All(Uri.IsHexDigit))
        {
            throw new ApplicationRefusal("invalid_argument", "ManifestSha256 must be a SHA-256 hex digest.");
        }

        (HistoryPolicyMode historyMode, string? historyDatabase) =
            WorkflowHistoryPolicy.Normalize(request.HistoryPolicy, paths);
        string manifest = paths.Require(request.Manifest);
        string results = paths.Require(request.ResultsDirectory);
        paths.Read(manifest);
        byte[] bytes = await File.ReadAllBytesAsync(manifest, ct);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(digest, request.ManifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApplicationRefusal("manifest_changed", "Manifest bytes differ from the expected SHA-256.");
        }

        // The planner consumes the verified bytes instead of reopening the file.
        // Read guards on referenced inputs/contexts are identical to workflow/plan.
        string[] selection = WorkflowNodeSelection.Normalize(request.Only);
        WorkflowPlan loaded = await WorkflowPlanner.LoadSnapshotAsync(manifest, bytes, selection, null, ct, paths.Read);
        _ = await CompilerCacheProfile.ResolveAsync(loaded, ct);
        if (loaded.Nodes.Any(node => node.VariantBinding?.KitLockSha256 is not null))
        {
            IReadOnlyDictionary<string, WorkflowToolchainRuntime> tools;
            try
            {
                tools = await WorkflowToolchainAdmission.ResolveAsync(loaded,
                    durableExecutions?.InspectionToolchains ?? HostWorkflowServices.Default.InspectionToolchains, ct);
            }
            catch (PlatformNotSupportedException error)
            {
                throw new ApplicationRefusal("unsupported_kit_host", error.Message);
            }

            foreach ((string tree, WorkflowToolchainRuntime runtime) in tools)
            {
                WorkflowToolchainAdmission.ValidateBuildTree(tree, runtime);
            }
        }

        WorkflowPlanView plan = WorkflowQueries.PlanView(loaded);
        return new WorkflowPreflightResult(1, manifest, digest, request.Jobs, results, plan.Valid,
        [
            .. plan.Nodes.Select(node => new WorkflowPreflightNode(node.Id, node.Kind, node.Target,
                node.BuildDirectory, node.Configuration, [.. node.Dependencies],
                [.. node.Resources], node.Exclusive, node.ObservedState,
                [.. node.Diagnostics.Select(d => new WorkflowPreflightDiagnostic(d.Severity, d.Message))]))
        ])
        {
            Only = selection.Length == 0 ? null : selection,
            HistoryPolicy = request.HistoryPolicy is null
                ? null
                : new(historyMode, historyMode == HistoryPolicyMode.ExplicitDatabase ? historyDatabase : null)
        };
    }, cancellationToken);
}