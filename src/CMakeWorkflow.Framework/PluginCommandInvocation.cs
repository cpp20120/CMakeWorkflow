using CMakeWorkflow.PluginSdk;

namespace CMakeWorkflow.Framework;

/// <summary>Invokes a provisionally versioned command in a lazily activated and drained plugin session.</summary>
public static class PluginCommandInvocation
{
    public static async Task<TextCommandResult> InvokeAsync(PluginModuleCatalog catalog, string moduleId,
        string commandId, Version minimumVersion, TextCommandRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        ArgumentNullException.ThrowIfNull(minimumVersion);
        ArgumentNullException.ThrowIfNull(request);
        TextCommandResult? result = null;
        await using PluginModuleSession session = await catalog.ActivateAsync(moduleId, cancellationToken).ConfigureAwait(false);
        await session.InvokeKeyedAsync<IApplicationCommand<TextCommandRequest, TextCommandResult>>(moduleId, commandId,
            async (command, ct) =>
            {
                ApplicationCommandDescriptor descriptor = command.Descriptor;
                if (descriptor.Id != commandId || descriptor.Version.Major != minimumVersion.Major || descriptor.Version < minimumVersion)
                {
                    throw new InvalidOperationException($"Incompatible command '{commandId}' {descriptor.Version}; required {minimumVersion}.");
                }

                result = await command.ExecuteAsync(request, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        return result ?? throw new InvalidDataException("Plugin returned no command result.");
    }
}
