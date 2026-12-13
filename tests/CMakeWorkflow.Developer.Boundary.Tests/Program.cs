using System.Runtime.CompilerServices;
using CMakeWorkflow.Client;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Recipes;
using CMakeWorkflow.CMake.Quality;
using System.Reflection;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Developer;
using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.Host.Workflows;

Assembly developer = typeof(DeveloperLifecycle).Assembly;
Assembly hosting = typeof(LocalDeveloperHost).Assembly;
Assembly administration = typeof(LocalWorkspaceAdministration).Assembly;
Assembly ledger = typeof(DurableAcceptanceStore).Assembly;
RequireOwner(developer, "CMakeWorkflow.Developer");
Assembly projectModel = typeof(CMakeInspection).Assembly;
RequireOwner(projectModel, "CMakeWorkflow.CMake.ProjectModel");
RequireOwner(typeof(CMakeSourceFiles).Assembly, "CMakeWorkflow.CMake.ProjectModel");
RequireOwner(typeof(BuildTreeOwnership).Assembly, "CMakeWorkflow.CMake.ProjectModel");
RequireOwner(typeof(SdkDescriptor).Assembly, "CMakeWorkflow.CMake.ProjectModel");
RequireOwner(typeof(WorkflowToolchainProvider).Assembly, "CMakeWorkflow.CMake.ProjectModel");
RequireOwner(typeof(WindowsWorkflowToolchainProvider).Assembly, "CMakeWorkflow.CMake.ProjectModel");
VerifyClosure(projectModel, [
    "CMakeWorkflow", "CMakeWorkflow.CMake", "CMakeWorkflow.Host", "CMakeWorkflow.Hosting",
    "CMakeWorkflow.Developer", "CMakeWorkflow.Workspace.Administration", "CMakeWorkflow.Operations.Persistence",
    "CMakeWorkflow.Profiling", "CMakeWorkflow.Campaigns", "StreamJsonRpc"
]);
Assembly authoring = typeof(WorkflowPlanner).Assembly;
Assembly sourceTools = typeof(SourceFormatting).Assembly;
RequireOwner(authoring, "CMakeWorkflow.CMake.Authoring");
RequireOwner(typeof(WorkflowPlan).Assembly, "CMakeWorkflow.CMake.Authoring");
RequireOwner(typeof(BenchmarkWorkflowBuilder).Assembly, "CMakeWorkflow.CMake.Authoring");
RequireOwner(sourceTools, "CMakeWorkflow.CMake.SourceTools");
RequireOwner(typeof(WorkflowReport).Assembly, "CMakeWorkflow.Execution.Evidence");
RequireOwner(typeof(WorkflowDocument).Assembly, "CMakeWorkflow.Contracts");
RequireOwner(typeof(CMakeWorkflowClient).Assembly, "CMakeWorkflow.Client");
HashSet<string> sourceToolFriends = sourceTools.GetCustomAttributes<InternalsVisibleToAttribute>()
    .Select(attribute => attribute.AssemblyName).ToHashSet(StringComparer.Ordinal);
if (!sourceToolFriends.SetEquals(["CMakeWorkflow.CMake", "CMakeWorkflow.Developer"]))
{
    throw new InvalidDataException("SourceTools must grant internals only to the executor and Developer.");
}

RequireOwner(typeof(FormatRequest).Assembly, "CMakeWorkflow.CMake.SourceTools");
foreach (Assembly module in new[] { authoring, sourceTools })
{
    VerifyClosure(module, [
        "CMakeWorkflow", "CMakeWorkflow.CMake", "CMakeWorkflow.Host", "CMakeWorkflow.Hosting",
        "CMakeWorkflow.Developer", "CMakeWorkflow.Workspace.Administration", "CMakeWorkflow.Operations.Persistence",
        "CMakeWorkflow.Profiling", "CMakeWorkflow.Campaigns", "StreamJsonRpc"
    ]);
}

