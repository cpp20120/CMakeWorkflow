using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Host.Transport;
using Microsoft.Extensions.Logging;

namespace CMakeWorkflow.Host;

/// <summary>CLI Host composition entry point; non-serving commands delegate to the Host RPC adapters.</summary>
/// <remarks>The namespace is retained for source compatibility; this implementation belongs to Hosting.</remarks>
public static class HostCommand
{
    public static Task<int> ExecuteAsync(string[] args, CancellationToken ct) => ExecuteAsync(args, null, ct);

    internal static Task<int> ExecuteAsync(string[] args, IWorkspaceAdministration? administration,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args is ["serve", ..]
            ? ServeAsync(args, administration, ct)
            : HostClientCommand.ExecuteAsync(args, ct);
    }

    private static async Task<int> ServeAsync(string[] args, IWorkspaceAdministration? administration,
        CancellationToken ct)
    {
        string? endpoint = null;
        bool stdio = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--endpoint" when i + 1 < args.Length: endpoint = args[++i]; break;
                case "--stdio" when !stdio: stdio = true; break;
                default: throw new ArgumentException($"Invalid host option: {args[i]}");
            }
        }

        if (stdio)
        {
            if (endpoint is not null)
            {
                throw new ArgumentException("--stdio cannot be combined with --endpoint.");
            }

            using ILoggerFactory logging = HostLogging.CreateFactory();
            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            await HostServer.RunStdioAsync(input, output, administration, ct, logging);
            return 0;
        }

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ArgumentException("--endpoint is required.");
        }

        await PersistentHostLifetime.RunAsync(endpoint, administration, ct);
        return 0;
    }
}