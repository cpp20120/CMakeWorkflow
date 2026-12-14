using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Scripting;
using static CMakeWorkflow.IntegrationTests.Support.TestHarness;

namespace CMakeWorkflow.IntegrationTests.Execution;

internal static class DotNetWorkflowAuthoringTests
{
    internal static void Run()
    {
        Workflow workflow = Scripting.Workflow.Define("dotnet-authoring", ".");
        DotNetExecutionSpec restoreSpec =
            new("src/CMakeWorkflow/CMakeWorkflow.csproj", new string('a', 64), DotNetOperationKind.Restore)
            {
                LockedRestore = true,
                Offline = true,
                Inputs = [new NodeExecutionInput("CMakeWorkflow.slnx", new string('b', 64))]
            };
        DotNetOperationRef restore = workflow.DotNet(new("restore", restoreSpec));
        DotNetExecutionSpec buildSpec =
            new("src/CMakeWorkflow/CMakeWorkflow.csproj", new string('a', 64), DotNetOperationKind.Build)
            {
                Configuration = "Release",
                Framework = "net10.0",
                Inputs = restoreSpec.Inputs,
                Artifacts = [new NodeExecutionArtifact("host", "@run/publish")]
            };
        DotNetOperationRef build = workflow.DotNet(new("build", buildSpec), [restore]);

        WorkflowManifest manifest = workflow.ComposeDotNet([build]);
        DotNetWorkflowDefinition definition = manifest.ToDotNetDefinition();
        Check(definition.Domain == "process" && definition.SchemaVersion == 1 && definition.Nodes.Length == 2,
            "Typed .NET composition omitted the process domain or dependency closure.");
        Check(definition.Nodes[0].Id == "build" && definition.Nodes[0].Dependencies.SequenceEqual(["restore"]) &&
              definition.Nodes[0].DotNet.Project == restoreSpec.Project &&
              definition.Nodes[0].DotNet.Framework == "net10.0",
            "Typed .NET composition changed project identity, framework selection, or prerequisite edges.");
        Check(definition.Nodes[1].Id == "restore" && definition.Nodes[1].DotNet.LockedRestore &&
              definition.Nodes[1].DotNet.ToolchainLock == new string('a', 64),
            "Typed .NET composition changed the SDK lock or restore policy.");

        bool rejected = false;
        try
        {
            _ = workflow.ComposeDotNet([build, workflow.DotNet(new("build", buildSpec))]);
        }
        catch (ArgumentException)
        {
            rejected = true;
        }

        Check(rejected, "Typed .NET composition accepted conflicting duplicate node identities.");
        Pass(nameof(DotNetWorkflowAuthoringTests));
    }
}