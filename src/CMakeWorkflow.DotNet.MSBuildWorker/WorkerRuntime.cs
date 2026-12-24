using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace CMakeWorkflow.DotNet.MSBuildWorker;

internal static class WorkerRuntime
{
    private const int MaximumRequestBytes = 4 * 1024 * 1024;
    private const int MaximumResponseBytes = 64 * 1024 * 1024;
    private const int MaximumEntryProjects = 2048;
    private const int MaximumGraphProjects = 8192;

    private static readonly string[] Properties =
    [
        "MSBuildProjectFullPath", "MSBuildProjectName", "MSBuildProjectExtension", "MSBuildProjectDirectory",
        "MSBuildProjectExtensionsPath", "MSBuildProjectSdk", "TargetFramework", "TargetFrameworks", "RuntimeIdentifier",
        "RuntimeIdentifiers", "Configuration", "Platform", "OutputType", "AssemblyName", "TargetPath", "OutputPath", "BaseOutputPath",
        "IntermediateOutputPath", "BaseIntermediateOutputPath", "PublishDir", "PublishAot", "PublishTrimmed",
        "PublishSingleFile", "IsTestProject", "TargetFrameworkIdentifier", "TargetFrameworkVersion",
        "MSBuildAllProjects", "NuGetLockFilePath", "DirectoryPackagesPropsPath"
    ];

    internal static int Run(string requestPath, string sdkDirectory, TextWriter output, TextWriter error)
    {
        try
        {
            using FileStream requestStream = File.OpenRead(requestPath);
            if (requestStream.Length > MaximumRequestBytes)
            {
                throw new InvalidDataException("MSBuild worker request exceeds its size limit.");
            }

            DotNetMsBuildWorkerRequest request = JsonSerializer.Deserialize<DotNetMsBuildWorkerRequest>(requestStream)
                                                 ?? throw new InvalidDataException("MSBuild worker request was empty.");
            if (request.EntryProjects.Length > MaximumEntryProjects ||
                request.SolutionPaths.Length > MaximumEntryProjects)
            {
                throw new InvalidDataException("MSBuild worker requires a bounded list of projects and solutions.");
            }

            WorkerWorkspace workspace = new(request.WorkspaceRoot);
            DotNetMsBuildWorkerResponse response = Inspect(request, workspace, sdkDirectory);
            byte[] responseBytes = JsonSerializer.SerializeToUtf8Bytes(response);
            if (responseBytes.Length > MaximumResponseBytes)
            {
                throw new InvalidDataException("MSBuild worker response exceeds its size limit.");
            }

            output.Write(System.Text.Encoding.UTF8.GetString(responseBytes));
            return 0;
        }
        catch (Exception exception) when (IsEvaluationError(exception))
        {
            error.WriteLine(JsonSerializer.Serialize(new DotNetProjectDiagnostic("msbuild-worker-failed", string.Empty,
                Bound(exception.Message), IsError: true)));
            return 1;
        }
    }

