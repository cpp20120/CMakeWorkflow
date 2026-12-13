using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.IntegrationTests.Support;

namespace CMakeWorkflow.IntegrationTests.Execution;

internal static class DotNetProjectModelTests
{
    internal static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "cmwf-dotnet-model-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(root);
        try
        {
            // The worker is built with the repository SDK, and SDK resolution starts in this temporary workspace.
            File.Copy(Path.Combine(TestHarness.Root, "global.json"), Path.Combine(root, "global.json"));
            await File.WriteAllTextAsync(Path.Combine(root, "A.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"B.fsproj\" Condition=\"'$(Configuration)' == 'Debug'\" /></ItemGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(root, "B.fsproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net9.0;net10.0</TargetFrameworks></PropertyGroup><ItemGroup><PackageReference Include=\"Contoso.Fake\" Version=\"1.2.3\" Condition=\"'$(Configuration)' == 'Debug'\" /></ItemGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(root, "solution.slnx"), "<Solution />");
            _ = Directory.CreateDirectory(Path.Combine(root, "obj"));
            await File.WriteAllTextAsync(Path.Combine(root, "obj", "Generated.csproj"), "<Project />");

            EcosystemWorkspace workspace = new(Guid.NewGuid(), root);
            DotNetEcosystemProvider provider = new();
            EcosystemDiscovery discovery = new EcosystemProviders(provider).Discover(workspace, CancellationToken.None);
            Check(discovery.Projects.Length == 2 && discovery.Projects.Select(project => project.Manifest)
                .SequenceEqual(["A.csproj", "B.fsproj"]), "Static discovery must find all supported project formats deterministically and skip obj.");
            Check(discovery.Projects.Select(project => project.Id.Directory).Distinct(StringComparer.Ordinal).Count() == 1 &&
                discovery.Projects.Select(project => project.Id.ProjectFile).Distinct(StringComparer.Ordinal).Count() == 2,
                "Project identity must preserve the project directory and distinguish project files in it.");

            DotNetProjectInspection staticResult = await provider.InspectAsync(workspace, new DotNetProjectQuery(), "must-not-run");
            Check(!staticResult.EvaluationAuthorized && !staticResult.EvaluationCompleted && staticResult.Projects.Length == 2,
                "Project inspection must remain static unless the query explicitly authorizes evaluation.");
            DotNetProjectInspection missingSdk = await provider.InspectAsync(workspace, new DotNetProjectQuery(AuthorizeEvaluation: true));
            Check(missingSdk.EvaluationAuthorized && !missingSdk.EvaluationCompleted &&
                missingSdk.Diagnostics.Any(item => item.Code == "sdk-unavailable"),
                "Authorized evaluation without an admitted SDK must report missing evidence.");
            string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            Dictionary<string, string> childEnvironment = new(StringComparer.Ordinal)
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? string.Empty
            };
            if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { } dotnetRoot)
            {
                childEnvironment["DOTNET_ROOT"] = dotnetRoot;
            }
            DotNetProjectInspection evaluated = await provider.InspectAsync(workspace,
                new DotNetProjectQuery(Project: "A.csproj", AuthorizeEvaluation: true) { Configuration = "Debug" }, dotnet,
                childEnvironment, CancellationToken.None);
            Check(evaluated.EvaluationCompleted && evaluated.Projects.Any(project => project.ProjectPath == "A.csproj") &&
                evaluated.Projects.Any(project => project.ProjectPath == "B.fsproj" && project.EvaluatedProperties["TargetFramework"] == "net9.0") &&
                evaluated.Projects.Any(project => project.ProjectPath == "B.fsproj" && project.EvaluatedProperties["TargetFramework"] == "net10.0") &&
                evaluated.GraphEdges.Length >= 2 && evaluated.Projects.Single(project => project.ProjectPath == "B.fsproj" &&
                    project.EvaluatedProperties["TargetFramework"] == "net10.0").PackageReferences.Any(item => item.Include == "Contoso.Fake"),
                "Authorized ProjectGraph evaluation must preserve conditional references, package items, and multi-target inner builds. " +
                "Completed=" + evaluated.EvaluationCompleted + "; diagnostics=" + string.Join(" | ", evaluated.Diagnostics.Select(item => item.Code + ": " + item.Message)) +
                "; projects=" + string.Join(" | ", evaluated.Projects.Select(item => item.ProjectPath + " [" + string.Join(",", item.EvaluatedProperties.Select(property => property.Key + "=" + property.Value)) + "]")));
            Console.WriteLine(".NET project model discovery and evaluation authorization checks passed.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
