using System.Text.Json.Nodes;
using static CMakeWorkflow.IntegrationTests.Support.TestHarness;

namespace CMakeWorkflow.IntegrationTests.Execution;

internal static class DotNetBuildOutput
{
    internal static string Resolve(string workspace, string project, string lockSha, Dictionary<string, string> environment,
        string? platform = null)
    {
        string[] platformOptions = platform is null ? [] : ["--platform", platform];
        JsonObject inspection = J(Command(Cli,
            ["workflow", "dotnet", "inspect", workspace, project, "--lock", lockSha, "--evaluate",
                "--configuration", "Release", "--framework", "net10.0", .. platformOptions],
            timeoutSeconds: 180, environment: environment).StandardOutput);
        return ReadTargetPath(workspace, project, inspection);
    }

    internal static string ReadTargetPath(string workspace, string project, JsonObject inspection)
    {
        Check(inspection["evaluationCompleted"]?.GetValue<bool>() == true,
            "MSBuild could not evaluate the build output for " + project + ". " + inspection.ToJsonString());
        JsonNode? summary = inspection["projects"]!.AsArray().Single(item => S(item?["projectPath"]) == project);
        string full = S(summary?["evaluatedProperties"]?["TargetPath"]);
        Check(Path.IsPathFullyQualified(full), "MSBuild did not return an absolute TargetPath for " + project + ".");
        string relative = Path.GetRelativePath(workspace, full).Replace('\\', '/');
        Check(!Path.IsPathRooted(relative) && !relative.StartsWith("../", StringComparison.Ordinal) &&
              relative is not ("." or "..") && File.Exists(full),
            "The evaluated TargetPath is missing or outside the Workspace for " + project + ". " + full);
        return relative;
    }
}
