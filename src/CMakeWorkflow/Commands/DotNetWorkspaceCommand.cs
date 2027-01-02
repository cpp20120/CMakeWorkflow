using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Commands;

internal sealed partial class DotNetWorkspaceCommand(DotNetEcosystemProvider provider, Func<string?, DotNetToolchainService> toolchains)
{
    internal async Task<int> ProjectsAsync(WorkspaceCatalog catalog, string id, EcosystemWorkspace scope,
        string[] args, CancellationToken cancellationToken)
    {
        DotNetProjectQuery query = Query(args);
        if (!query.AuthorizeEvaluation)
        {
            return await WriteInspectionAsync(await provider.InspectAsync(scope, query,
                cancellationToken: cancellationToken));
        }

        DotNetToolchainInstallation tools =
            await Toolchain(catalog, id).VerifyAsync(query.ToolchainLock!, cancellationToken);
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("cmwf-dotnet-inspection-");
        try
        {
            IReadOnlyDictionary<string, string> environment = tools.CreateEnvironment(
                Path.Combine(temporary.FullName, "cli"),
                Path.Combine(temporary.FullName, "packages"));
            return await WriteInspectionAsync(await provider.InspectAsync(scope, query, tools.DotNetExecutable,
                environment, cancellationToken));
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    internal async Task<int> ToolingAsync(string[] args, CancellationToken cancellationToken)
    {
        string? directory = null;
        if (args is ["--catalog", string catalogPath, .. string[] remainder])
        {
            directory = catalogPath;
            args = remainder;
        }

        if (args is [.. string[] command, "--json"])
        {
            args = command;
        }

        WorkspaceCatalog catalog = WorkspaceCommand.OpenAuthority(directory);
        if (args is
            [
                "verify", string verifyId, "--lock", string approvedLock, "--offline", .. string[] verificationOptions
            ])
        {
            if (verificationOptions is not ([] or ["--inventory"]))
            {
                return CliUsage.Write();
            }

            DotNetToolchainInstallation verified =
                await Toolchain(catalog, verifyId).VerifyAsync(approvedLock, cancellationToken);
            return verificationOptions.Length == 0
                ? await WriteAsync(verified, DotNetWorkspaceCliJson.Default.DotNetToolchainInstallation)
                : await WriteAsync(await DotNetSdkInventory.ReadAsync(verified, cancellationToken),
                    DotNetWorkspaceCliJson.Default.DotNetSdkInventory);
        }

        if (args is not
            [("plan" or "setup") and string action, string id, string root, string project, .. string[] options])
        {
            return CliUsage.Write();
        }

        ToolOptions selected = ToolOptions.Parse(options);
        bool setup = action == "setup";
        if (setup ? selected.Approval is null || !selected.Yes : selected.Approval is not null || selected.Yes)
        {
            return CliUsage.Write();
        }

        EcosystemWorkspace scope = NodeWorkspaceCommand.Scope(catalog, id, root);
        string path = scope.RequirePath(project);
        string workingDirectory = File.Exists(path) ? Path.GetDirectoryName(path)! : path;
        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException(workingDirectory);
        }

        DotNetToolchainRequirements requirements = new(selected.SdkVersion, workingDirectory)
        {
            Runtime = selected.Runtime,
            RuntimeVersion = selected.RuntimeVersion,
            Workload = selected.Workload
        };
        DotNetToolchainService service = Toolchain(catalog, id, setup);
        if (setup)
        {
            DotNetToolchainInstallation result = await service.ProvisionAsync(requirements, selected.Approval!,
                selected.Lock, cancellationToken);
            return await WriteAsync(result, DotNetWorkspaceCliJson.Default.DotNetToolchainInstallation);
        }

        DotNetToolchainResolution resolution =
            await service.ResolveAsync(requirements, selected.Lock, cancellationToken);
        return await WriteAsync(resolution, DotNetWorkspaceCliJson.Default.DotNetToolchainResolution,
            resolution.SelectionSha256 is null ? 1 : 0);
    }

    internal static DotNetProjectQuery Query(string[] args)
    {
        string? project = args.FirstOrDefault();
        if (project?.StartsWith('-') == false)
        {
            args = args[1..];
        }
        else
        {
            project = null;
        }

        string? toolchainLock = null;
        string? configuration = null;
        string? platform = null;
        string? framework = null;
        string? runtime = null;
        SortedDictionary<string, string> properties = new(StringComparer.Ordinal);
        HashSet<string> flags = new(StringComparer.Ordinal);
        for (int index = 0; index < args.Length; index++)
        {
            string flag = args[index];
            if (flag != "--property" && !flags.Add(flag))
            {
                throw new ArgumentException("Repeated .NET inspection option: " + flag, nameof(args));
            }

            if (flag == "--evaluate")
            {
                continue;
            }

            if (++index == args.Length)
            {
                throw new ArgumentException("Value required for .NET inspection option: " + flag, nameof(args));
            }

            string value = args[index];
            switch (flag)
            {
                case "--lock": toolchainLock = value; break;
                case "--configuration": configuration = value; break;
                case "--platform": platform = value; break;
                case "--framework": framework = value; break;
                case "--runtime": runtime = value; break;
                case "--property": AddProperty(properties, value); break;
                default: throw new ArgumentException("Unknown .NET inspection option: " + flag, nameof(args));
            }
        }

        bool evaluate = flags.Contains("--evaluate");
        return evaluate != (toolchainLock is not null)
            ? throw new ArgumentException("Specify --lock SHA256 and --evaluate together.", nameof(args))
            : new(project, toolchainLock, evaluate)
            {
                Configuration = configuration,
                Platform = platform,
                TargetFramework = framework,
                RuntimeIdentifier = runtime,
                GlobalProperties = properties
            };
    }

    private static void AddProperty(SortedDictionary<string, string> properties, string value)
    {
        int separator = value.IndexOf('=', StringComparison.Ordinal);
        if (separator <= 0 || !properties.TryAdd(value[..separator], value[(separator + 1)..]))
        {
            throw new ArgumentException("Expected a unique --property NAME=VALUE.", nameof(value));
        }
    }

    internal static Task<int> WriteInspectionAsync(DotNetProjectInspection result) =>
        WriteAsync(result, DotNetWorkspaceCliJson.Default.DotNetProjectInspection,
            result.Diagnostics.Any(diagnostic => diagnostic.IsError) ? 1 : 0);

    private DotNetToolchainService Toolchain(WorkspaceCatalog catalog, string id, bool writable = false) =>
        toolchains(NodeWorkspaceCommand.ManagedToolStorePath(catalog, id, writable));

    private static async Task<int> WriteAsync<T>(T result, JsonTypeInfo<T> type, int exitCode = 0)
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, type));
        return exitCode;
    }

    private sealed record ToolOptions(
        string? SdkVersion,
        string? Lock,
        string? Approval,
        bool Yes,
        DotNetRuntimeKind? Runtime,
        string? RuntimeVersion,
        string? Workload)
    {
        internal static ToolOptions Parse(string[] args)
        {
            HashSet<string> flags = new(StringComparer.Ordinal);
            string? version = null;
            string? toolchainLock = null;
            string? approval = null;
            DotNetRuntimeKind? runtime = null;
            string? runtimeVersion = null;
            string? workload = null;
            for (int index = 0; index < args.Length; index++)
            {
                string flag = args[index];
                if (!flags.Add(flag))
                {
                    throw new ArgumentException("Repeated .NET tooling option: " + flag, nameof(args));
                }

                if (flag == "--yes")
                {
                    continue;
                }

                if (++index == args.Length)
                {
                    throw new ArgumentException("Value required for .NET tooling option: " + flag, nameof(args));
                }

                switch (flag)
                {
                    case "--sdk-version": version = args[index]; break;
                    case "--runtime": runtime = ParseRuntime(args[index]); break;
                    case "--runtime-version": runtimeVersion = args[index]; break;
                    case "--workload": workload = args[index]; break;
                    case "--lock": toolchainLock = args[index]; break;
                    case "--selection-sha": approval = args[index]; break;
                    default: throw new ArgumentException("Unknown .NET tooling option: " + flag, nameof(args));
                }
            }

            return runtime is null && runtimeVersion is not null
                ? throw new ArgumentException("--runtime-version requires a --runtime identity.", nameof(args))
                : new(version, toolchainLock, approval, flags.Contains("--yes"), runtime, runtimeVersion, workload);
        }

        private static DotNetRuntimeKind ParseRuntime(string value) => value switch
        {
            "microsoft-net" => DotNetRuntimeKind.MicrosoftNet,
            "aspnetcore" => DotNetRuntimeKind.AspNetCore,
            "windows-desktop" => DotNetRuntimeKind.WindowsDesktop,
            _ => throw new ArgumentException("Expected microsoft-net, aspnetcore or windows-desktop.", nameof(value))
        };
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
        WriteIndented = true)]
    [JsonSerializable(typeof(DotNetProjectInspection))]
    [JsonSerializable(typeof(DotNetToolchainResolution))]
    [JsonSerializable(typeof(DotNetToolchainInstallation))]
    [JsonSerializable(typeof(DotNetSdkInventory))]
    private sealed partial class DotNetWorkspaceCliJson : JsonSerializerContext;
}