using CMakeWorkflow.Core;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.DotNet.ProjectModel;

internal static class DotNetDiagnosticWorker
{
    private static readonly TimeSpan InspectionTimeout = TimeSpan.FromMinutes(2);

    internal static async Task<(string Json, long Bytes, string Sha256)> RunAsync(EcosystemWorkspace workspace,
        string source, string dotnetExecutable, IReadOnlyDictionary<string, string> environment,
        string? sdkVersion, string mode, long maximumSourceBytes, int maximumResponseBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(environment);
        if (!Path.IsPathFullyQualified(dotnetExecutable) || !File.Exists(dotnetExecutable))
        {
            throw new InvalidDataException("The admitted dotnet executable must be an existing absolute path.");
        }

        string host = Path.GetFullPath(dotnetExecutable);
        const string workerFile = "CMakeWorkflow.DotNet.MSBuildWorker.dll";
        string nestedWorkerDirectory = Path.Combine(AppContext.BaseDirectory, "dotnet-worker");
        string workerDirectory = File.Exists(Path.Combine(nestedWorkerDirectory, workerFile))
            ? nestedWorkerDirectory
            : AppContext.BaseDirectory;
        string worker = Path.Combine(workerDirectory, workerFile);
        string deps = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.deps.json");
        string runtime = Path.Combine(workerDirectory, "CMakeWorkflow.DotNet.MSBuildWorker.runtimeconfig.json");
        if (!File.Exists(worker) || !File.Exists(deps) || !File.Exists(runtime))
        {
            throw new InvalidDataException("The packaged .NET diagnostic worker is unavailable.");
        }

        List<string> args = ["exec", "--depsfile", deps, "--runtimeconfig", runtime, worker];
        if (sdkVersion is not null)
        {
            if (!sdkVersion.StartsWith("10.", StringComparison.Ordinal) ||
                sdkVersion.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-')))
            {
                throw new InvalidDataException(
                    "The diagnostic worker requires an admitted .NET 10 SDK for MSBuild binlog replay.");
            }

            string sdkDirectory = Path.Combine(Path.GetDirectoryName(host)!, "sdk", sdkVersion);
            if (!File.Exists(Path.Combine(sdkDirectory, "Microsoft.Build.dll")))
            {
                throw new InvalidDataException("The admitted SDK MSBuild assembly is unavailable.");
            }

            args.AddRange(["--msbuild-bin", sdkDirectory]);
        }

        DirectoryInfo temporary = Directory.CreateTempSubdirectory("cmwf-dotnet-diagnostic-");
        try
        {
            string snapshot = Path.Combine(temporary.FullName, sdkVersion is null ? "input.nettrace" : "input.binlog");
            long bytes;
            await using (FileStream destination = new(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await workspace.CopyMetadataAsync(source, destination, maximumSourceBytes, cancellationToken);
                bytes = destination.Length;
            }

            if (bytes == 0)
            {
                throw new InvalidDataException("The .NET diagnostic input is empty.");
            }

            string sha256 = await CommandExecution.Sha256Async(snapshot, cancellationToken);
            args.AddRange([mode, snapshot]);
            Dictionary<string, string?> childEnvironment = environment.ToDictionary(pair => pair.Key,
                pair => (string?)pair.Value, StringComparer.Ordinal);
            // These switches would add code or diagnostics to the inspector itself.
            foreach (string key in new[]
                     {
                         "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE",
                         "CORECLR_ENABLE_PROFILING", "DOTNET_ENABLE_PROFILING", "DOTNET_EnableEventPipe"
                     })
            {
                childEnvironment[key] = null;
            }

            CommandResult result = await CommandExecution.RunBoundedAsync(host, args, temporary.FullName,
                InspectionTimeout, childEnvironment, maximumResponseBytes, 8192, cancellationToken);
            return result.TimedOut
                ? throw new InvalidDataException(".NET diagnostic inspection exceeded its two-minute time limit.")
                : result.ExitCode != 0 || result.Stdout is not { Length: > 0 } json
                ? throw new InvalidDataException(
                    "The .NET diagnostic worker could not read the selected evidence (exit " + result.ExitCode + ").")
                : ((string Json, long Bytes, string Sha256))(json, bytes, sha256);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }
}