    private static DotNetMsBuildWorkerResponse Inspect(DotNetMsBuildWorkerRequest request, WorkerWorkspace workspace,
        string sdkDirectory)
    {
        ImmutableArray<DotNetProjectDiagnostic>.Builder diagnostics =
            ImmutableArray.CreateBuilder<DotNetProjectDiagnostic>();
        ImmutableArray<DotNetSolutionProject>.Builder members = ImmutableArray.CreateBuilder<DotNetSolutionProject>();
        HashSet<string> invalidSolutions = new(workspace.PathComparer);
        string[] entries =
        [
            .. request.EntryProjects.Select(workspace.RequireFile).Distinct(workspace.PathComparer)
                .Order(StringComparer.Ordinal)
        ];
        foreach (string solution in request.SolutionPaths.Concat(entries.Where(WorkerSolutions.IsSolution))
                     .Distinct(workspace.PathComparer).Order(StringComparer.Ordinal))
        {
            if (!WorkerSolutions.Read(workspace, solution, members, diagnostics))
            {
                _ = invalidSolutions.Add(solution);
            }
        }

        bool complete = !entries.Any(invalidSolutions.Contains);
        ImmutableArray<DotNetProjectSummary> projects = [];
        ImmutableArray<DotNetProjectGraphEdge> edges = [];
        if (complete && entries.Length > 0)
        {
            try
            {
                (projects, edges) =
                    EvaluateGraph(workspace, entries, request.GlobalProperties, sdkDirectory, diagnostics);
            }
            catch (Exception exception) when (IsEvaluationError(exception))
            {
                IEnumerable<Exception> causes = exception is AggregateException aggregate
                    ? aggregate.Flatten().InnerExceptions
                    : [exception];
                foreach (Exception cause in causes.OrderBy(cause => cause.Message, StringComparer.Ordinal))
                {
                    diagnostics.Add(new("graph-evaluation-failed", string.Empty, Bound(cause.Message), IsError: true));
                }

                complete = false;
            }
        }

        return new(projects, edges, [
            .. diagnostics.Distinct().OrderBy(item => item.Path, StringComparer.Ordinal)
                .ThenBy(item => item.Code, StringComparer.Ordinal).ThenBy(item => item.Message, StringComparer.Ordinal)
        ])
        {
            EvaluationCompleted = complete,
            SolutionProjects =
            [
                .. members.OrderBy(item => item.SolutionFile, StringComparer.Ordinal)
                    .ThenBy(item => item.ProjectFile, StringComparer.Ordinal)
            ]
        };
    }

