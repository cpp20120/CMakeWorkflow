using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.DotNet.ProjectModel;

/// <summary>Replays a binlog in the isolated framework-dependent worker bound to the selected SDK.</summary>
public static class DotNetBinlogInspector
{
    private static readonly TimeSpan InspectionTimeout = TimeSpan.FromMinutes(2);
    private const int MaximumResponseBytes = 32 * 1024 * 1024;
    private const int MaximumEvents = 500_000;
    private const int MaximumMessageCharacters = 32_768;

    /// <summary>Returns the structured MSBuild event stream. Messages may contain sensitive build data.</summary>
    public static async Task<DotNetBinlogInspection> InspectAsync(EcosystemWorkspace workspace, string binlog,
        string dotnetExecutable, IReadOnlyDictionary<string, string> environment, string sdkVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(binlog);
        ArgumentException.ThrowIfNullOrWhiteSpace(dotnetExecutable);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(sdkVersion);
        if (sdkVersion.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-')))
        {
            throw new ArgumentException("The selected SDK version is invalid.", nameof(sdkVersion));
        }

        string path = workspace.RequirePath(binlog);
        FileInfo sourceFile = new(path);
        if (!sourceFile.Exists || sourceFile.Length is < 1 or > 512L * 1024 * 1024)
        {
            throw new InvalidDataException("MSBuild binary log must exist and be at most 512 MiB.");
        }

        string host = ResolveDotNetExecutable(dotnetExecutable);
        string sdkDirectory = Path.Combine(Path.GetDirectoryName(host)!, "sdk", sdkVersion);
        const string workerFile = "CMakeWorkflow.DotNet.MSBuildWorker.dll";
        string nestedWorkerDirectory = Path.Combine(AppContext.BaseDirectory, "dotnet-worker");
        string workerDirectory = File.Exists(Path.Combine(nestedWorkerDirectory, workerFile))
            ? nestedWorkerDirectory : AppContext.BaseDirectory;
        string worker = Path.Combine(workerDirectory, workerFile);
        string deps = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.deps.json");
        string runtime = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.runtimeconfig.json");
        if (!File.Exists(worker) || !File.Exists(deps) || !File.Exists(runtime) ||
            !File.Exists(Path.Combine(sdkDirectory, "Microsoft.Build.dll")))
        {
            throw new InvalidDataException("The selected SDK or packaged MSBuild inspection worker is unavailable.");
        }

        List<string> args = ["exec", "--depsfile", deps, "--runtimeconfig", runtime, worker,
            "--msbuild-bin", sdkDirectory, "--binlog", path];
        CommandResult result = await CommandExecution.RunAsync(host, args, workspace.Root,
            InspectionTimeout, ToNullableEnvironment(environment), cancellationToken);
        if (result.TimedOut)
        {
            throw new InvalidDataException("MSBuild binary log replay exceeded its two-minute time limit.");
        }
        if (result.ExitCode != 0)
        {
            throw new InvalidDataException("MSBuild binary log replay failed (" + result.ExitCode + ").");
        }

        string json = result.Stdout ?? "";
        if (json.Length is 0 or > MaximumResponseBytes)
        {
            throw new InvalidDataException("MSBuild binary log worker returned an empty or oversized response.");
        }

        DotNetBinlogInspection inspection = JsonSerializer.Deserialize(json, DotNetWorkflowJson.Default.DotNetBinlogInspection)
            ?? throw new InvalidDataException("MSBuild binary log worker returned no structured response.");
        return inspection.SchemaVersion == 1 && inspection.SourceBytes == sourceFile.Length && !inspection.Events.IsDefault &&
            inspection.Events.Length <= MaximumEvents && !inspection.Events.Any(item => item is null ||
                string.IsNullOrWhiteSpace(item.Kind) || item.Message is null || item.Message.Length > MaximumMessageCharacters)
            ? inspection
            : throw new InvalidDataException("MSBuild binary log worker returned invalid structured evidence.");
    }

    private static string ResolveDotNetExecutable(string executable)
    {
        if (Path.IsPathFullyQualified(executable))
        {
            string fullPath = Path.GetFullPath(executable);
            return File.Exists(fullPath) ? fullPath : throw new FileNotFoundException("The admitted dotnet executable is unavailable.", fullPath);
        }
        throw new InvalidDataException("The admitted dotnet executable must be an absolute path.");
    }

    private static Dictionary<string, string?> ToNullableEnvironment(IReadOnlyDictionary<string, string> environment) =>
        environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);

}
