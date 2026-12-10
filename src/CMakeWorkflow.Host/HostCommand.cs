using CMakeWorkflow.Core.Authority;
using System.Text.Json;
using CMakeWorkflow.Host.Protocol;
using CMakeWorkflow.Host.Provisioning;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Tooling;
using CMakeWorkflow.Tooling.Tools;
using StreamJsonRpc;

namespace CMakeWorkflow.Host;

public static class HostCommand
{
    public static Task<int> ExecuteAsync(string[] args, CancellationToken ct) => ExecuteAsync(args, null, ct);

    internal static async Task<int> ExecuteAsync(string[] args, IWorkspaceAdministration? administration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length > 0 && args[0] == "bridge")
        {
            return await HostBridgeCommand.ExecuteAsync(args[1..], ct);
        }

        if (args.Length > 0 && args[0] is "status" or "queue" or "resources")
        {
            return await HostStatusCommand.ExecuteAsync(args, ct);
        }

        if (args.Length == 0 || args[0] is not ("serve" or "doctor" or "fix"))
        {
            throw new ArgumentException(
                "host serve (--endpoint PATH | --stdio) | host <doctor|fix> --endpoint PATH [--workspace DIR] [--profile NAME] [--install-dir DIR] [--tool-policy AllowSystem|ManagedOnly] [--json]; fix: [--pm NAME] [--no-fallback] [--yes|--dry-run]");
        }

        string? endpoint = null, install = null;
        string workspace = Directory.GetCurrentDirectory();
        List<string> profiles = [];
        bool json = false;
        bool stdio = false;
        bool yes = false;
        bool dryRun = false;
        PackageManagerKind manager = PackageManagerKind.Auto;
        bool fallback = true;
        ToolResolutionPolicy? policy = null;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--endpoint" when i + 1 < args.Length: endpoint = args[++i]; break;
                case "--stdio" when args[0] == "serve" && !stdio: stdio = true; break;
                case "--workspace"
                    when args[0] != "serve" && i + 1 < args.Length:
                    workspace = Path.GetFullPath(args[++i]); break;
                case "--install-dir"
                    when args[0] != "serve" && i + 1 < args.Length:
                    install = Path.GetFullPath(args[++i]); break;
                case "--profile" when args[0] != "serve" && i + 1 < args.Length: profiles.Add(args[++i]); break;
                case "--json" when args[0] != "serve": json = true; break;
                case "--yes" when args[0] == "fix": yes = true; break;
                case "--dry-run" when args[0] == "fix": dryRun = true; break;
                case "--tool-policy" when args[0] != "serve" && i + 1 < args.Length:
                    policy = ToolingCommand.ParsePolicy(args[++i]); break;
                case "--no-fallback" when args[0] == "fix": fallback = false; break;
                case "--pm" when args[0] == "fix" && i + 1 < args.Length:
                    string name = args[++i];
                    if (!Enum.TryParse(name, true, out manager) || !Enum.IsDefined(manager) || name.Any(char.IsDigit))
                    {
                        throw new ArgumentException("Unknown package manager.");
                    }