    private static (ImmutableArray<DotNetProjectSummary> Projects, ImmutableArray<DotNetProjectGraphEdge> Edges)
        EvaluateGraph(
            WorkerWorkspace workspace, string[] entries, ImmutableDictionary<string, string> globalProperties,
            string sdkDirectory,
            ImmutableArray<DotNetProjectDiagnostic>.Builder diagnostics)
    {
        Dictionary<string, string> globals = globalProperties.ToDictionary(StringComparer.OrdinalIgnoreCase);
        using ProjectCollection collection = new(globals);
        ConcurrentDictionary<ProjectInstance, InstanceEvidence> evidence = new(ReferenceEqualityComparer.Instance);
        string sdkRoot = Path.GetFullPath(Path.Combine(sdkDirectory, "..", ".."));
        int evaluatedProjects = 0;
        ProjectGraph graph = new(entries.Select(path => new ProjectGraphEntryPoint(path, globals)), collection,
            CreateInstance, Math.Clamp(Environment.ProcessorCount, 1, 16), CancellationToken.None);
        Dictionary<ProjectInstance, string> identities = new(ReferenceEqualityComparer.Instance);
        ImmutableArray<DotNetProjectSummary>.Builder projects = ImmutableArray.CreateBuilder<DotNetProjectSummary>();
        HashSet<string> uniqueIdentities = new(StringComparer.Ordinal);
        foreach (ProjectGraphNode node in graph.ProjectNodes)
        {
            ProjectInstance instance = node.ProjectInstance;
            InstanceEvidence details = evidence[instance];
            ImmutableDictionary<string, string> nodeGlobals = instance.GlobalProperties.ToImmutableDictionary(
                pair => pair.Key.ToUpperInvariant(), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            string identity = workspace.Identity(instance.FullPath, nodeGlobals);
            identities.Add(instance, identity);
            if (!uniqueIdentities.Add(identity))
            {
                throw new InvalidDataException(
                    "MSBuild returned distinct graph instances with the same canonical project identity.");
            }

            string relativePath = workspace.Relative(instance.FullPath);
            foreach (string warning in details.ImportWarnings)
            {
                diagnostics.Add(new("unconfined-project-import", relativePath, warning));
            }

            ImmutableDictionary<string, string>.Builder evaluated =
                ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (string property in Properties)
            {
                evaluated[property] = instance.GetPropertyValue(property);
            }

            evaluated["MSBuildProjectSdk"] = details.Sdk;
            bool outerBuild = instance.GetPropertyValue("TargetFramework").Length == 0 &&
                              instance.GetPropertyValue("TargetFrameworks").Length > 0;
            projects.Add(new(identity, relativePath, instance.GetPropertyValue("Configuration"), nodeGlobals,
                evaluated.ToImmutable(), GetItems(instance, "ProjectReference"), GetItems(instance, "PackageReference"),
                GetItems(instance, "FrameworkReference"), GetItems(instance, "RuntimeReference"), details.Imports, [],
                outerBuild));
        }

        ImmutableArray<DotNetProjectGraphEdge> edges =
        [
            .. graph.ProjectNodes.SelectMany(node => node.ProjectReferences.Select(reference =>
                    new DotNetProjectGraphEdge(identities[node.ProjectInstance], identities[reference.ProjectInstance],
                        "ProjectReference")))
                .Distinct().OrderBy(edge => edge.From, StringComparer.Ordinal)
                .ThenBy(edge => edge.To, StringComparer.Ordinal)
        ];
        return ([.. projects.OrderBy(project => project.Identity, StringComparer.Ordinal)], edges);

        ProjectInstance CreateInstance(string projectPath, IDictionary<string, string> properties,
            ProjectCollection projectCollection)
        {
            if (Interlocked.Increment(ref evaluatedProjects) > MaximumGraphProjects)
            {
                throw new InvalidDataException("MSBuild graph exceeded its 8192 project-instance limit.");
            }

            string fullPath = workspace.RequireFile(projectPath);
            if (!WorkerSolutions.IsDotNetProject(fullPath))
            {
                throw new InvalidDataException("MSBuild graph includes an unsupported project: " +
                                               workspace.Relative(fullPath) +
                                               ". Select a .NET project or a solution filter containing supported projects.");
            }

            Project evaluated = new(fullPath, properties, null, projectCollection);
            ProjectInstance instance = evaluated.CreateProjectInstance();
            ImmutableArray<string>.Builder imports = ImmutableArray.CreateBuilder<string>();
            HashSet<string> warnings = new(StringComparer.Ordinal);
            foreach (ResolvedImport import in evaluated.Imports)
            {
                string path = Path.GetFullPath(import.ImportedProject.FullPath);
                if (workspace.Contains(path))
                {
                    try
                    {
                        imports.Add(workspace.Relative(workspace.RequireFile(path)));
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                          or InvalidDataException)
                    {
                        _ = warnings.Add(
                            "MSBuild read a Workspace import that could not be verified as a regular, unlinked file.");
                    }
                }
                else if (!IsUnderSdk(path, sdkRoot))
                {
                    _ = warnings.Add(
                        "MSBuild read an import outside the Workspace and admitted SDK. Its provenance is unavailable.");
                }
            }

            InstanceEvidence details = new(evaluated.Xml.Sdk ?? string.Empty,
                [.. imports.Distinct(workspace.PathComparer).Order(StringComparer.Ordinal)],
                [.. warnings.Order(StringComparer.Ordinal)]);
            return evidence.TryAdd(instance, details)
                ? instance
                : throw new InvalidDataException("MSBuild reused a graph instance across evaluator callbacks.");
        }
    }

    private static ImmutableArray<DotNetProjectItem> GetItems(ProjectInstance instance, string itemType) =>
    [
        .. instance.GetItems(itemType)
            .Select(item => new DotNetProjectItem(item.EvaluatedInclude,
                item.Metadata.ToImmutableDictionary(metadata => metadata.Name, metadata => metadata.EvaluatedValue,
                    StringComparer.Ordinal)))
            .OrderBy(item => item.Include, StringComparer.Ordinal)
    ];

    private static bool IsUnderSdk(string path, string sdkRoot)
    {
        string relative = Path.GetRelativePath(sdkRoot, path);
        return !Path.IsPathRooted(relative) && !relative.Equals("..", StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool IsEvaluationError(Exception exception) => exception is IOException
        or UnauthorizedAccessException or InvalidDataException or
        JsonException or ArgumentException or InvalidOperationException or AggregateException
        or InvalidProjectFileException or
        System.Xml.XmlException or CircularDependencyException;

    internal static string Bound(string value) => value.Length <= 4096 ? value : value[..4096];

    private sealed record InstanceEvidence(
        string Sdk,
        ImmutableArray<string> Imports,
        ImmutableArray<string> ImportWarnings);
}
