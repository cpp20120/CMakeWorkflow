using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.CMake.Recipes;

internal static class ProfileWorkflowNodes
{
    internal static WorkflowNode ProfileNode(string id, string buildId, string after,
        IReadOnlyList<string> arguments, double seconds, string timeout, string backend, string mode) =>
        new()
        {
            Id = id,
            Kind = "profile",
            From = buildId,
            DependsOn = [after],
            Arguments = [.. arguments],
            TimeoutSeconds = seconds + 180,
            Exclusive = true,
            Resources = ["measurement-host"],
            Options = new Dictionary<string, string>
            {
                ["backend"] = backend,
                ["mode"] = mode,
                ["captureTimeoutSeconds"] = timeout
            }
        };
}
