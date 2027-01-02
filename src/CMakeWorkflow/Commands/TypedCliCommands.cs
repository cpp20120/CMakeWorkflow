using System.CommandLine;
using System.Text.Json;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.PluginSdk;

namespace CMakeWorkflow.Commands;

// These commands use the standard parser for typed positional binding on
// compatible tokens. An exact historical shape check prevents new help,
// alias, argument-order or response-file behavior from changing old scripts.
internal static class TypedCliCommands
{
    private static ParserConfiguration LegacyConfiguration() => new()
    {
        EnablePosixBundling = false,
        ResponseFileTokenReplacer = null
    };

    internal static async Task<int> InspectAsync(IApplicationCommand<ContextInspectArguments, ObservedBuildContext> command,
        string[] args, CancellationToken ct)
    {
        if (args is not ([string] or [string, "--json"]))
        {
            return CliUsage.Write();
        }

        // The compatible shape is fixed above. Historical paths beginning
        // with an option marker are still literal positional paths.
        string rawDirectory = args[0];
        Argument<string> path = new("directory") { Arity = ArgumentArity.ExactlyOne };
        Option<bool> json = new("--json");
        Command parser = new("inspect", command.Descriptor.Description);
        parser.Arguments.Add(path);
        parser.Options.Add(json);
        ParseResult parsed = parser.Parse(args, LegacyConfiguration());
        string boundDirectory = parsed.Errors.Count == 0 && !rawDirectory.StartsWith('-')
            ? parsed.GetValue(path) ?? rawDirectory
            : rawDirectory;

        ObservedBuildContext result = await command.ExecuteAsync(new(boundDirectory), ct);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, WorkflowJson.Default.ObservedBuildContext));
        return 0;
    }

    internal static async Task<int> AuthorAsync(IApplicationCommand<PluginAuthorArguments, PluginAuthorResult> command,
        string[] args, CancellationToken ct)
    {
        if (args is not [string rawAssembly, string rawOutput])
        {
            return CliUsage.Write();
        }

        Argument<string> assembly = new("assembly") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> output = new("output") { Arity = ArgumentArity.ExactlyOne };
        Command parser = new("author", command.Descriptor.Description);
        parser.Arguments.Add(assembly);
        parser.Arguments.Add(output);
        ParseResult parsed = parser.Parse(args, LegacyConfiguration());
        bool compatible = parsed.Errors.Count == 0 && !rawAssembly.StartsWith('-') && !rawOutput.StartsWith('-');
        PluginAuthorResult result = await command.ExecuteAsync(new(
            compatible ? parsed.GetValue(assembly) ?? rawAssembly : rawAssembly,
            compatible ? parsed.GetValue(output) ?? rawOutput : rawOutput), ct);
        return result.ExitCode;
    }
}

internal sealed record ContextInspectArguments(string Directory);

internal sealed class ContextInspectionCommand : IApplicationCommand<ContextInspectArguments, ObservedBuildContext>
{
    public ApplicationCommandDescriptor Descriptor { get; } = new("context.inspect", new Version(1, 0), "Inspect a configured build context");

    public Task<ObservedBuildContext> ExecuteAsync(ContextInspectArguments request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CMakeInspection.InspectAsync(BuildTreeOwnership.CanonicalPath(request.Directory), cancellationToken);
    }
}

internal sealed record PluginAuthorArguments(string Assembly, string Output);
internal sealed record PluginAuthorResult(int ExitCode, string OutputPath);
