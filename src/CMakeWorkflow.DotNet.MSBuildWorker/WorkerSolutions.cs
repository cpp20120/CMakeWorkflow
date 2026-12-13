using System.Collections.Immutable;
using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using Microsoft.Build.Construction;
using Microsoft.Build.Exceptions;

namespace CMakeWorkflow.DotNet.MSBuildWorker;

internal static class WorkerSolutions
{
    private const int MaximumSolutionBytes = 1024 * 1024;

    internal static bool IsSolution(string path) =>
        Path.GetExtension(path) is { } extension && (extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                                                     extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                                                     extension.Equals(".slnf", StringComparison.OrdinalIgnoreCase));

    internal static bool IsDotNetProject(string path) =>
        Path.GetExtension(path) is { } extension && (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                                                     extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase) ||
                                                     extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase));

    internal static bool Read(WorkerWorkspace workspace, string path,
        ImmutableArray<DotNetSolutionProject>.Builder members,
        ImmutableArray<DotNetProjectDiagnostic>.Builder diagnostics)
    {
        string reportedPath = workspace.Contains(path) ? workspace.Relative(path) : string.Empty;
        try
        {
            RequireBoundedSolution(workspace, path);
            HashSet<string>? filter = ReadFilter(workspace, path);
            SolutionFile solution = SolutionFile.Parse(path);
            foreach (ProjectInSolution project in solution.ProjectsInOrder)
            {
                if (project.ProjectType == SolutionProjectType.SolutionFolder ||
                    (filter is not null && !filter.Contains(project.AbsolutePath)))
                {
                    continue;
                }

                if (!workspace.Contains(project.AbsolutePath))
                {
                    diagnostics.Add(new("external-solution-project", reportedPath,
                        "Solution membership includes a project outside the authorized Workspace."));
                    continue;
                }

                string projectPath = workspace.Relative(project.AbsolutePath);
                if (!IsDotNetProject(projectPath))
                {
                    diagnostics.Add(new("unsupported-solution-project-type", projectPath,
                        "This project type is outside .NET graph inspection. Select a .NET project or a solution filter containing supported projects."));
                    continue;
                }

                _ = workspace.RequireFile(project.AbsolutePath);
                ImmutableDictionary<string, string> configurations =
                    project.ProjectConfigurations.ToImmutableDictionary(
                        pair => pair.Key, pair => pair.Value.FullName, StringComparer.OrdinalIgnoreCase);
                members.Add(new(reportedPath, projectPath, configurations)
                {
                    ExcludedBuildConfigurations =
                    [
                        .. project.ProjectConfigurations.Where(pair => !pair.Value.IncludeInBuild)
                            .Select(pair => pair.Key).Order(StringComparer.Ordinal)
                    ]
                });
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or InvalidDataException or
                                              InvalidProjectFileException or JsonException or InvalidOperationException
                                              or ArgumentException or KeyNotFoundException)
        {
            diagnostics.Add(
                new("invalid-solution", reportedPath, WorkerRuntime.Bound(exception.Message), IsError: true));
            return false;
        }
    }

    private static HashSet<string>? ReadFilter(WorkerWorkspace workspace, string path)
    {
        if (!Path.GetExtension(path).Equals(".slnf", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        using FileStream stream = File.OpenRead(path);
        using JsonDocument document = JsonDocument.Parse(stream,
            new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        JsonElement filter = document.RootElement.GetProperty("solution");
        string solutionPath =
            Path.GetFullPath(NormalizeSeparators(filter.GetProperty("path").GetString() ?? string.Empty),
                Path.GetDirectoryName(path)!);
        if (Path.GetExtension(solutionPath).Equals(".slnf", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Solution filters must reference a .sln or .slnx file.");
        }

        RequireBoundedSolution(workspace, solutionPath);
        string solutionDirectory = Path.GetDirectoryName(solutionPath)!;
        return filter.GetProperty("projects").EnumerateArray().Select(project =>
                Path.GetFullPath(NormalizeSeparators(project.GetString() ?? string.Empty), solutionDirectory))
            .ToHashSet(workspace.PathComparer);
    }

    private static string NormalizeSeparators(string path) =>
        path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static void RequireBoundedSolution(WorkerWorkspace workspace, string path)
    {
        if (!IsSolution(path) || new FileInfo(workspace.RequireFile(path)).Length > MaximumSolutionBytes)
        {
            throw new InvalidDataException(
                "MSBuild solution must be a supported solution or filter within the one MiB metadata limit.");
        }
    }
}