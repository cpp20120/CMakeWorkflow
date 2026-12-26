using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Xml;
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
    [
        "global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "NuGet.Config",
        "packages.lock.json", "project.assets.json", "MSBuild.rsp", "Directory.Build.rsp"
    ];

    private static readonly HashSet<string> SolutionExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".sln", ".slnx", ".slnf" };

    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromMinutes(2);

    public EcosystemId Id => new("dotnet");

    public EcosystemCapabilities Capabilities => EcosystemCapabilities.Discovery | EcosystemCapabilities.Inspection |
                                                 EcosystemCapabilities.ToolchainRequirements |
                                                 EcosystemCapabilities.ManagedProvisioning |
                                                 EcosystemCapabilities.EnvironmentBinding |
                                                 EcosystemCapabilities.TypedExecution;

    public EcosystemProject? Discover(EcosystemWorkspace workspace, string directory) =>
        DiscoverProjects(workspace, directory).FirstOrDefault();

    public IEnumerable<EcosystemProject> DiscoverProjects(EcosystemWorkspace workspace, string directory)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return Directory.EnumerateFiles(directory)
            .Where(file => ProjectExtensions.Contains(Path.GetExtension(file)) && workspace.HasFile(file))
            .Order(StringComparer.Ordinal)
            .Select(file => new EcosystemProject(
                new EcosystemProjectId(workspace.Id, Id, workspace.Relative(Path.GetDirectoryName(file)!))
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
        List<DotNetProjectDiagnostic> diagnostics =
        [
            .. discovery.Diagnostics.Select(item =>
                new DotNetProjectDiagnostic(item.Code, item.Path, item.Message, item.IsError))
        ];
        string[] solutions =
        [
            .. workspace.Directories([], cancellationToken).SelectMany(directory =>
                    Directory.EnumerateFiles(directory).Where(file =>
                        SolutionExtensions.Contains(Path.GetExtension(file)) && workspace.HasFile(file)))
                .Select(workspace.Relative).Order(StringComparer.Ordinal)
        ];
        string[] configFiles =
        [
            .. workspace.Directories([], cancellationToken).SelectMany(directory =>
                    Directory.EnumerateFiles(directory).Where(file =>
                        ConfigurationFiles.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)))
                .Select(workspace.Relative).Order(StringComparer.Ordinal)
        ];
        string? selectedSolution = null;
        string[] selectedProjects = [.. discovery.Projects.Select(project => project.Manifest)];
        if (query.Project is { } projectPath)
        {
            string requested =
                workspace.Relative(workspace.RequirePath(projectPath.Replace('\\', Path.DirectorySeparatorChar)));
            selectedSolution = FindDiscoveredPath(solutions, requested, workspace);
            if (selectedSolution is null)
            {
                string project = FindDiscoveredPath(selectedProjects, requested, workspace) ??
                                 throw new FileNotFoundException(
                                     "The selected .NET project was not found in Workspace discovery.", projectPath);
                selectedProjects = [project];
            }
        }

        ImmutableArray<DotNetSolutionProject> solutionProjects = [];
        if (!query.AuthorizeEvaluation || string.IsNullOrWhiteSpace(dotnetExecutable))
        {
            solutionProjects =
                await ReadStaticSolutionMembershipsAsync(workspace, solutions, diagnostics, cancellationToken);
            if (!query.AuthorizeEvaluation)
            {
                if (selectedSolution is not null)
                {
                    HashSet<string> members = solutionProjects.Where(item => item.SolutionFile == selectedSolution)
                        .Select(item => item.ProjectFile).ToHashSet(StringComparer.Ordinal);
                    selectedProjects = [.. selectedProjects.Where(members.Contains)];
                }

                Dictionary<string, string[]> solutionFilesByProject = GroupSolutionFiles(solutionProjects);
                ImmutableDictionary<string, string> globals = BuildGlobalProperties(query);
                return new(1, workspace.Id, [
                            .. selectedProjects.Order(StringComparer.Ordinal)
                                .Select(path => StaticSummary(workspace, path, query, globals, solutionFilesByProject))
                        ],
                        OrderedDiagnostics(diagnostics), false, false, [])
                { WorkspaceConfigurationFiles = [.. configFiles], SolutionProjects = solutionProjects };
            }

            diagnostics.Add(new("sdk-unavailable", string.Empty,
                "Evaluation was authorized but no explicitly admitted dotnet executable was supplied."));
            return new(1, workspace.Id, [], OrderedDiagnostics(diagnostics), true, false, [])
            { WorkspaceConfigurationFiles = [.. configFiles], SolutionProjects = solutionProjects };
        }

        ImmutableArray<DotNetProjectGraphEdge> edges = [];
        ImmutableArray<DotNetProjectSummary> summaries = [];
        bool complete = false;
        try
        {
            string[] entries = selectedSolution is null ? selectedProjects : [selectedSolution];
            DotNetMsBuildWorkerResponse result = await EvaluateGraphAsync(workspace, entries, solutions, query,
                dotnetExecutable, environment, cancellationToken);
            (summaries, edges, solutionProjects) = NormalizeWorkerResponse(workspace, result);
            diagnostics.AddRange(result.Diagnostics);
            complete = result.EvaluationCompleted;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or InvalidDataException or Win32Exception or InvalidOperationException)
        {
            diagnostics.Add(new("evaluation-failed", query.Project ?? string.Empty, error.Message, IsError: true));
            solutionProjects =
                await ReadStaticSolutionMembershipsAsync(workspace, solutions, diagnostics, cancellationToken);
        }

        return new(1, workspace.Id, summaries, OrderedDiagnostics(diagnostics), true, complete, edges)
        { WorkspaceConfigurationFiles = [.. configFiles], SolutionProjects = solutionProjects };
    }

    private static DotNetProjectSummary StaticSummary(EcosystemWorkspace workspace, string path,
        DotNetProjectQuery query, ImmutableDictionary<string, string> globals,
        Dictionary<string, string[]> solutionFilesByProject)
    {
        string identity = workspace.Id.ToString("N") + ":" +
                          Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.Ordinal) + "?" +
                          string.Join("&", globals.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                              .Select(pair =>
                                  Uri.EscapeDataString(pair.Key.ToUpperInvariant()) + "=" +
                                  Uri.EscapeDataString(pair.Value)));
        return new(identity, path, query.Configuration, globals,
            [], [], [], [], [], [],
            [.. solutionFilesByProject.GetValueOrDefault(path, [])], false);
    }

    private static async Task<DotNetMsBuildWorkerResponse> EvaluateGraphAsync(
        EcosystemWorkspace workspace, string[] entries, string[] solutions, DotNetProjectQuery query, string executable,
        IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        ImmutableDictionary<string, string> globals = BuildGlobalProperties(query);
        string host = ResolveDotNetExecutable(executable, environment);
        Dictionary<string, string?> childEnvironment = ToNullableEnvironment(environment);
        childEnvironment["Platform"] = null;
        CommandResult versionResult = await CommandExecution.RunBoundedAsync(host, ["--version"], workspace.Root,
            TimeSpan.FromSeconds(20), childEnvironment, 8192, 8192, cancellationToken);
        if (versionResult.TimedOut || versionResult.ExitCode != 0)
        {
            throw new InvalidDataException(
                "The explicitly selected dotnet executable could not resolve an SDK in this Workspace.");
        }

        string version = versionResult.Stdout?.Trim() ?? string.Empty;
        if (version.Length == 0 ||
            version.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-')))
        {
            throw new InvalidDataException("The admitted SDK returned an invalid version string.");
        }

        if (!version.StartsWith("10.", StringComparison.Ordinal))
        {
            throw new InvalidDataException("The admitted SDK selected " + version +
                                           ". This evaluation worker requires a .NET 10 SDK. Select a compatible SDK in global.json or admit a compatible installation.");
        }

        string sdkRoot = Path.GetDirectoryName(host)!;
        string sdkDirectory = Path.Combine(sdkRoot, "sdk", version);
        string workerDirectory = ResolveWorkerDirectory(AppContext.BaseDirectory);
        string worker = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.dll");
        string deps = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.deps.json");
        string runtime = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.runtimeconfig.json");
        if (!File.Exists(worker) || !File.Exists(deps) || !File.Exists(runtime) ||
            !File.Exists(Path.Combine(sdkDirectory, "Microsoft.Build.dll")))
        {
            throw new InvalidDataException("The selected SDK or packaged MSBuild inspection worker is unavailable.");
        }

        DotNetMsBuildWorkerRequest request = new([.. entries.Select(workspace.RequirePath)], globals, workspace.Root)
        {
            SolutionPaths = [.. solutions.Select(workspace.RequirePath)]
        };
        byte[] requestBytes =
            JsonSerializer.SerializeToUtf8Bytes(request, DotNetWorkerJsonContext.Default.DotNetMsBuildWorkerRequest);
        if (requestBytes.Length > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("MSBuild worker request exceeds its four MiB size limit.");
        }

        DirectoryInfo temporary = Directory.CreateTempSubdirectory("cmwf-msbuild-");
        string requestPath = Path.Combine(temporary.FullName, "request.json");
        CommandResult result;
        try
        {
            await File.WriteAllBytesAsync(requestPath, requestBytes, cancellationToken);
            List<string> args =
            [
                "exec", "--depsfile", deps, "--runtimeconfig", runtime, worker,
                "--msbuild-bin", sdkDirectory, "--request-file", requestPath
            ];
            childEnvironment["MSBUILD_EXE_PATH"] = Path.Combine(sdkDirectory, "MSBuild.dll");
            childEnvironment["MSBuildSDKsPath"] = Path.Combine(sdkDirectory, "Sdks");
            childEnvironment["MSBUILDADDITIONALSDKRESOLVERSFOLDER"] = null;
            childEnvironment["DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR"] = null;
            childEnvironment["DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER"] = null;
            childEnvironment["DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR"] = null;
            result = await CommandExecution.RunBoundedAsync(host, args, workspace.Root, EvaluationTimeout,
                childEnvironment, 64 * 1024 * 1024, 8192, cancellationToken);
        }
        finally
        {
            try
            {
                temporary.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return result.TimedOut
            ? throw new InvalidDataException("MSBuild project graph evaluation exceeded its two-minute time limit.")
            : result.ExitCode != 0
            ? throw new InvalidDataException("MSBuild worker failed (" + result.ExitCode + "): " +
                                           Bound(result.Stderr ?? string.Empty))
            : JsonSerializer.Deserialize(result.Stdout ?? string.Empty,
                   DotNetWorkerJsonContext.Default.DotNetMsBuildWorkerResponse)
               ?? throw new InvalidDataException("MSBuild worker returned no structured response.");
    }

    private static (ImmutableArray<DotNetProjectSummary> Projects, ImmutableArray<DotNetProjectGraphEdge> Edges,
        ImmutableArray<DotNetSolutionProject> Solutions)
        NormalizeWorkerResponse(EcosystemWorkspace workspace, DotNetMsBuildWorkerResponse response)
    {
        ImmutableArray<DotNetSolutionProject> solutions =
        [
            .. response.SolutionProjects.Select(item => item with
            {
                SolutionFile = workspace.Relative(workspace.RequirePath(item.SolutionFile)),
                ProjectFile = workspace.Relative(workspace.RequirePath(item.ProjectFile))
            })
        ];
        Dictionary<string, string[]> solutionFilesByProject = GroupSolutionFiles(solutions);
        string prefix = workspace.Id.ToString("N") + ":";
        Dictionary<string, DotNetProjectSummary> identities = new(StringComparer.Ordinal);
        ImmutableArray<DotNetProjectSummary>.Builder projects = ImmutableArray.CreateBuilder<DotNetProjectSummary>();
        foreach (DotNetProjectSummary item in response.Projects)
        {
            string fullPath = workspace.RequirePath(item.ProjectPath);
            ImmutableArray<string> imports =
            [
                .. item.ImportedProjects.Where(workspace.HasFile)
                    .Select(path => workspace.Relative(workspace.RequirePath(path)))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            ];
            DotNetProjectSummary normalized = item with
            {
                Identity = prefix + item.Identity,
                ProjectPath = workspace.Relative(fullPath),
                ImportedProjects = imports,
                SolutionFiles = [.. solutionFilesByProject.GetValueOrDefault(workspace.Relative(fullPath), [])]
            };
            identities.Add(item.Identity, normalized);
            projects.Add(normalized);
        }

        if (response.Edges.Any(edge => !identities.ContainsKey(edge.From) || !identities.ContainsKey(edge.To)))
        {
            throw new InvalidDataException("MSBuild worker returned an edge whose endpoint is absent from the graph.");
        }

        ImmutableArray<DotNetProjectGraphEdge> graphEdges =
        [
            .. response.Edges
                .Select(edge => edge with { From = identities[edge.From].Identity, To = identities[edge.To].Identity })
                .OrderBy(edge => edge.From, StringComparer.Ordinal).ThenBy(edge => edge.To, StringComparer.Ordinal)
        ];
        return ([.. projects.OrderBy(project => project.Identity, StringComparer.Ordinal)], graphEdges, solutions);
    }

    private static async Task<ImmutableArray<DotNetSolutionProject>> ReadStaticSolutionMembershipsAsync(
        EcosystemWorkspace workspace,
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
                string solutionDirectory = Path.GetDirectoryName(workspace.RequirePath(solution))!;
                if (Path.GetExtension(solution).Equals(".slnx", StringComparison.OrdinalIgnoreCase))
                {
                    using MemoryStream stream = new(bytes);
                    using XmlReader reader = XmlReader.Create(stream, new() { DtdProcessing = DtdProcessing.Prohibit });
                    XDocument document = XDocument.Load(reader);
                    foreach (XElement project in document.Descendants()
                                 .Where(element => element.Name.LocalName == "Project"))
                    {
                        if (project.Attribute("Path")?.Value is { } projectPath)
                        {
                            Add(projectPath, solutionDirectory);
                        }
                    }
                }
                else if (Path.GetExtension(solution).Equals(".slnf", StringComparison.OrdinalIgnoreCase))
                {
                    using JsonDocument document = JsonDocument.Parse(bytes,
                        new JsonDocumentOptions
                        { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    JsonElement root = document.RootElement.GetProperty("solution");
                    string solutionPath = root.GetProperty("path").GetString() ?? string.Empty;
                    string referencedSolutionPath =
                        workspace.RequirePath(Path.GetFullPath(NormalizeSeparators(solutionPath), solutionDirectory));
                    if (!workspace.HasFile(referencedSolutionPath) || Path.GetExtension(referencedSolutionPath)
                            .Equals(".slnf", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            "Solution filter must reference a .sln or .slnx file inside the Workspace.");
                    }

                    if (root.TryGetProperty("projects", out JsonElement projectList))
                    {
                        foreach (JsonElement project in projectList.EnumerateArray())
                        {
                            if (project.ValueKind == JsonValueKind.String)
                            {
                                string projectPath = project.GetString() ?? string.Empty;
                                Add(projectPath, Path.GetDirectoryName(referencedSolutionPath)!);
                            }
                        }
                    }
                }
                else
                {
                    foreach (string line in text.Split('\n'))
                    {
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("Project(\"", StringComparison.OrdinalIgnoreCase))
                        {
                            string[] fields = trimmed.Split('"');
                            if (fields.Length >= 7)
                            {
                                Add(fields[5], solutionDirectory);
                            }
                        }
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                              or InvalidDataException or XmlException or
                                              KeyNotFoundException or InvalidOperationException or ArgumentException)
            {
                diagnostics.Add(new("invalid-solution", solution, error.Message));
            }

            void Add(string path, string directory)
            {
                string extension = Path.GetExtension(path);
                if (!ProjectExtensions.Contains(extension))
                {
                    if (extension.Length > 0)
                    {
                        diagnostics.Add(new("unsupported-solution-project-type", solution,
                            "Solution contains an unsupported project type: " + extension +
                            ". Select a .NET project or compatible solution filter."));
                    }

                    return;
                }

                string full = Path.GetFullPath(NormalizeSeparators(path), directory);
                result.Add(new(solution, workspace.Relative(workspace.RequirePath(full)), []));
            }
        }

        return
        [
            .. result.DistinctBy(item => (item.SolutionFile, item.ProjectFile))
                .OrderBy(item => item.SolutionFile, StringComparer.Ordinal)
                .ThenBy(item => item.ProjectFile, StringComparer.Ordinal)
        ];
    }

    private static string? FindDiscoveredPath(string[] paths, string requested, EcosystemWorkspace workspace) =>
        paths.FirstOrDefault(path => path.Equals(requested, StringComparison.Ordinal)) ??
        (workspace.HasFile(requested)
            ? paths.FirstOrDefault(path => path.Equals(requested, StringComparison.OrdinalIgnoreCase))
            : null);

    private static Dictionary<string, string[]> GroupSolutionFiles(ImmutableArray<DotNetSolutionProject> solutions) =>
        solutions.GroupBy(item => item.ProjectFile, StringComparer.Ordinal).ToDictionary(group => group.Key,
            group => group.Select(item => item.SolutionFile).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    private static ImmutableArray<DotNetProjectDiagnostic> OrderedDiagnostics(
        IEnumerable<DotNetProjectDiagnostic> diagnostics) =>
    [
        .. diagnostics.Distinct().OrderBy(item => item.Path, StringComparer.Ordinal)
            .ThenBy(item => item.Code, StringComparer.Ordinal)
            .ThenBy(item => item.Message, StringComparer.Ordinal).ThenBy(item => item.IsError)
    ];

    private static Dictionary<string, string?> ToNullableEnvironment(IReadOnlyDictionary<string, string>? environment)
    {
        Dictionary<string, string?> result = environment is null
            ? []
            : environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
        foreach (string key in Environment.GetEnvironmentVariables().Keys.OfType<string>().Concat(result.Keys)
                     .ToArray())
        {
            if (key.StartsWith("NuGetPackageSourceCredentials_", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("CMAKEWORKFLOW_NUGET_CREDENTIALS_FILE", StringComparison.OrdinalIgnoreCase))
            {
                result[key] = null;
            }
        }

        return result;
    }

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
            ? configuredPath
            : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string fileName = OperatingSystem.IsWindows() && !Path.HasExtension(executable)
            ? executable + ".exe"
            : executable;
        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                FileInfo info = new(Path.GetFullPath(candidate));
                return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
            }
        }

        throw new FileNotFoundException("The admitted dotnet executable is not a rooted path or present on PATH.",
            executable);
    }

    private static string ResolveWorkerDirectory(string applicationDirectory)
    {
        string nested = Path.Combine(applicationDirectory, "dotnet-worker");
        return File.Exists(Path.Combine(nested, "CMakeWorkflow.DotNet.MSBuildWorker.dll"))
            ? nested
            : applicationDirectory;
    }

    private static ImmutableDictionary<string, string> BuildGlobalProperties(DotNetProjectQuery query)
    {
        ImmutableDictionary<string, string>.Builder result =
            ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in query.GlobalProperties)
        {
            if (string.IsNullOrWhiteSpace(key) || key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Global properties must have a non-MSBuild-reserved name.", nameof(query));
            }

            if (result.TryGetValue(key, out string? previous) && previous != value)
            {
                throw new InvalidDataException(
                    "Conflicting values were specified for the case-insensitive MSBuild global property " + key + ".");
            }

            result[key.ToUpperInvariant()] = value;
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
                result[name.ToUpperInvariant()] = value;
            }
        }
    }

    private static string NormalizeSeparators(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static string Bound(string value) => value.Length <= 8192 ? value : value[..8192];
}