RequireOwner(hosting, "CMakeWorkflow.Hosting");
RequireOwner(administration, "CMakeWorkflow.Workspace.Administration");
RequireOwner(ledger, "CMakeWorkflow.Operations.Persistence");
RequireOwner(typeof(WorkflowStorageFormats).Assembly, "CMakeWorkflow.Operations.Persistence");
VerifyClosure(developer, [
    "CMakeWorkflow", "CMakeWorkflow.CMake", "CMakeWorkflow.Host", "CMakeWorkflow.Hosting",
    "CMakeWorkflow.Workspace.Administration", "CMakeWorkflow.Operations.Persistence", "CMakeWorkflow.Storage.Documents",
    "CMakeWorkflow.Pipelines.Persistence",
    "CMakeWorkflow.History", "CMakeWorkflow.Campaigns", "CMakeWorkflow.Campaigns.Evidence",
    "CMakeWorkflow.Profiling", "CMakeWorkflow.Sources"
]);
VerifyNoDirectRpc(developer);
VerifyClosure(hosting, ["CMakeWorkflow", "CMakeWorkflow.Developer", "CMakeWorkflow.Workspace.Administration"]);
VerifyClosure(administration, [
    "CMakeWorkflow", "CMakeWorkflow.Developer", "CMakeWorkflow.Hosting",
    "CMakeWorkflow.Host"
]);
VerifyNoDirectRpc(administration);
VerifyClosure(ledger, [
    "CMakeWorkflow", "CMakeWorkflow.Host", "CMakeWorkflow.Hosting", "CMakeWorkflow.Developer",
    "CMakeWorkflow.Workspace.Administration", "CMakeWorkflow.Profiling", "CMakeWorkflow.Campaigns", "StreamJsonRpc"
]);
Console.WriteLine("Developer, local hosting and workspace administration assembly boundaries passed.");
Console.WriteLine("SourceTools friend boundary and SDK/evidence ownership passed.");

static void RequireOwner(Assembly assembly, string expected)
{
    if (assembly.GetName().Name != expected)
    {
        throw new InvalidDataException($"Expected assembly owner {expected}, found {assembly.GetName().Name}.");
    }
}

// The Client SDK owns the transport dependency. No other module in the
// administration closure may reference StreamJsonRpc directly.
static void VerifyNoDirectRpc(Assembly root)
{
    HashSet<string> visited = new(StringComparer.Ordinal);
    Queue<Assembly> pending = new();
    pending.Enqueue(root);
    while (pending.TryDequeue(out Assembly? assembly))
    {
        foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
        {
            if (reference.Name is not { } name)
            {
                continue;
            }

            if (name == "StreamJsonRpc" && assembly.GetName().Name != "CMakeWorkflow.Client")
            {
                throw new InvalidDataException(
                    $"Unexpected RPC transport dependency: {assembly.GetName().Name} -> {name}.");
            }

            if (name.StartsWith("CMakeWorkflow.", StringComparison.Ordinal) && visited.Add(name))
            {
                pending.Enqueue(Assembly.Load(reference));
            }
        }
    }
}

static void VerifyClosure(Assembly root, string[] forbidden)
{
    HashSet<string> visited = new(StringComparer.Ordinal);
    Queue<Assembly> pending = new();
    pending.Enqueue(root);
    while (pending.TryDequeue(out Assembly? assembly))
    {
        foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
        {
            if (reference.Name is not { } name)
            {
                continue;
            }

            if (forbidden.Contains(name, StringComparer.Ordinal))
            {
                throw new InvalidDataException(
                    $"{root.GetName().Name} reaches forbidden assembly: {assembly.GetName().Name} -> {name}.");
            }

            if (name.StartsWith("CMakeWorkflow.", StringComparison.Ordinal) && visited.Add(name))
            {
                pending.Enqueue(Assembly.Load(reference));
            }
        }
    }
}