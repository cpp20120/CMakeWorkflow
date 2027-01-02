using System.CommandLine;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Commands;

internal static class PluginExtensionCommand
{
    private static ParserConfiguration ParserConfiguration() => new()
    {
        EnablePosixBundling = false,
        ResponseFileTokenReplacer = null
    };

    internal static async Task<int> DiscoverAsync(string[] args, CancellationToken ct)
    {
        Argument<string[]> assemblies = new("trusted-assemblies") { Arity = ArgumentArity.OneOrMore };
        Command parser = new("discover", "Inspect explicitly trusted plugin assembly metadata without activation");
        parser.Arguments.Add(assemblies);
        ParseResult parsed = parser.Parse(args, ParserConfiguration());
        if (parsed.Errors.Count != 0)
        {
            await Console.Error.WriteLineAsync("Usage: CMakeWorkflow plugin discover TRUSTED_ASSEMBLY ...");
            return 2;
        }

        ct.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(parsed.GetValue(assemblies) ?? [], []);
        foreach (ModuleDescriptor module in catalog.Graph.Ordered)
        {
            await Console.Out.WriteLineAsync($"{module.Id}	{module.Version}	{module.RequiredContractVersion}");
        }

        return 0;
    }

    internal static async Task<int> ComposeBinaryAsync(string[] args, CancellationToken ct)
    {
        int separator = Array.IndexOf(args, "--");
        string[] hostArgs = separator < 0 ? args : args[..separator];
        string[] commandArgs = separator < 0 ? [] : args[(separator + 1)..];
        Argument<string> module = new("module") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> provider = new("provider") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> version = new("minimum-version") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> output = new("output-frame") { Arity = ArgumentArity.ExactlyOne };
        Option<string[]> assemblies = new("--assembly") { Required = true, Arity = ArgumentArity.OneOrMore };
        Command parser = new("compose-binary", "Compose a typed workflow via a trusted registered provider");
        parser.Arguments.Add(module);
        parser.Arguments.Add(provider);
        parser.Arguments.Add(version);
        parser.Arguments.Add(output);
        parser.Options.Add(assemblies);
        ParseResult parsed = parser.Parse(hostArgs, ParserConfiguration());
        if (parsed.Errors.Count != 0 || !Version.TryParse(parsed.GetValue(version), out Version? minimumVersion))
        {
            await Console.Error.WriteLineAsync("Usage: CMakeWorkflow plugin compose-binary MODULE PROVIDER MIN_VERSION OUTPUT --assembly TRUSTED_ASSEMBLY [-- ARG ...]");
            return 2;
        }

        ct.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(parsed.GetValue(assemblies) ?? [], [typeof(DockerWorkflowDefinition).Assembly]);
        string moduleId = parsed.GetValue(module)!;
        string providerId = parsed.GetValue(provider)!;
        DockerWorkflowDefinition? graph = null;
        await using (PluginModuleSession session = await catalog.ActivateAsync(moduleId, ct))
        {
            await session.InvokeKeyedAsync<IApplicationCommand<TextCommandRequest, DockerWorkflowDefinition>>(moduleId, providerId,
                async (command, cancellation) =>
                {
                    ApplicationCommandDescriptor descriptor = command.Descriptor;
                    if (descriptor.Id != providerId || descriptor.Version.Major != minimumVersion.Major || descriptor.Version < minimumVersion)
                    {
                        throw new InvalidOperationException("Incompatible workflow provider version or identity.");
                    }

                    graph = await command.ExecuteAsync(new TextCommandRequest(commandArgs), cancellation);
                }, ct);
        }

        string destination = Path.GetFullPath(parsed.GetValue(output)!);
        ProcessWorkflowManifest plan = ProcessWorkflowDomain.ValidatePlan(ProcessWorkflowDomain.FromDockerDefinition(
            graph ?? throw new InvalidDataException("Plugin returned no workflow graph.")), new WorkspaceReadPaths(Path.GetDirectoryName(destination)!));
        string hash = await WorkflowCliCommand.PublishBinaryFrameAsync(NativeProcessInput.EncodeDockerSubmission(plan), destination, ct);
        await Console.Out.WriteLineAsync(hash);
        return 0;
    }

    internal static async Task<int> InvokeAsync(string[] args, CancellationToken ct)
    {
        int separator = Array.IndexOf(args, "--");
        string[] hostArgs = separator < 0 ? args : args[..separator];
        string[] commandArgs = separator < 0 ? [] : args[(separator + 1)..];
        Argument<string> module = new("module") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> command = new("command") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> version = new("minimum-version") { Arity = ArgumentArity.ExactlyOne };
        Option<string[]> assemblies = new("--assembly") { Required = true, Arity = ArgumentArity.OneOrMore };
        Command parser = new("invoke", "Invoke a command registered by an explicitly trusted plugin");
        parser.Arguments.Add(module);
        parser.Arguments.Add(command);
        parser.Arguments.Add(version);
        parser.Options.Add(assemblies);
        ParseResult parsed = parser.Parse(hostArgs, ParserConfiguration());
        if (parsed.Errors.Count != 0 || !Version.TryParse(parsed.GetValue(version), out Version? minimumVersion))
        {
            await Console.Error.WriteLineAsync("Usage: CMakeWorkflow plugin invoke MODULE COMMAND MIN_VERSION --assembly TRUSTED_ASSEMBLY [--assembly TRUSTED_DEPENDENCY] [-- ARG ...]");
            return 2;
        }

        ct.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(parsed.GetValue(assemblies) ?? [], []);
        TextCommandResult result = await PluginCommandInvocation.InvokeAsync(catalog, parsed.GetValue(module)!,
            parsed.GetValue(command)!, minimumVersion, new TextCommandRequest(commandArgs), ct);
        await Console.Out.WriteAsync(result.Output);
        await Console.Error.WriteAsync(result.Diagnostic);
        return result.ExitCode;
    }
}
