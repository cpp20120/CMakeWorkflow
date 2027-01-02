using System.CommandLine;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;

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
