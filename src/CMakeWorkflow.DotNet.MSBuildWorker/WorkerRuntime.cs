using System.Collections.Immutable;
using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using Microsoft.Build.Execution;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Graph;

namespace CMakeWorkflow.DotNet.MSBuildWorker;

internal static class WorkerRuntime
{
    private const int MaximumRequestBytes = 4 * 1024 * 1024;
    private const int MaximumResponseBytes = 64 * 1024 * 1024;
    private const int MaximumEntryProjects = 2048;
    private static readonly string[] Properties =
        ["MSBuildProjectFullPath", "MSBuildProjectName", "MSBuildProjectExtension", "MSBuildProjectDirectory", "MSBuildProjectExtensionsPath", "MSBuildProjectSdk", "TargetFramework", "TargetFrameworks", "RuntimeIdentifier", "RuntimeIdentifiers", "Configuration", "Platform", "OutputType", "AssemblyName", "OutputPath", "BaseOutputPath", "IntermediateOutputPath", "BaseIntermediateOutputPath", "PublishDir", "PublishAot", "PublishTrimmed", "PublishSingleFile", "IsTestProject", "TargetFrameworkIdentifier", "TargetFrameworkVersion", "MSBuildAllProjects"];
    internal static int Run(string requestPath, TextWriter output, TextWriter error)
    {
        try
        {
            byte[] requestBytes = File.ReadAllBytes(requestPath);
            if (requestBytes.Length > MaximumRequestBytes)
            {
                throw new InvalidDataException("MSBuild worker request exceeds its size limit.");
            }
            DotNetMsBuildWorkerRequest request = JsonSerializer.Deserialize<DotNetMsBuildWorkerRequest>(requestBytes)
                ?? throw new InvalidDataException("MSBuild worker request was empty.");
            string workspaceRoot = Path.GetFullPath(request.WorkspaceRoot);
            if (!Directory.Exists(workspaceRoot) || request.EntryProjects.IsDefaultOrEmpty || request.EntryProjects.Length > MaximumEntryProjects)
            {
                throw new InvalidDataException("MSBuild worker requires a valid Workspace and a bounded project entry list.");
            }
            foreach (string project in request.EntryProjects)
            {
                RequireWorkspacePath(workspaceRoot, project);
                if (!File.Exists(project))
                {
                    throw new FileNotFoundException("MSBuild worker entry project was not found inside the Workspace.", project);
                }
            }
            RequireWorkspacePath(workspaceRoot, requestPath);

            Dictionary<string, string> globals = request.GlobalProperties.ToDictionary(StringComparer.OrdinalIgnoreCase);
            using ProjectCollection collection = new(globals);
            Dictionary<string, string> identities = new(StringComparer.Ordinal);
            ImmutableArray<DotNetProjectSummary>.Builder projects = ImmutableArray.CreateBuilder<DotNetProjectSummary>();
            HashSet<string> projectIdentities = new(StringComparer.Ordinal);
            HashSet<DotNetProjectGraphEdge> edges = [];
            ImmutableArray<DotNetProjectDiagnostic>.Builder diagnostics = ImmutableArray.CreateBuilder<DotNetProjectDiagnostic>();
            Dictionary<string, ImmutableArray<string>> importsByProject = new(StringComparer.Ordinal);
            ProjectGraph.ProjectInstanceFactoryFunc instanceFactory = CreateInstance;
            ProjectGraph graph = new([.. request.EntryProjects.Order(StringComparer.Ordinal)
                .Select(path => new ProjectGraphEntryPoint(path, globals))], collection, instanceFactory);

            ProjectInstance CreateInstance(string projectPath, IDictionary<string, string> globalProperties, ProjectCollection projectCollection)
            {
                string fullProjectPath = Path.GetFullPath(projectPath);
                RequireWorkspacePath(workspaceRoot, fullProjectPath);
                Project evaluatedProject = new(fullProjectPath, globalProperties, null, projectCollection);
                ImmutableDictionary<string, string> canonicalGlobals = globalProperties.ToImmutableDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                ImmutableArray<string> importPaths = [.. evaluatedProject.Imports.Select(import => Path.GetFullPath(import.ImportedProject.FullPath))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                importsByProject[NodeKey(fullProjectPath, canonicalGlobals)] = importPaths;
                return evaluatedProject.CreateProjectInstance();
            }
            foreach (ProjectGraphNode node in graph.ProjectNodes.OrderBy(node => node.ProjectInstance.FullPath, StringComparer.Ordinal)
                         .ThenBy(node => node.ProjectInstance.GetPropertyValue("TargetFramework"), StringComparer.Ordinal)
                         .ThenBy(node => node.ProjectInstance.GetPropertyValue("RuntimeIdentifier"), StringComparer.Ordinal))
            {
                ProjectInstance instance = node.ProjectInstance;
                string path = Path.GetFullPath(instance.FullPath);
                if (!IsWorkspacePath(workspaceRoot, path))
                {
                    diagnostics.Add(new("external-project-reference", path, "MSBuild graph includes a project outside the authorized Workspace; its node is omitted."));
                    continue;
                }
                ImmutableDictionary<string, string> nodeGlobals = instance.GlobalProperties.ToImmutableDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                string identity = path + "?" + string.Join("&", nodeGlobals.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
                string nodeKey = NodeKey(path, nodeGlobals);
                identities[nodeKey] = identity;
                if (!projectIdentities.Add(identity))
                {
                    continue;
                }

                ImmutableDictionary<string, string>.Builder evaluated = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
                foreach (string property in Properties)
                {
                    evaluated[property] = instance.GetPropertyValue(property);
                }
                ImmutableArray<DotNetProjectItem> Items(string itemType) => [.. instance.GetItems(itemType)
                    .Select(item => new DotNetProjectItem(item.EvaluatedInclude,
                        item.Metadata.ToImmutableDictionary(metadata => metadata.Name, metadata => metadata.EvaluatedValue, StringComparer.Ordinal)))
                    .OrderBy(item => item.Include, StringComparer.Ordinal)];
                ImmutableArray<string> imports = importsByProject.GetValueOrDefault(nodeKey, []);
                string framework = instance.GetPropertyValue("TargetFramework");
                string frameworks = instance.GetPropertyValue("TargetFrameworks");
                evaluated["MSBuildProjectSdk"] = collection.GetLoadedProjects(path).FirstOrDefault()?.Xml.Sdk ?? string.Empty;
                projects.Add(new(identity, path, instance.GetPropertyValue("Configuration"), nodeGlobals,
                    evaluated.ToImmutable(), Items("ProjectReference"), Items("PackageReference"), Items("FrameworkReference"),
                    Items("RuntimeReference"), imports, [], string.IsNullOrEmpty(framework) && !string.IsNullOrEmpty(frameworks)));
            }
            foreach (ProjectGraphNode node in graph.ProjectNodes)
            {
                ImmutableDictionary<string, string> nodeGlobals = node.ProjectInstance.GlobalProperties.ToImmutableDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                string from = NodeKey(node.ProjectInstance.FullPath, nodeGlobals);
                foreach (ProjectGraphNode reference in node.ProjectReferences)
                {
                    ImmutableDictionary<string, string> referenceGlobals = reference.ProjectInstance.GlobalProperties.ToImmutableDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                    string to = NodeKey(reference.ProjectInstance.FullPath, referenceGlobals);
                    if (identities.TryGetValue(from, out string? fromIdentity) && identities.TryGetValue(to, out string? toIdentity))
                    {
                        _ = edges.Add(new(fromIdentity, toIdentity, "ProjectReference"));
                    }
                }
            }

            DotNetMsBuildWorkerResponse response = new(projects.ToImmutable(), [.. edges.OrderBy(edge => edge.From, StringComparer.Ordinal).ThenBy(edge => edge.To, StringComparer.Ordinal)],
                [.. diagnostics.Distinct().OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Code, StringComparer.Ordinal)]);
            byte[] responseBytes = JsonSerializer.SerializeToUtf8Bytes(response);
            if (responseBytes.Length > MaximumResponseBytes)
            {
                throw new InvalidDataException("MSBuild worker response exceeds its size limit.");
            }
            output.Write(System.Text.Encoding.UTF8.GetString(responseBytes));
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or InvalidOperationException or AggregateException or
            Microsoft.Build.Exceptions.InvalidProjectFileException or System.Xml.XmlException)
        {
            string message = exception.Message.Length <= 4096 ? exception.Message : exception.Message[..4096];
            error.WriteLine(JsonSerializer.Serialize(new DotNetProjectDiagnostic("msbuild-worker-failed", string.Empty,
                message, true)));
            return 1;
        }
    }

    private static void RequireWorkspacePath(string root, string path)
    {
        if (!IsWorkspacePath(root, path))
        {
            throw new InvalidDataException("MSBuild worker entry path escapes Workspace confinement.");
        }
        string current = root;
        string relative = Path.GetRelativePath(root, path);
        foreach (string segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("MSBuild worker entry path traverses a filesystem link.");
            }
        }
    }

    private static bool IsWorkspacePath(string root, string path)
    {
        string relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string NodeKey(string path, ImmutableDictionary<string, string> globalProperties) =>
        Path.GetFullPath(path) + "?" + string.Join("&", globalProperties.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
}
