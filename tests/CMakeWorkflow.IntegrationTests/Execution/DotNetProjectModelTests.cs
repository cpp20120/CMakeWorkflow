using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core;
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
            await File.WriteAllTextAsync(Path.Combine(root, "A.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"B.fsproj\" Condition=\"'$(Configuration)' == 'Debug'\" /></ItemGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(root, "B.fsproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net9.0;net10.0</TargetFrameworks></PropertyGroup><ItemGroup><PackageReference Include=\"Contoso.Fake\" Version=\"1.2.3\" Condition=\"'$(Configuration)' == 'Debug'\" /></ItemGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(root, "solution.slnx"), "<Solution />");
            _ = Directory.CreateDirectory(Path.Combine(root, "obj"));
            await File.WriteAllTextAsync(Path.Combine(root, "obj", "Generated.csproj"), "<Project />");

            EcosystemWorkspace workspace = new(Guid.NewGuid(), root);
            DotNetEcosystemProvider provider = new();
            EcosystemDiscovery discovery = new EcosystemProviders(provider).Discover(workspace, CancellationToken.None);
            Check(discovery.Projects.Length == 2 && discovery.Projects.Select(project => project.Manifest)
                    .SequenceEqual(["A.csproj", "B.fsproj"]),
                "Static discovery must find all supported project formats deterministically and skip obj.");
            Check(discovery.Projects.Select(project => project.Id.Directory).Distinct(StringComparer.Ordinal).Count() ==
                  1 &&
                  discovery.Projects.Select(project => project.Id.ProjectFile).Distinct(StringComparer.Ordinal)
                      .Count() == 2,
                "Project identity must preserve the project directory and distinguish project files in it.");

            DotNetProjectInspection staticResult =
                await provider.InspectAsync(workspace, new DotNetProjectQuery(), "must-not-run");
            Check(
                !staticResult.EvaluationAuthorized && !staticResult.EvaluationCompleted &&
                staticResult.Projects.Length == 2,
                "Project inspection must remain static unless the query explicitly authorizes evaluation.");
            DotNetProjectInspection missingSdk =
                await provider.InspectAsync(workspace, new DotNetProjectQuery(AuthorizeEvaluation: true));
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

            await VerifyCaptureLimitsAsync(root, dotnet, childEnvironment);
            DotNetProjectInspection evaluated = await provider.InspectAsync(workspace,
                new DotNetProjectQuery(Project: "A.csproj", AuthorizeEvaluation: true) { Configuration = "Debug" },
                dotnet,
                childEnvironment, CancellationToken.None);
            Check(evaluated.EvaluationCompleted &&
                  evaluated.Projects.Any(project => project.ProjectPath == "A.csproj") &&
                  evaluated.Projects.Any(project =>
                      project.ProjectPath == "B.fsproj" &&
                      project.EvaluatedProperties["TargetFramework"] == "net9.0") &&
                  evaluated.Projects.Any(project =>
                      project.ProjectPath == "B.fsproj" &&
                      project.EvaluatedProperties["TargetFramework"] == "net10.0") &&
                  evaluated.GraphEdges.Length >= 2 && evaluated.Projects.Single(project =>
                          project.ProjectPath == "B.fsproj" &&
                          project.EvaluatedProperties["TargetFramework"] == "net10.0").PackageReferences
                      .Any(item => item.Include == "Contoso.Fake"),
                "Authorized ProjectGraph evaluation must preserve conditional references, package items, and multi-target inner builds. " +
                "Completed=" + evaluated.EvaluationCompleted + "; diagnostics=" + string.Join(" | ",
                    evaluated.Diagnostics.Select(item => item.Code + ": " + item.Message)) +
                "; projects=" + string.Join(" | ",
                    evaluated.Projects.Select(item => item.ProjectPath + " [" + string.Join(",",
                        item.EvaluatedProperties.Select(property => property.Key + "=" + property.Value)) + "]")));
            await VerifyParallelGraphAsync(Path.Combine(root, "parallel"), provider, dotnet, childEnvironment);
            await VerifySolutionsAsync(Path.Combine(root, "solutions"), provider, dotnet, childEnvironment);
            await VerifyEvaluationBoundariesAsync(root, provider, dotnet, childEnvironment);
            Console.WriteLine(".NET project model discovery, parallel graph, solution and confinement checks passed.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyCaptureLimitsAsync(string root, string dotnet,
        IReadOnlyDictionary<string, string> environment)
    {
        Dictionary<string, string?> processEnvironment =
            environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
        await RequireExceededAsync(["--version"], 1, 8192);
        await RequireExceededAsync(["exec", Path.Combine(root, "missing.dll")], 8192, 1);

        async Task RequireExceededAsync(string[] arguments, int stdoutBytes, int stderrBytes)
        {
            try
            {
                _ = await CommandExecution.RunBoundedAsync(dotnet, arguments, root, TimeSpan.FromSeconds(20),
                    processEnvironment,
                    stdoutBytes, stderrBytes, CancellationToken.None);
            }
            catch (InvalidDataException error) when (error.Message.Contains("capture limit", StringComparison.Ordinal))
            {
                return;
            }

            throw new InvalidOperationException(
                "Command execution published evidence after exceeding the configured output limit.");
        }
    }

    private static async Task VerifyParallelGraphAsync(string root, DotNetEcosystemProvider provider, string dotnet,
        IReadOnlyDictionary<string, string> environment)
    {
        const int branchCount = 24;
        string branches = Path.Combine(root, "Branches");
        string shared = Path.Combine(root, "Shared");
        _ = Directory.CreateDirectory(branches);
        _ = Directory.CreateDirectory(shared);

        await File.WriteAllTextAsync(Path.Combine(shared, "Leaf.csproj"), """
                                                                          <Project Sdk="Microsoft.NET.Sdk">
                                                                            <PropertyGroup><TargetFrameworks>net9.0;net10.0</TargetFrameworks></PropertyGroup>
                                                                            <Import Project="left.props" Condition="'$(Lane)' == 'left'" />
                                                                            <Import Project="right.props" Condition="'$(Lane)' == 'right'" />
                                                                          </Project>
                                                                          """);
        await File.WriteAllTextAsync(Path.Combine(shared, "left.props"), """
                                                                         <Project><ItemGroup><PackageReference Include="Contoso.Left" Version="1.0.0" /></ItemGroup></Project>
                                                                         """);
        await File.WriteAllTextAsync(Path.Combine(shared, "right.props"), """
                                                                          <Project><ItemGroup><PackageReference Include="Contoso.Right" Version="2.0.0" /></ItemGroup></Project>
                                                                          """);
        await WriteProjectAsync(Path.Combine(root, "Never.csproj"));

        StringBuilder references = new();
        for (int index = 0; index < branchCount; index++)
        {
            string branch = FormattableString.Invariant($"Branch{index:D2}.csproj");
            string lane = index % 2 == 0 ? "left" : "right";
            await WriteProjectAsync(Path.Combine(branches, branch), $"""
                                                                     <ItemGroup><ProjectReference Include="../Shared/Leaf.csproj" AdditionalProperties="Lane={lane}" /></ItemGroup>
                                                                     """);
            _ = references.AppendLine(CultureInfo.InvariantCulture, $"<ProjectReference Include=\"Branches/{branch}\" />");
        }

        await WriteProjectAsync(Path.Combine(root, "Entry.csproj"), $"""
                                                                     <ItemGroup>
                                                                       {references}
                                                                       <ProjectReference Include="Never.csproj" Condition="'$(IncludeOptional)' == 'true'" />
                                                                     </ItemGroup>
                                                                     """);

        EcosystemWorkspace workspace = new(Guid.NewGuid(), root);
        DotNetProjectQuery query = new("Entry.csproj", AuthorizeEvaluation: true)
        {
            Configuration = "Debug",
            GlobalProperties = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["IncludeOptional"] = "false",
                ["EvidenceProbe"] = "graph"
            }
        };
        DotNetProjectInspection graph = await InspectGraphAsync(provider, workspace, query, dotnet, environment);
        DotNetProjectSummary entry = graph.Projects.Single(project => project.ProjectPath == "Entry.csproj");
        DotNetProjectSummary[] branchNodes =
            [.. graph.Projects.Where(project => project.ProjectPath.StartsWith("Branches/", StringComparison.Ordinal))];
        DotNetProjectSummary[] leaves =
            [.. graph.Projects.Where(project => project.ProjectPath == "Shared/Leaf.csproj")];
        HashSet<string> branchIdentities =
            branchNodes.Select(project => project.Identity).ToHashSet(StringComparer.Ordinal);
        Check(branchNodes.Length == branchCount && graph.Projects.Length == 1 + branchCount + leaves.Length &&
              graph.GraphEdges.Count(edge => edge.From == entry.Identity && branchIdentities.Contains(edge.To)) ==
              branchCount,
            "The wide graph lost a branch or admitted the conditional project.");

        foreach (string lane in new[] { "left", "right" })
        {
            DotNetProjectSummary[] variants =
                [.. leaves.Where(project => project.GlobalProperties.GetValueOrDefault("lane") == lane)];
            string expectedPackage = lane == "left" ? "Contoso.Left" : "Contoso.Right";
            string otherLane = lane == "left" ? "right" : "left";
            Check(variants.Length == 3 && variants.Count(project => project.IsOuterBuild) == 1 &&
                  variants.Where(project => !project.IsOuterBuild)
                      .Select(project => project.EvaluatedProperties["TargetFramework"])
                      .Order(StringComparer.Ordinal).SequenceEqual(["net10.0", "net9.0"]) &&
                  variants.All(project => project.ImportedProjects.Contains($"Shared/{lane}.props") &&
                                          !project.ImportedProjects.Contains($"Shared/{otherLane}.props") &&
                                          project.PackageReferences.Any(item => item.Include == expectedPackage)),
                $"MSBuild lost or misattributed the {lane} diamond's outer build, inner builds, imports or package items.");

            DotNetProjectSummary[] laneBranches =
            [
                .. branchNodes.Where(branch => branch.ProjectReferences.Any(reference =>
                    reference.Metadata.GetValueOrDefault("AdditionalProperties") == "Lane=" + lane))
            ];
            HashSet<string> expectedLeaves =
                variants.Select(project => project.Identity).ToHashSet(StringComparer.Ordinal);
            HashSet<string> otherLeaves = leaves.Select(project => project.Identity)
                .Except(expectedLeaves, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            Check(laneBranches.Length == branchCount / 2,
                $"The wide graph lost ProjectReference metadata for the {lane} branches.");
            foreach (DotNetProjectSummary branch in laneBranches)
            {
                Check(graph.GraphEdges.Any(edge => edge.From == branch.Identity && expectedLeaves.Contains(edge.To)) &&
                      !graph.GraphEdges.Any(edge => edge.From == branch.Identity && otherLeaves.Contains(edge.To)),
                    $"A {lane} branch points to the wrong shared project instance.");
            }
        }

        string[] identities = [.. graph.Projects.Select(project => project.Identity)];
        Check(identities.Distinct(StringComparer.Ordinal).Count() == graph.Projects.Length &&
              identities.SequenceEqual(identities.Order(StringComparer.Ordinal)) &&
              identities.All(identity =>
                  !Uri.UnescapeDataString(identity).Contains(root, StringComparison.OrdinalIgnoreCase)) &&
              graph.GraphEdges.SequenceEqual(graph.GraphEdges.OrderBy(edge => edge.From, StringComparer.Ordinal)
                  .ThenBy(edge => edge.To, StringComparer.Ordinal)),
            "Graph nodes and edges must be ordered by their complete, unique, Workspace-relative identities.");

        byte[] expected =
            JsonSerializer.SerializeToUtf8Bytes(graph, DotNetProjectModelTestJson.Default.DotNetProjectInspection);
        DotNetProjectInspection repeated = await InspectGraphAsync(provider, workspace, query, dotnet, environment);
        DotNetProjectInspection equivalent = await InspectGraphAsync(provider, workspace, query with
        {
            GlobalProperties = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["evidencePROBE"] = "graph",
                ["includeOPTIONAL"] = "false"
            }
        }, dotnet, environment);
        Check(expected.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(repeated,
                  DotNetProjectModelTestJson.Default.DotNetProjectInspection)) &&
              expected.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(equivalent,
                  DotNetProjectModelTestJson.Default.DotNetProjectInspection)),
            "Repeated processes or an equivalent spelling of MSBuild global properties changed the serialized graph.");
    }

    private static async Task VerifySolutionsAsync(string root, DotNetEcosystemProvider provider, string dotnet,
        IReadOnlyDictionary<string, string> environment)
    {
        string filterDirectory = Path.Combine(root, "filters");
        _ = Directory.CreateDirectory(filterDirectory);
        await WriteProjectAsync(Path.Combine(root, "Entry.csproj"));
        await WriteProjectAsync(Path.Combine(root, "Optional.csproj"));
        await File.WriteAllTextAsync(Path.Combine(root, "Build.sln"), """
                                                                      Microsoft Visual Studio Solution File, Format Version 12.00
                                                                      # Visual Studio Version 17
                                                                      Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Entry", "Entry.csproj", "{0F33CA52-FED7-49DE-A903-C00FE8E2EFAD}"
                                                                      EndProject
                                                                      Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Optional", "Optional.csproj", "{F178CDA8-5BB2-4FEE-B56A-A6FEA6A1DEE6}"
                                                                      EndProject
                                                                      Global
                                                                          GlobalSection(SolutionConfigurationPlatforms) = preSolution
                                                                              Debug|x64 = Debug|x64
                                                                              Release|x64 = Release|x64
                                                                          EndGlobalSection
                                                                          GlobalSection(ProjectConfigurationPlatforms) = postSolution
                                                                              {0F33CA52-FED7-49DE-A903-C00FE8E2EFAD}.Debug|x64.ActiveCfg = Release|Any CPU
                                                                              {0F33CA52-FED7-49DE-A903-C00FE8E2EFAD}.Debug|x64.Build.0 = Release|Any CPU
                                                                              {0F33CA52-FED7-49DE-A903-C00FE8E2EFAD}.Release|x64.ActiveCfg = Release|Any CPU
                                                                              {0F33CA52-FED7-49DE-A903-C00FE8E2EFAD}.Release|x64.Build.0 = Release|Any CPU
                                                                              {F178CDA8-5BB2-4FEE-B56A-A6FEA6A1DEE6}.Debug|x64.ActiveCfg = Debug|Any CPU
                                                                              {F178CDA8-5BB2-4FEE-B56A-A6FEA6A1DEE6}.Release|x64.ActiveCfg = Release|Any CPU
                                                                              {F178CDA8-5BB2-4FEE-B56A-A6FEA6A1DEE6}.Release|x64.Build.0 = Release|Any CPU
                                                                          EndGlobalSection
                                                                      EndGlobal
                                                                      """ + "\n");
        await File.WriteAllTextAsync(Path.Combine(root, "Build.slnx"), """
                                                                       <Solution>
                                                                         <Project Path="Entry.csproj" />
                                                                         <Project Path="Optional.csproj" />
                                                                       </Solution>
                                                                       """);
        await File.WriteAllTextAsync(Path.Combine(filterDirectory, "OnlyEntry.slnf"), /*lang=json,strict*/ """
            { "solution": { "path": "../Build.sln", "projects": ["Entry.csproj"] } }
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Mixed.slnx"), """
                                                                       <Solution>
                                                                         <Project Path="Legacy.vcxproj" />
                                                                         <Project Path="Entry.csproj" />
                                                                       </Solution>
                                                                       """);
        await File.WriteAllTextAsync(Path.Combine(root, "Legacy.vcxproj"), "<Project />");

        EcosystemWorkspace workspace = new(Guid.NewGuid(), root);
        DotNetProjectQuery query = new("Build.sln", AuthorizeEvaluation: true)
        { Configuration = "Debug", Platform = "x64" };
        DotNetProjectInspection staticResult =
            await provider.InspectAsync(workspace, query with { AuthorizeEvaluation = false }, "must-not-run");
        Check(!staticResult.EvaluationAuthorized && staticResult.Projects.Select(project => project.ProjectPath)
                  .SequenceEqual(["Entry.csproj", "Optional.csproj"]) &&
              staticResult.SolutionProjects.Any(project =>
                  project.SolutionFile == "filters/OnlyEntry.slnf" && project.ProjectFile == "Entry.csproj") &&
              staticResult.Diagnostics.Any(diagnostic => diagnostic.Code == "unsupported-solution-project-type"),
            "Static solution and filter membership should be available without running MSBuild, including unsupported-type diagnostics.");

        DotNetProjectInspection debug = await InspectGraphAsync(provider, workspace, query, dotnet, environment);
        DotNetSolutionProject entry = debug.SolutionProjects.Single(project =>
            project.SolutionFile == "Build.sln" && project.ProjectFile == "Entry.csproj");
        DotNetSolutionProject optional = debug.SolutionProjects.Single(project =>
            project.SolutionFile == "Build.sln" && project.ProjectFile == "Optional.csproj");
        Check(entry.ConfigurationMappings["Debug|x64"] == "Release|Any CPU" &&
              optional.ConfigurationMappings["Debug|x64"] == "Debug|Any CPU" &&
              optional.ExcludedBuildConfigurations.SequenceEqual(["Debug|x64"]) && debug.Projects.Length == 1 &&
              debug.Projects[0].ProjectPath == "Entry.csproj" && debug.Projects[0].Configuration == "Release" &&
              debug.Projects[0].EvaluatedProperties["Platform"].Replace(" ", "", StringComparison.Ordinal) == "AnyCPU",
            "The solution graph must use the SDK's mapped configuration and platform and skip projects excluded from Build.0.");

        DotNetProjectInspection filtered = await InspectGraphAsync(provider, workspace,
            query with { Project = "filters/OnlyEntry.slnf", Configuration = "Release" }, dotnet, environment);
        Check(filtered.Projects.Single().ProjectPath == "Entry.csproj" &&
              filtered.SolutionProjects.Where(project => project.SolutionFile == "filters/OnlyEntry.slnf").Single()
                  .ProjectFile == "Entry.csproj",
            "An evaluated solution filter admitted a project outside its selection.");

        DotNetProjectInspection slnx = await InspectGraphAsync(provider, workspace,
            new("Build.slnx", AuthorizeEvaluation: true), dotnet, environment);
        Check(slnx.Projects.Select(project => project.ProjectPath).Order(StringComparer.Ordinal)
                  .SequenceEqual(["Entry.csproj", "Optional.csproj"]) &&
              slnx.SolutionProjects.Count(project => project.SolutionFile == "Build.slnx") == 2 &&
              slnx.Diagnostics.Any(diagnostic => diagnostic.Code == "unsupported-solution-project-type"),
            "The worker lost .slnx members or unsupported project diagnostics.");
    }

    private static async Task VerifyEvaluationBoundariesAsync(string parent, DotNetEcosystemProvider provider,
        string dotnet,
        IReadOnlyDictionary<string, string> environment)
    {
        string root = Path.Combine(parent, "confinement");
        _ = Directory.CreateDirectory(root);
        string outside = Path.Combine(parent, "Outside.csproj");
        await WriteProjectAsync(outside);
        await File.WriteAllTextAsync(Path.Combine(parent, "Outside.props"), "<Project />");
        await WriteProjectAsync(Path.Combine(root, "Escape.csproj"), """
                                                                     <ItemGroup><ProjectReference Include="../Outside.csproj" /></ItemGroup>
                                                                     """);
        await WriteProjectAsync(Path.Combine(root, "Import.csproj"), "<Import Project=\"../Outside.props\" />");

        EcosystemWorkspace workspace = new(Guid.NewGuid(), root);
        DotNetProjectInspection escape = await provider.InspectAsync(workspace,
            new("Escape.csproj", AuthorizeEvaluation: true), dotnet, environment);
        Check(!escape.EvaluationCompleted && escape.Projects.IsEmpty && escape.GraphEdges.IsEmpty &&
              escape.Diagnostics.Any(diagnostic =>
                  diagnostic.IsError &&
                  diagnostic.Message.Contains("escapes Workspace confinement", StringComparison.Ordinal)),
            "An external ProjectReference must not become an authorized graph node.");

        DotNetProjectInspection imports = await InspectGraphAsync(provider, workspace,
            new("Import.csproj", AuthorizeEvaluation: true), dotnet, environment);
        Check(imports.Diagnostics.Any(diagnostic =>
                  diagnostic.Code == "unconfined-project-import" && diagnostic.Path == "Import.csproj") &&
              imports.Projects.Single().ImportedProjects
                  .All(path => !path.Contains("Outside.props", StringComparison.Ordinal)),
            "An external import must be flagged as unverified, with no verified import path.");

        DotNetProjectInspection conflicting = await provider.InspectAsync(workspace,
            new("Import.csproj", AuthorizeEvaluation: true)
            {
                GlobalProperties = new Dictionary<string, string>(StringComparer.Ordinal)
                { ["Probe"] = "one", ["probe"] = "two" }
            }, dotnet, environment);
        Check(!conflicting.EvaluationCompleted && conflicting.Diagnostics.Any(diagnostic => diagnostic.IsError &&
                diagnostic.Message.Contains("case-insensitive MSBuild global property", StringComparison.Ordinal)),
            "Conflicting spellings of a case-insensitive property must not silently change evaluation.");

        if (!OperatingSystem.IsWindows())
        {
            _ = File.CreateSymbolicLink(Path.Combine(root, "Alias.csproj"), outside);
            await WriteProjectAsync(Path.Combine(root, "Link.csproj"), """
                                                                       <ItemGroup><ProjectReference Include="Alias.csproj" /></ItemGroup>
                                                                       """);
            DotNetProjectInspection link = await provider.InspectAsync(workspace,
                new("Link.csproj", AuthorizeEvaluation: true), dotnet, environment);
            Check(!link.EvaluationCompleted && link.Projects.IsEmpty && link.Diagnostics.Any(diagnostic =>
                    diagnostic.IsError && diagnostic.Message.Contains("filesystem link", StringComparison.Ordinal)),
                "A project reachable only through a filesystem link must not enter the evaluated graph.");
        }

        await WriteProjectAsync(Path.Combine(root, "CaseProbe.csproj"));
        string alternate = Path.Combine(root, "caseprobe.csproj");
        bool ignoreCase = File.Exists(alternate);
        if (!ignoreCase)
        {
            await WriteProjectAsync(alternate);
        }

        DotNetProjectInspection firstCase = await InspectGraphAsync(provider, workspace,
            new("CaseProbe.csproj", AuthorizeEvaluation: true), dotnet, environment);
        DotNetProjectInspection secondCase = await InspectGraphAsync(provider, workspace,
            new("caseprobe.csproj", AuthorizeEvaluation: true), dotnet, environment);
        Check(firstCase.Projects.Single().Identity == secondCase.Projects.Single().Identity == ignoreCase,
            "Graph identity must distinguish case only when the Workspace filesystem does.");
    }

    private static Task WriteProjectAsync(string path, string body = "") => File.WriteAllTextAsync(path, $"""
         <Project Sdk="Microsoft.NET.Sdk">
           <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
           {body}
         </Project>
         """);

    private static async Task<DotNetProjectInspection> InspectGraphAsync(DotNetEcosystemProvider provider,
        EcosystemWorkspace workspace,
        DotNetProjectQuery query, string dotnet, IReadOnlyDictionary<string, string> environment)
    {
        DotNetProjectInspection inspection = await provider.InspectAsync(workspace, query, dotnet, environment);
        Check(inspection.EvaluationCompleted, $"MSBuild evaluation failed for {query.Project}. " +
                                              string.Join(" | ",
                                                  inspection.Diagnostics.Select(diagnostic =>
                                                      diagnostic.Code + " " + diagnostic.Path + " " +
                                                      diagnostic.Message)));
        return inspection;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}

[JsonSerializable(typeof(DotNetProjectInspection))]
internal sealed partial class DotNetProjectModelTestJson : JsonSerializerContext;