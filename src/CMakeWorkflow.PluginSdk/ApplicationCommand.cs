namespace CMakeWorkflow.PluginSdk;

/// <summary>Versioned, presentation-independent identity of an application command.</summary>
public sealed record ApplicationCommandDescriptor
{
    public ApplicationCommandDescriptor(string id, Version version, string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        Id = id;
        Version = version;
        Description = description;
    }

    public string Id { get; }
    public Version Version { get; }
    public string Description { get; }
}

/// <summary>A typed application operation, independent of CLI parsing and presentation.</summary>
/// <remarks>Command activation and DI scopes belong to the application or plugin runtime,
/// and cancellation belongs to the invoking caller. Contracts remain provisional.</remarks>
public interface IApplicationCommand<in TRequest, TResult>
{
    ApplicationCommandDescriptor Descriptor { get; }
    Task<TResult> ExecuteAsync(TRequest request, CancellationToken cancellationToken);
}

/// <summary>Presentation-neutral token input for an application CLI extension.</summary>
public sealed class TextCommandRequest
{
    public TextCommandRequest(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        Arguments = Array.AsReadOnly(arguments.ToArray());
    }

    public System.Collections.ObjectModel.ReadOnlyCollection<string> Arguments { get; }
}

/// <summary>Result data rather than a console dependency. The host chooses how to present it.</summary>
public sealed record TextCommandResult(int ExitCode, string Output, string Diagnostic = "");