                    break;
                default: throw new ArgumentException($"Invalid host option: {args[i]}");
            }
        }

        if (args[0] == "serve" && stdio)
        {
            if (endpoint is not null)
            {
                throw new ArgumentException("--stdio cannot be combined with --endpoint.");
            }

            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            await HostServer.RunStdioAsync(input, output, administration, ct);
            return 0;
        }
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ArgumentException("--endpoint is required.");
        }

        if (args[0] == "serve")
        {
            await PersistentHostLifetime.RunAsync(endpoint, administration, ct);
            return 0;
        }

        using CancellationTokenSource connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        using Stream stream = await LocalTransport.ConnectAsync(endpoint, connectTimeout.Token);
        using JsonRpc rpc = HostConnection.Create(stream);
        rpc.AddLocalRpcTarget(RpcTargetMetadata.FromShape<IHostNotifications>(), new Notifications(), null);
        IHostRpc host = rpc.Attach<IHostRpc>();
        rpc.StartListening();
        HostInfo hello = await host.InitializeAsync(new(1, workspace), connectTimeout.Token);
        if (hello.ProtocolVersion != 1 || !hello.Capabilities.Contains("tooling/doctor"))
        {
            throw new InvalidDataException("Incompatible Host protocol or capabilities.");
        }

        if (policy is not null && !hello.Capabilities.Contains("tooling/linuxManaged"))
        {
            throw new InvalidOperationException("Managed tooling requires a Linux x86-64 Host with managed tooling support.");
        }

        if (args[0] == "fix")
        {
            if (!hello.Capabilities.Contains("tooling/applyFix") || !hello.Capabilities.Contains("tooling/planFix"))
            {
                throw new InvalidDataException("This Host does not support Fix. Restart it using an updated CLI.");
            }

            FixPlan reviewed = await host.PlanFixAsync(new([.. profiles], install, manager, fallback) { ResolutionPolicy = policy }, ct);
            ToolingPlan ordinaryPlan = reviewed.Plan
                ?? throw new InvalidDataException("Host returned no ordinary tooling Fix plan.");
            if (!yes || dryRun)
            {
                if (json)
                {
                    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(reviewed, HostJson.Default.FixPlan));
                }
                else
                {
                    PrintPlan(ordinaryPlan);
                }

                await Console.Error.WriteLineAsync(
                    "Plan only; no installation attempted. Use host fix --yes to authorize installation of the current plan.");
                return dryRun || ordinaryPlan.Ready ? 0 : 2;
            }

            PrintPlan(ordinaryPlan, Console.Error);
            await Console.Error.WriteLineAsync(
                $"[Host fix] Applying reviewed plan {reviewed.PlanId}; directory: {ordinaryPlan.InstallDirectory}. Successfully installed releases may remain if a later step fails.");
            FixResult result = await host.ApplyFixAsync(new(Guid.NewGuid().ToString("N"), reviewed.PlanId), ct);
            if (json)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, HostJson.Default.FixResult));
            }
            else
            {
                await Console.Out.WriteLineAsync("Fix: " + result.Status);
                foreach (string diagnostic in result.Diagnostics)
                {
                    await Console.Error.WriteLineAsync(diagnostic);
                }

                if (result.Verification is not null)
                {
                    PrintPlan(result.Verification);
                }
            }

            return result.Status == "succeeded" ? 0 : result.Status == "canceled" ? 130 : 2;
        }

        ToolingPlan plan = await host.DoctorAsync(new(Guid.NewGuid().ToString("N"), [.. profiles], install) { ResolutionPolicy = policy }, ct);
        if (json)
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(plan, HostJson.Default.ToolingPlan));
        }
        else
        {
            await Console.Out.WriteLineAsync($"Host {hello.ProcessId}; workspace: {hello.WorkspaceDirectory}");
            PrintPlan(plan);
        }

        return plan.Ready ? 0 : 2;
    }

    private static void PrintPlan(ToolingPlan plan, TextWriter? writer = null)
    {
        writer ??= Console.Out;
        foreach (ToolStatus tool in plan.Tools)
        {
            writer.WriteLine(
                $"{tool.Resolution ?? (tool.Installed ? "ready" : "missing"),-12} {tool.Id}: {tool.Command ?? tool.Diagnostic} {tool.Version} {tool.Origin} {tool.Sha256}");
        }

        foreach (ToolingStep step in plan.Steps)
        {
            writer.WriteLine(
                $"  {step.Tool}: {step.Method} {step.Executable} {JsonSerializer.Serialize(step.Arguments, HostJson.Default.StringArray)} {step.Source} {step.Release?.Version} {step.Release?.Sha256} {step.Diagnostic}");
        }
    }

    private sealed class Notifications : IHostNotifications
    {
        public void Progress(DoctorProgress progress) => Console.Error.WriteLine(
            $"[Host doctor:{progress.Sequence}] {progress.Stage} {progress.Tool?.Id}");

        public void FixProgress(FixProgress progress) => Console.Error.WriteLine(
            $"[Host fix:{progress.Sequence}] {progress.Stage} {progress.Tool} {progress.Message}");
    }
}
