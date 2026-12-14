using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Planning;

namespace CMakeWorkflow.CMake.Reporting;

// Shared by CLI formatting and Host RPC. These methods do not execute processes,
// acquire execution leases, create queries/results, or change recovery state.
public static class WorkflowQueries
{
    public static WorkflowPlanView PlanView(WorkflowPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new(1, plan.File, plan.ManifestHash,
            !plan.Nodes.Any(n => n.Diagnostics.Any(d => d.Severity == "Error")),
            [
                .. plan.Nodes.Select(n => new WorkflowPlanNodeView(n.Definition.Id, n.Definition.Kind,
                    n.Target.Target, n.Target.BuildDirectory, n.Target.Configuration, [.. n.Dependencies],
                    n.Observed.State, [.. n.Diagnostics], [.. n.Definition.Resources], n.Definition.Exclusive,
                    [.. n.Definition.Inputs], [.. n.Definition.Outputs], n.Definition.Constraints))
            ]);
    }

    public static Task<WorkflowReportSnapshot> ReportAsync(string directory, CancellationToken ct,
        Action<string>? readGuard = null) => WorkflowReportReader.ReportAsync(directory, ct, readGuard);

    public static WorkflowReportSnapshot ReportFromBytes(string directory, byte[] bytes) =>
        WorkflowReportReader.ReportFromBytes(directory, bytes);

    public static async Task<TargetResolutionView> ResolveAsync(string buildDirectory, string target,
        string? configuration, CancellationToken ct, Action<string>? readGuard = null)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new ArgumentException("Target is required.");
        }

        BuiltArtifact artifact =
            await CMakeFileApi.ResolveExecutableAsync(new(buildDirectory, target, configuration), ct, readGuard);
        return new(1, artifact.TargetRef.BuildDirectory, artifact.TargetRef.Target, artifact.TargetRef.Configuration,
            artifact.ExecutablePath);
    }
}