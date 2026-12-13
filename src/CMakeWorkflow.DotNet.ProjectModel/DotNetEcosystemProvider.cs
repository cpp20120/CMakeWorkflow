using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.DotNet.ProjectModel;

/// <summary>Discovers .NET project files without execution and inspects selected projects through the admitted SDK CLI.</summary>
public sealed class DotNetEcosystemProvider : IEcosystemMultiProjectProvider
{
    private static readonly HashSet<string> ProjectExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".csproj", ".fsproj", ".vbproj" };
    private static readonly string[] ConfigurationFiles =
        ["global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "NuGet.Config", "packages.lock.json", "project.assets.json", "MSBuild.rsp", "Directory.Build.rsp"];
    private static readonly HashSet<string> SolutionExtensions = new(StringComparer.OrdinalIgnoreCase) { ".sln", ".slnx", ".slnf" };
    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromMinutes(2);

    public EcosystemId Id => new("dotnet");
    public EcosystemCapabilities Capabilities => EcosystemCapabilities.Discovery | EcosystemCapabilities.Inspection |
        EcosystemCapabilities.ToolchainRequirements | EcosystemCapabilities.ManagedProvisioning |
        EcosystemCapabilities.EnvironmentBinding | EcosystemCapabilities.TypedExecution;

    public EcosystemProject? Discover(EcosystemWorkspace workspace, string directory) =>
        DiscoverProjects(workspace, directory).FirstOrDefault();

    public IEnumerable<EcosystemProject> DiscoverProjects(EcosystemWorkspace workspace, string directory)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return Directory.EnumerateFiles(directory)
            .Where(file => ProjectExtensions.Contains(Path.GetExtension(file)) && workspace.HasFile(file))
            .Order(StringComparer.Ordinal)
            .Select(file => new EcosystemProject(new EcosystemProjectId(workspace.Id, Id, workspace.Relative(Path.GetDirectoryName(file)!))
            { ProjectFile = workspace.Relative(file) }, workspace.Relative(file), Capabilities))
            .ToArray();
    }

    /// <summary>Inspects static project inventory, and optionally invokes MSBuild in a bounded child process.</summary>
    public async Task<DotNetProjectInspection> InspectAsync(EcosystemWorkspace workspace, DotNetProjectQuery query,
        string? dotnetExecutable = null, IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(query);
        EcosystemDiscovery discovery = new EcosystemProviders(this).Discover(workspace, cancellationToken);
        List<DotNetProjectDiagnostic> diagnostics = [.. discovery.Diagnostics.Select(item => new DotNetProjectDiagnostic(item.Code, item.Path, item.Message, item.IsError))];
        string[] solutions = [.. workspace.Directories([], cancellationToken).SelectMany(directory =>
            Directory.EnumerateFiles(directory).Where(file => SolutionExtensions.Contains(Path.GetExtension(file))))
            .Select(workspace.Relative).Order(StringComparer.Ordinal)];
        string[] configFiles = [.. workspace.Directories([], cancellationToken).SelectMany(directory =>
            Directory.EnumerateFiles(directory).Where(file => ConfigurationFiles.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)))
            .Select(workspace.Relative).Order(StringComparer.Ordinal)];
        ImmutableArray<DotNetSolutionProject> solutionProjects = await ReadSolutionMembershipsAsync(workspace, solutions, diagnostics, cancellationToken);
        Dictionary<string, string[]> solutionFilesByProject = solutionProjects.GroupBy(item => item.ProjectFile, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(item => item.SolutionFile).Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        IEnumerable<EcosystemProject> selected = discovery.Projects;
        if (query.Project is not null)
        {
            string requested = NormalizeRelative(query.Project);
            if (solutions.Contains(requested, StringComparer.Ordinal))
            {
                HashSet<string> members = new(solutionProjects.Where(item => item.SolutionFile == requested)
                    .Select(item => item.ProjectFile), StringComparer.Ordinal);
                selected = selected.Where(project => members.Contains(project.Manifest));
            }
            else
            {
                selected = selected.Where(project => StringComparer.Ordinal.Equals(project.Manifest, requested));
            }
            if (!selected.Any())
            {
                throw new FileNotFoundException("The selected .NET project was not found in Workspace discovery.", query.Project);
            }
        }

        string[] selectedPaths = [.. selected.Select(project => workspace.RequirePath(project.Manifest)).Order(StringComparer.Ordinal)];
        if (!query.AuthorizeEvaluation)
        {
            return new(1, workspace.Id, [.. selectedPaths.Select(path => StaticSummary(workspace, path, query, solutionFilesByProject))],
                [.. diagnostics.OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Code, StringComparer.Ordinal)], false, false, [])
            { WorkspaceConfigurationFiles = [.. configFiles], SolutionProjects = solutionProjects };
        }

        if (string.IsNullOrWhiteSpace(dotnetExecutable))
        {
            diagnostics.Add(new("sdk-unavailable", string.Empty, "Evaluation was authorized but no explicitly admitted dotnet executable was supplied."));
            return new(1, workspace.Id, [], [.. diagnostics], true, false, []);
        }

        ImmutableArray<DotNetProjectGraphEdge> edges = [];
        ImmutableArray<DotNetProjectSummary> summaries = [];
        if (selectedPaths.Length > 0)
        {
            try
            {
                (summaries, edges) = await EvaluateGraphAsync(workspace, selectedPaths, query, dotnetExecutable, environment, solutionFilesByProject, diagnostics, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or Win32Exception or InvalidOperationException)
            {
                diagnostics.Add(new("evaluation-failed", query.Project ?? string.Empty, error.Message));
            }
        }

        return new(1, workspace.Id, summaries,
            [.. diagnostics.OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Code, StringComparer.Ordinal)], true,
            summaries.Length > 0, edges)
        { WorkspaceConfigurationFiles = [.. configFiles], SolutionProjects = solutionProjects };
    }

    private static DotNetProjectSummary StaticSummary(EcosystemWorkspace workspace, string path, DotNetProjectQuery query,
        Dictionary<string, string[]> solutionFilesByProject)
    {
        ImmutableDictionary<string, string> globals = BuildGlobalProperties(query);
        return new(Identity(workspace, path, globals), workspace.Relative(path), query.Configuration, globals,
            [], [], [], [], [], [],
            [.. solutionFilesByProject.GetValueOrDefault(workspace.Relative(path), [])], false);
    }

    private static async Task<(ImmutableArray<DotNetProjectSummary> Projects, ImmutableArray<DotNetProjectGraphEdge> Edges)> EvaluateGraphAsync(
        EcosystemWorkspace workspace, string[] selectedProjects, DotNetProjectQuery query, string executable,
        IReadOnlyDictionary<string, string>? environment, Dictionary<string, string[]> solutionFilesByProject,
        List<DotNetProjectDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        ImmutableDictionary<string, string> globals = BuildGlobalProperties(query);
        string host = ResolveDotNetExecutable(executable, environment);
        CommandResult versionResult = await CommandExecution.RunAsync(host, ["--version"], workspace.Root,
            TimeSpan.FromSeconds(20), ToNullableEnvironment(environment), cancellationToken);
        if (versionResult.TimedOut || versionResult.ExitCode != 0)
        {
            throw new InvalidDataException("The explicitly selected dotnet executable could not resolve an SDK in this Workspace.");
        }

        string version = versionResult.Stdout?.Trim() ?? string.Empty;
        if (version.Length == 0 || version.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-')))
        {
            throw new InvalidDataException("The admitted SDK returned an invalid version string.");
        }
        string sdkRoot = Path.GetDirectoryName(host)!;
        string sdkDirectory = Path.Combine(sdkRoot, "sdk", version);
        string workerDirectory = ResolveWorkerDirectory(AppContext.BaseDirectory);
        string worker = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.dll");
        string deps = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.deps.json");
        string runtime = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.runtimeconfig.json");
        if (!File.Exists(worker) || !File.Exists(deps) || !File.Exists(runtime) || !File.Exists(Path.Combine(sdkDirectory, "Microsoft.Build.dll")))
        {
            throw new InvalidDataException("The selected SDK or packaged MSBuild inspection worker is unavailable.");
        }

        DotNetMsBuildWorkerRequest request = new([.. selectedProjects], globals, workspace.Root);
        byte[] requestBytes = JsonSerializer.SerializeToUtf8Bytes(request, DotNetWorkerJsonContext.Default.DotNetMsBuildWorkerRequest);
        if (requestBytes.Length > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("MSBuild worker request exceeds its four MiB size limit.");
        }

        string requestPath = Path.Combine(workspace.Root, ".cmwf-msbuild-request-" + Guid.NewGuid().ToString("N") + ".json");
        CommandResult result;
        try
        {
            await File.WriteAllBytesAsync(requestPath, requestBytes, cancellationToken);
            List<string> args = ["exec", "--depsfile", deps, "--runtimeconfig", runtime, worker,
                "--msbuild-bin", sdkDirectory, "--request-file", requestPath];
            result = await CommandExecution.RunAsync(host, args, workspace.Root,
                EvaluationTimeout, ToNullableEnvironment(environment), cancellationToken);
        }
        finally
        {
            try
            {
                File.Delete(requestPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        if (result.TimedOut)
        {
            throw new InvalidDataException("MSBuild project graph evaluation exceeded its two-minute time limit.");
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidDataException("MSBuild worker failed (" + result.ExitCode + "): " + Bound(result.Stderr ?? string.Empty));
        }

        DotNetMsBuildWorkerResponse response = JsonSerializer.Deserialize(result.Stdout ?? string.Empty, DotNetWorkerJsonContext.Default.DotNetMsBuildWorkerResponse)
            ?? throw new InvalidDataException("MSBuild worker returned no structured response.");
        Dictionary<string, DotNetProjectSummary> identities = new(StringComparer.Ordinal);
        ImmutableArray<DotNetProjectSummary>.Builder projects = ImmutableArray.CreateBuilder<DotNetProjectSummary>();
        foreach (DotNetProjectSummary item in response.Projects)
        {
            string fullPath = workspace.RequirePath(item.ProjectPath);
            ImmutableDictionary<string, string> itemGlobals = item.GlobalProperties;
            string identity = Identity(workspace, fullPath, itemGlobals);
            ImmutableArray<string> imports = [.. item.ImportedProjects.Where(workspace.HasFile).Select(workspace.Relative)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            DotNetProjectSummary normalized = item with
            {
                Identity = identity,
                ProjectPath = workspace.Relative(fullPath),
                ImportedProjects = imports,
                SolutionFiles = [.. solutionFilesByProject.GetValueOrDefault(workspace.Relative(fullPath), [])]
            };
            identities[item.Identity] = normalized;
            projects.Add(normalized);
        }

        ImmutableArray<DotNetProjectGraphEdge> graphEdges = [.. response.Edges
            .Where(edge => identities.ContainsKey(edge.From) && identities.ContainsKey(edge.To))
            .Select(edge => edge with { From = identities[edge.From].Identity, To = identities[edge.To].Identity })
            .OrderBy(edge => edge.From, StringComparer.Ordinal).ThenBy(edge => edge.To, StringComparer.Ordinal)];
        diagnostics.AddRange(response.Diagnostics);
        return (projects.ToImmutable(), graphEdges);
    }

    private static async Task<ImmutableArray<DotNetSolutionProject>> ReadSolutionMembershipsAsync(EcosystemWorkspace workspace,
        string[] solutions, List<DotNetProjectDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        ImmutableArray<DotNetSolutionProject>.Builder result = ImmutableArray.CreateBuilder<DotNetSolutionProject>();
        foreach (string solution in solutions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                byte[] bytes = await workspace.ReadAsync(solution, 1024 * 1024, cancellationToken);
                string text = Encoding.UTF8.GetString(bytes);
                if (Path.GetExtension(solution).Equals(".slnx", StringComparison.OrdinalIgnoreCase))
                {
                    XDocument document = XDocument.Parse(text, LoadOptions.None);
                    foreach (XElement project in document.Descendants().Where(element => element.Name.LocalName == "Project"))
                    {
                        if (project.Attribute("Path")?.Value is { } projectPath)
                        {
                            Add(projectPath, []);
                        }
                    }
                }
                else if (Path.GetExtension(solution).Equals(".slnf", StringComparison.OrdinalIgnoreCase))
                {
                    using JsonDocument document = JsonDocument.Parse(bytes);
                    JsonElement root = document.RootElement.GetProperty("solution");
                    string solutionPath = root.GetProperty("path").GetString() ?? string.Empty;
                    string solutionDirectory = Path.GetDirectoryName(workspace.RequirePath(solution))!;
                    string referencedSolutionPath = Path.GetFullPath(solutionPath.Replace('\\', Path.DirectorySeparatorChar), solutionDirectory);
                    if (root.TryGetProperty("projects", out JsonElement projectList))
                    {
                        foreach (JsonElement project in projectList.EnumerateArray())
                        {
                            if (project.ValueKind == JsonValueKind.String)
                            {
                                string projectPath = project.GetString() ?? string.Empty;
                                string fullProjectPath = Path.GetFullPath(projectPath.Replace('\\', Path.DirectorySeparatorChar),
                                    Path.GetDirectoryName(referencedSolutionPath)!);
                                Add(Path.GetRelativePath(solutionDirectory, fullProjectPath), []);
                            }
                        }
                    }
                }
                else
                {
                    Dictionary<string, ImmutableDictionary<string, string>.Builder> mappings = new(StringComparer.OrdinalIgnoreCase);
                    List<(string Path, string Guid)> members = [];
                    string? currentProjectGuid = null;
                    foreach (string line in text.Split('\n'))
                    {
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("Project(\"", StringComparison.OrdinalIgnoreCase))
                        {
                            string[] fields = trimmed.Split(',');
                            if (fields.Length >= 3)
                            {
                                string path = fields[1].Trim().Trim('"');
                                if (ProjectExtensions.Contains(Path.GetExtension(path)))
                                {
                                    currentProjectGuid = fields[2].Trim().Trim('"', '{', '}');
                                    _ = mappings.TryAdd(currentProjectGuid, ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal));
                                    members.Add((path, currentProjectGuid));
                                }
                                else
                                {
                                    currentProjectGuid = null;
                                }
                            }
                        }
                        else if (currentProjectGuid is not null && trimmed.StartsWith("{" + currentProjectGuid + "}.", StringComparison.OrdinalIgnoreCase) &&
                                 trimmed.Contains(".ActiveCfg = ", StringComparison.OrdinalIgnoreCase))
                        {
                            string[] parts = trimmed[(currentProjectGuid.Length + 3)..].Split(".ActiveCfg = ", StringSplitOptions.None);
                            if (parts.Length == 2)
                            {
                                mappings[currentProjectGuid][parts[0]] = parts[1];
                            }
                        }
                    }
                    foreach ((string path, string guid) in members)
                    {
                        Add(path, mappings[guid].ToImmutable());
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or System.Xml.XmlException)
            {
                diagnostics.Add(new("invalid-solution", solution, error.Message));
            }

            void Add(string path, ImmutableDictionary<string, string> configurations)
            {
                string full = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(workspace.RequirePath(solution))!);
                result.Add(new(workspace.Relative(solution), workspace.Relative(workspace.RequirePath(full)), configurations));
            }
        }

        return [.. result.Distinct().OrderBy(item => item.SolutionFile, StringComparer.Ordinal).ThenBy(item => item.ProjectFile, StringComparer.Ordinal)];
    }

    private static Dictionary<string, string?> ToNullableEnvironment(IReadOnlyDictionary<string, string>? environment) =>
        environment is null ? [] : environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);

    private static string ResolveDotNetExecutable(string executable, IReadOnlyDictionary<string, string>? environment)
    {
        if (Path.IsPathRooted(executable))
        {
            string fullPath = Path.GetFullPath(executable);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("The admitted dotnet executable is unavailable.", fullPath);
            }
            FileInfo info = new(fullPath);
            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
        }

        string path = environment is not null && environment.TryGetValue("PATH", out string? configuredPath)
            ? configuredPath : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string fileName = OperatingSystem.IsWindows() && !Path.HasExtension(executable) ? executable + ".exe" : executable;
        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                FileInfo info = new(Path.GetFullPath(candidate));
                return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
            }
        }

        throw new FileNotFoundException("The admitted dotnet executable is not a rooted path or present on PATH.", executable);
    }

    private static string ResolveWorkerDirectory(string applicationDirectory)
    {
        string nested = Path.Combine(applicationDirectory, "dotnet-worker");
        return File.Exists(Path.Combine(nested, "CMakeWorkflow.DotNet.MSBuildWorker.dll")) ? nested : applicationDirectory;
    }

    private static ImmutableDictionary<string, string> BuildGlobalProperties(DotNetProjectQuery query)
    {
        ImmutableDictionary<string, string>.Builder result = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in query.GlobalProperties)
        {
            if (string.IsNullOrWhiteSpace(key) || key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Global properties must have a non-MSBuild-reserved name.", nameof(query));
            }
            result[key] = value;
        }
        Add("Configuration", query.Configuration);
        Add("Platform", query.Platform);
        Add("TargetFramework", query.TargetFramework);
        Add("RuntimeIdentifier", query.RuntimeIdentifier);
        return result.ToImmutable();

        void Add(string name, string? value)
        {
            if (value is not null)
            {
                result[name] = value;
            }
        }
    }

    private static string Identity(EcosystemWorkspace workspace, string path, ImmutableDictionary<string, string> globals) =>
        workspace.Id.ToString("N") + ":" + workspace.Relative(path) + "?" + string.Join("&", globals.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));

    private static string NormalizeRelative(string path) => path.Replace('\\', '/').TrimStart('/');
    private static string Bound(string value) => value.Length <= 8192 ? value : value[..8192];
}
