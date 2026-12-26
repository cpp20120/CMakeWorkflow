using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host;

// Only the application composition layer performs service-manager administration. The runtime remains unchanged.
internal static class HostServiceCommand
{
    internal const string Usage = "host service <plan|install|upgrade|start|stop|restart|status|uninstall> " +
                                  "[--executable PATH] [--account USER (Windows install)] " +
                                  "[--cpu-budget N --build-parallelism N --queue-permits N] [--yes]";

    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        if (args is ["--help"] or [])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        string action = args[0];
        if (action is not ("plan" or "install" or "upgrade" or "start" or "stop" or "restart" or "status" or "uninstall"))
        {
            throw new ArgumentException(Usage);
        }

        bool configure = action is "plan" or "install" or "upgrade";
        string? executable = null, account = null, budget = null, parallelism = null, queue = null;
        bool yes = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--executable" when configure && executable is null && i + 1 < args.Length: executable = args[++i]; break;
                case "--account" when action == "install" && account is null && i + 1 < args.Length: account = args[++i]; break;
                case "--cpu-budget" when configure && budget is null && i + 1 < args.Length: budget = args[++i]; break;
                case "--build-parallelism" when configure && parallelism is null && i + 1 < args.Length: parallelism = args[++i]; break;
                case "--queue-permits" when configure && queue is null && i + 1 < args.Length: queue = args[++i]; break;
                case "--yes" when !yes && action is not ("plan" or "status"): yes = true; break;
                default: throw new ArgumentException("Invalid service option: " + args[i]);
            }
        }

        if (action is not ("plan" or "status") && !yes)
        {
            throw new ArgumentException("Service changes require --yes. Review host service plan first.");
        }

        if (account is not null && !OperatingSystem.IsWindows())
        {
            throw new ArgumentException("--account is for Windows SCM registration only.");
        }

        if (OperatingSystem.IsWindows() && action == "install")
        {
            WindowsHostServiceManager.ValidateAccount(account);
        }

        HostServiceLayout layout = HostServiceLayout.Current();
        layout.ValidateEndpoint();
        HostResourceOptions? resources = HostResourceConfiguration.Read(budget, parallelism, queue);
        HostServiceDefinition? definition = configure
            ? new(HostServiceDefinition.VerifyExecutable(executable ?? throw new ArgumentException("--executable is required.")),
                layout.Endpoint, resources)
            : null;

        if (action == "plan")
        {
            Console.WriteLine("Endpoint: " + layout.Endpoint);
            Console.WriteLine("Registration: " + (layout.ConfigurationPath ?? HostServiceDefinition.WindowsName));
            Console.WriteLine(layout.Platform switch
            {
                HostServicePlatform.Systemd => definition!.RenderSystemd(),
                HostServicePlatform.Launchd => definition!.RenderLaunchd(),
                HostServicePlatform.Windows => definition!.RenderWindowsCommand(),
                _ => throw new PlatformNotSupportedException("Unsupported service manager.")
            });
            Console.WriteLine("Plan only; no service or file was changed.");
            return 0;
        }

        if (layout.Platform == HostServicePlatform.Windows)
        {
            await WindowsHostServiceManager.ExecuteAsync(action, definition, account, ct);
        }
        else
        {
            UnixHostServiceManager manager = new(layout);
            await manager.ExecuteAsync(action, definition, ct);
        }

        Console.WriteLine("Endpoint: " + layout.Endpoint);
        Console.WriteLine("Service manager state is not RPC readiness. Verify host status --endpoint from the build identity.");
        return 0;
    }
}
