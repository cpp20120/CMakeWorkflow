using System.Text.Json;
using CMakeWorkflow.CMake;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Serialization;

namespace CMakeWorkflow.Commands;

/// <summary>Runs direct target commands under the existing build-tree or prepared-caller ownership contract.</summary>
internal static class TargetCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is not ("build" or "invoke" or "run" or "resolve"))
        {
            return CliUsage.Write();
        }

        string command = args[0];
        string? buildDir = null, targetName = null, config = null, controller = null;
        bool prepared = false, json = false;
        List<string> runArgs = [];
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--build-dir" when i + 1 < args.Length: buildDir = args[++i]; break;
                case "--target" when i + 1 < args.Length: targetName = args[++i]; break;
                case "--config" when i + 1 < args.Length: config = args[++i]; break;
                case "--controller-build-dir" when i + 1 < args.Length: controller = args[++i]; break;
                case "--prepared": prepared = true; break;
                case "--json" when command == "resolve": json = true; break;
                case "--" when command == "run":
                    runArgs.AddRange(args[(i + 1)..]);
                    i = args.Length;
                    break;
                default: throw new ArgumentException($"Invalid option: {args[i]}");
            }
        }

        if (string.IsNullOrWhiteSpace(buildDir) || string.IsNullOrWhiteSpace(targetName))
        {
            throw new ArgumentException("--build-dir and --target are required.");
        }

        if (command is "resolve" or "invoke" && prepared)
        {
            throw new ArgumentException("--prepared is only valid with build/run.");
        }

        buildDir = BuildTreeOwnership.CanonicalPath(buildDir);
        if (!prepared && command != "resolve")
        {
            BuildTreeOwnership.RejectController(buildDir, controller);
            return await RunStandaloneAsync(command, buildDir, targetName, config, runArgs, ct);
        }

        // Prepared calls run under the native caller's DEPENDS/ownership contract.
        // Taking our lock here could deadlock an explicit invoke of that bridge.
        CMakeTargetRef target = await CMakeConfiguration.ResolveAsync(
            new CMakeTargetRef(buildDir, targetName, config), ct);
        BuiltArtifact artifact = command == "resolve"
            ? await CMakeFileApi.ResolveExecutableAsync(target, ct)
            : await new PreparedCMakeBuildContext().EnsureBuiltAsync(target, ct);
        await Console.Error.WriteLineAsync(
            $"[CMakeWorkflow] {target.Target} ({target.Configuration ?? "default"}) => {artifact.ExecutablePath}");
        if (json)
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new TargetResolutionView(1,
                    target.BuildDirectory, target.Target, target.Configuration, artifact.ExecutablePath),
                WorkflowProtocolJson.Default.TargetResolutionView));
        }

        if (command == "run")
        {
            if (!File.Exists(artifact.ExecutablePath))
            {
                throw new FileNotFoundException("Built executable is missing.", artifact.ExecutablePath);
            }

            await ProcessRunner.RunAsync(artifact.ExecutablePath, runArgs, target.BuildDirectory, ct);
        }

        return 0;
    }

    private static async Task<int> RunStandaloneAsync(string command, string buildDir, string target,
        string? configuration,
        List<string> arguments, CancellationToken ct)
    {
        string buildNode = command == "invoke" ? "invoke" : "build";
        WorkflowDocument request = new()
        {
            SchemaVersion = 2,
            Contexts =
            {
                ["target"] = new() { BuildDirectory = buildDir, Mode = "adopt", Configuration = configuration }
            },
            Nodes = [new() { Id = buildNode, Kind = buildNode, Context = "target", Target = target }]
        };
        if (command == "run")
        {
            request.Nodes.Add(new() { Id = "run", Kind = "run", From = buildNode, Arguments = arguments });
        }

        string output = Path.Combine(buildDir, ".cmakeworkflow", "target-runs", Guid.NewGuid().ToString("N"));
        int code = await WorkflowCommand.RunPreparedAsync(request, Path.Combine(output, "target-workflow.json"),
            output, null, directory => Console.Error.WriteLine($"[CMakeWorkflow] Results: {directory}"), ct);
        WorkflowReport report = (await WorkflowQueries.ReportAsync(output, CancellationToken.None)).Report;
        foreach (NodeResult node in report.Nodes)
        {
            await WriteOutputAsync(output, node.Stdout, Console.Out);
            await WriteOutputAsync(output, node.Stderr, Console.Error);
        }

        return code;
    }

    private static async Task WriteOutputAsync(string directory, string? filename, TextWriter writer)
    {
        if (filename is not null && File.Exists(Path.Combine(directory, filename)))
        {
            using StreamReader input = File.OpenText(Path.Combine(directory, filename));
            char[] buffer = new char[4096];
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory())) != 0)
            {
                await writer.WriteAsync(buffer.AsMemory(0, count));
            }
        }
    }
}