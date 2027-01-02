using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Host.Sessions;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Tooling.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        return args switch
        {
            ["serve", ..] => ServeAsync(args, administration, ct),
            ["service", .. string[] tail] => HostServiceCommand.ExecuteAsync(tail, ct),
            _ => HostClientCommand.ExecuteAsync(args, ct)
        };
    }

    private static async Task<int> ServeAsync(string[] args, IWorkspaceAdministration? administration,
        CancellationToken ct)
    {
        string? endpoint = null;
        bool stdio = false;
        string? budget = null, parallelism = null, queue = null;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--endpoint" when i + 1 < args.Length: endpoint = args[++i]; break;
                case "--stdio" when !stdio: stdio = true; break;
                case "--cpu-budget" when i + 1 < args.Length && budget is null: budget = args[++i]; break;
                case "--build-parallelism" when i + 1 < args.Length && parallelism is null: parallelism = args[++i]; break;
                case "--queue-permits" when i + 1 < args.Length && queue is null: queue = args[++i]; break;
                default: throw new ArgumentException($"Invalid host option: {args[i]}");
            }
        }

        HostResourceOptions? resources = HostResourceConfiguration.Read(budget, parallelism, queue);
        if (stdio)
        {
            if (endpoint is not null || resources is not null)
            {
                throw new ArgumentException("--stdio cannot be combined with --endpoint or persistent resource options.");
            }

            using IHost host = HostApplicationComposition.CreateBuilder().Build();
            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            await HostServer.RunStdioAsync(input, output, administration, ct,
                host.Services.GetRequiredService<ILoggerFactory>(),
                host.Services.GetRequiredService<Func<string, ToolingService>>(),
                host.Services.GetRequiredService<HostOperationComposition>(),
                host.Services.GetRequiredService<HostEcosystemServices>());
            return 0;
        }

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ArgumentException("--endpoint is required.");
        }

        await PersistentHostLifetime.RunAsync(endpoint, administration, resources, ct);
        return 0;
    }
}