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

    internal static async Task<int> DiscoverAsync(IApplicationCommand<PluginDiscoveryArguments, IReadOnlyList<ModuleDescriptor>> command,
        string[] args, CancellationToken ct)
    {
        Argument<string[]> assemblies = new("trusted-assemblies") { Arity = ArgumentArity.OneOrMore };
        Command parser = new("discover", command.Descriptor.Description);
        parser.Arguments.Add(assemblies);
        ParseResult parsed = parser.Parse(args, ParserConfiguration());
        if (parsed.Errors.Count != 0)
        {
            await Console.Error.WriteLineAsync("Usage: CMakeWorkflow plugin discover TRUSTED_ASSEMBLY ...");
            return 2;
        }

        IReadOnlyList<ModuleDescriptor> modules = await command.ExecuteAsync(new(parsed.GetValue(assemblies) ?? []), ct);
        foreach (ModuleDescriptor module in modules)
        {
            await Console.Out.WriteLineAsync($"{module.Id}	{module.Version}	{module.RequiredContractVersion}");
        }

        return 0;
    }

    internal static async Task<int> ComposeBinaryAsync(IApplicationCommand<PluginComposeArguments, string> command,
        string[] args, CancellationToken ct)
    {
        int separator = Array.IndexOf(args, "--");
        string[] hostArgs = separator < 0 ? args : args[..separator];
        string[] commandArgs = separator < 0 ? [] : args[(separator + 1)..];
        Argument<string> module = new("module") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> provider = new("provider") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> version = new("minimum-version") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> output = new("output-frame") { Arity = ArgumentArity.ExactlyOne };
        Option<string[]> assemblies = new("--assembly") { Required = true, Arity = ArgumentArity.OneOrMore };
        Command parser = new("compose-binary", command.Descriptor.Description);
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

        string hash = await command.ExecuteAsync(new(parsed.GetValue(module)!, parsed.GetValue(provider)!, minimumVersion,
            parsed.GetValue(output)!, parsed.GetValue(assemblies) ?? [], new TextCommandRequest(commandArgs)), ct);
        await Console.Out.WriteLineAsync(hash);
        return 0;
    }

    internal static async Task<int> InvokeAsync(IApplicationCommand<PluginInvokeArguments, TextCommandResult> operation,
        string[] args, CancellationToken ct)
    {
        int separator = Array.IndexOf(args, "--");
        string[] hostArgs = separator < 0 ? args : args[..separator];
        string[] commandArgs = separator < 0 ? [] : args[(separator + 1)..];
        Argument<string> module = new("module") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> command = new("command") { Arity = ArgumentArity.ExactlyOne };
        Argument<string> version = new("minimum-version") { Arity = ArgumentArity.ExactlyOne };
        Option<string[]> assemblies = new("--assembly") { Required = true, Arity = ArgumentArity.OneOrMore };
        Command parser = new("invoke", operation.Descriptor.Description);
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

        TextCommandResult result = await operation.ExecuteAsync(new(parsed.GetValue(module)!, parsed.GetValue(command)!,
            minimumVersion, parsed.GetValue(assemblies) ?? [], new TextCommandRequest(commandArgs)), ct);
        await Console.Out.WriteAsync(result.Output);
        await Console.Error.WriteAsync(result.Diagnostic);
        return result.ExitCode;
    }
}

// The CLI binder/presenter uses the same scoped application command contract as
// built-in typed operations and the independently activated plugin providers.
internal sealed record PluginDiscoveryArguments(IReadOnlyList<string> Assemblies);
internal sealed record PluginInvokeArguments(string ModuleId, string CommandId, Version MinimumVersion,
    IReadOnlyList<string> Assemblies, TextCommandRequest Request);
internal sealed record PluginComposeArguments(string ModuleId, string ProviderId, Version MinimumVersion,
    string OutputPath, IReadOnlyList<string> Assemblies, TextCommandRequest Request);

internal sealed class PluginDiscoveryOperation : IApplicationCommand<PluginDiscoveryArguments, IReadOnlyList<ModuleDescriptor>>
{
    public ApplicationCommandDescriptor Descriptor { get; } = new("plugin.discover", new Version(1, 0),
        "Inspect explicitly trusted plugin assembly metadata without activation");

    public Task<IReadOnlyList<ModuleDescriptor>> ExecuteAsync(PluginDiscoveryArguments request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(request.Assemblies, []);
        return Task.FromResult<IReadOnlyList<ModuleDescriptor>>(catalog.Graph.Ordered);
    }
}

internal sealed class PluginInvokeOperation : IApplicationCommand<PluginInvokeArguments, TextCommandResult>
{
    public ApplicationCommandDescriptor Descriptor { get; } = new("plugin.invoke", new Version(1, 0),
        "Invoke a command registered by an explicitly trusted plugin");

    public Task<TextCommandResult> ExecuteAsync(PluginInvokeArguments request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(request.Assemblies, []);
        return PluginCommandInvocation.InvokeAsync(catalog, request.ModuleId, request.CommandId, request.MinimumVersion,
            request.Request, cancellationToken);
    }
}

internal sealed class PluginComposeOperation : IApplicationCommand<PluginComposeArguments, string>
{
    public ApplicationCommandDescriptor Descriptor { get; } = new("plugin.compose-binary", new Version(1, 0),
        "Compose a typed workflow via a trusted registered provider");

    public async Task<string> ExecuteAsync(PluginComposeArguments request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        PluginModuleCatalog catalog = PluginModuleCatalog.DiscoverAssemblies(request.Assemblies, [typeof(DockerWorkflowDefinition).Assembly]);
        string moduleId = request.ModuleId;
        string providerId = request.ProviderId;
        DockerWorkflowDefinition? graph = null;
        await using (PluginModuleSession session = await catalog.ActivateAsync(moduleId, cancellationToken))
        {
            await session.InvokeKeyedAsync<IApplicationCommand<TextCommandRequest, DockerWorkflowDefinition>>(moduleId, providerId,
                async (command, cancellation) =>
                {
                    ApplicationCommandDescriptor descriptor = command.Descriptor;
                    if (descriptor.Id != providerId || descriptor.Version.Major != request.MinimumVersion.Major || descriptor.Version < request.MinimumVersion)
                    {
                        throw new InvalidOperationException("Incompatible workflow provider version or identity.");
                    }

                    graph = await command.ExecuteAsync(request.Request, cancellation);
                }, cancellationToken);
        }

        string destination = Path.GetFullPath(request.OutputPath);
        ProcessWorkflowManifest plan = ProcessWorkflowDomain.ValidatePlan(ProcessWorkflowDomain.FromDockerDefinition(
            graph ?? throw new InvalidDataException("Plugin returned no workflow graph.")), new WorkspaceReadPaths(Path.GetDirectoryName(destination)!));
        return await WorkflowCliCommand.PublishBinaryFrameAsync(NativeProcessInput.EncodeDockerSubmission(plan), destination, cancellationToken);
    }
}
