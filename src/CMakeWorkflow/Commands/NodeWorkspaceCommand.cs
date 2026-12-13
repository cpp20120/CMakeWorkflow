using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Node.Tooling;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Commands;

internal static partial class NodeWorkspaceCommand
{
    private static readonly NodeEcosystemProvider Node = new();

    private static readonly EcosystemProviders Providers = new(new CMakeEcosystemProvider(), Node,
        new DotNetEcosystemProvider());

    internal static async Task<int> ProjectsAsync(WorkspaceCatalog catalog, string[] args,
        CancellationToken cancellationToken)
    {
        if (args is not [string id, string root, .. string[] tail])
        {
            return CliUsage.Write();
        }

        EcosystemWorkspace scope = Scope(catalog, id, root);
        if (tail.Length == 0)
        {
            return Write(Providers.Discover(scope, cancellationToken), NodeWorkspaceJson.Default.EcosystemDiscovery);
        }

        if (tail is ["dotnet", .. string[] dotNetOptions])
        {
            return await DotNetWorkspaceCommand.ProjectsAsync(catalog, id, scope, dotNetOptions, cancellationToken);
        }

        if (tail is not ["node", .. string[] options])
        {
            return CliUsage.Write();
        }

        NodeOptions selected = NodeOptions.Parse(options);
        if (selected.Lock is not null || selected.Approval is not null || selected.Yes || selected.Offline)
        {
            return CliUsage.Write();
        }

        NodeInspection inspection = await Node.InspectAsync(scope, selected.Selection, cancellationToken);
        return Write(inspection, NodeWorkspaceJson.Default.NodeInspection,
            inspection.Diagnostics.Any(item => item.IsError) ? 1 : 0);
    }

    internal static async Task<int> ToolingAsync(string[] args, CancellationToken cancellationToken)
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
        if (args is ["verify", string verifyId, "--lock", string approvedLock, "--offline"])
        {
            NodeToolchainService tools = Tools(catalog, verifyId);
            NodeToolchainInstallation verified = await tools.VerifyAsync(approvedLock, cancellationToken);
            return Write(verified, NodeWorkspaceJson.Default.NodeToolchainInstallation);
        }

        if (args is not
            [("plan" or "setup") and string action, string id, string root, string project, .. string[] options])
        {
            return CliUsage.Write();
        }

        NodeOptions selected = NodeOptions.Parse(options);
        if (selected.Offline || (action == "setup"
                ? !selected.Yes || selected.Approval is null
                : selected.Yes || selected.Approval is not null))
        {
            return CliUsage.Write();
        }

        EcosystemWorkspace scope = Scope(catalog, id, root);
        string relative = scope.Relative(scope.RequirePath(project));
        NodeInspection inspection = await Node.InspectAsync(scope, selected.Selection, cancellationToken);
        StringComparison comparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        NodePackage package =
            inspection.Packages.FirstOrDefault(package => package.Project.Id.Directory.Equals(relative, comparison)) ??
            throw new InvalidDataException("No valid Node.js package was discovered at '" + relative + "'.");
        NodeToolchainService service = Tools(catalog, id, writable: action == "setup");
        if (action == "plan")
        {
            NodeToolchainResolution result =
                await service.ResolveAsync(package.Toolchain, selected.Lock, cancellationToken);
            return Write(result, NodeWorkspaceJson.Default.NodeToolchainResolution,
                result.SelectionSha256 is null ? 1 : 0);
        }

        NodeToolchainInstallation installation = await service.ProvisionAsync(package.Toolchain, selected.Approval!,
            selected.Lock, cancellationToken);
        return Write(installation, NodeWorkspaceJson.Default.NodeToolchainInstallation);
    }

    internal static EcosystemWorkspace Scope(WorkspaceCatalog catalog, string id, string root)
    {
        WorkspaceDescriptor descriptor = catalog.Inspect(new(WorkspaceIdentity.Parse(id)));
        return new(descriptor.Id.Value, root);
    }

    private static NodeToolchainService Tools(WorkspaceCatalog catalog, string id, bool writable = false) =>
        new(ManagedToolStorePath(catalog, id, writable));

    internal static string? ManagedToolStorePath(WorkspaceCatalog catalog, string id, bool writable = false)
    {
        WorkspaceId workspace = new(WorkspaceIdentity.Parse(id));
        if (writable && catalog.InspectLifecycle(workspace) is not
            { State: WorkspaceLifecycleState.Active, PendingOperation: null })
        {
            throw new InvalidOperationException("Workspace is retired or has a pending lifecycle operation.");
        }

        WorkspaceStorageBinding[] bindings =
        [
            .. catalog.ListStorage(workspace)
                .Where(item => item.Domain.Kind == WorkspaceStorageKind.ManagedTooling)
        ];
        if (bindings.Length > 1)
        {
            throw new InvalidDataException("Workspace has multiple managed tooling storage bindings.");
        }

        if (bindings.Length == 1)
        {
            WorkspaceStorageProbe.Require(bindings[0].Domain);
        }

        return bindings.Length == 1 ? bindings[0].Domain.Location : null;
    }

    private static int Write<T>(T result, JsonTypeInfo<T> type, int exitCode = 0)
    {
        Console.WriteLine(JsonSerializer.Serialize(result, type));
        return exitCode;
    }

    private sealed record NodeOptions(
        NodeToolchainSelection Selection,
        string? Lock,
        string? Approval,
        bool Yes,
        bool Offline)
    {
        internal static NodeOptions Parse(string[] args)
        {
            HashSet<string> flags = new(StringComparer.Ordinal);
            NodeToolchainSelection selection = new();
            string? existingLock = null;
            string? approval = null;
            for (int index = 0; index < args.Length; index++)
            {
                string flag = args[index];
                if (!flags.Add(flag))
                {
                    throw new ArgumentException("Repeated Node.js option: " + flag, nameof(args));
                }

                if (flag is "--yes" or "--offline")
                {
                    continue;
                }

                if (++index == args.Length)
                {
                    throw new ArgumentException("Value required for Node.js option: " + flag, nameof(args));
                }

                string value = args[index];
                switch (flag)
                {
                    case "--runtime-version":
                        selection = selection with { RuntimeVersion = value };
                        break;
                    case "--manager-version":
                        selection = selection with { PackageManagerVersion = value };
                        break;
                    case "--manager":
                        selection = selection with { Manager = Manager(value) };
                        break;
                    case "--lock":
                        existingLock = value;
                        break;
                    case "--selection-sha":
                        approval = value;
                        break;
                    default:
                        throw new ArgumentException("Unknown Node.js option: " + flag, nameof(args));
                }
            }

            return new(selection, existingLock, approval, flags.Contains("--yes"), flags.Contains("--offline"));
        }

        private static NodePackageManager Manager(string value) => value switch
        {
            "npm" => NodePackageManager.Npm,
            "pnpm" => NodePackageManager.Pnpm,
            "yarn" => NodePackageManager.Yarn,
            _ => throw new ArgumentException("Expected npm, pnpm or yarn.", nameof(value))
        };
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
        GenerationMode = JsonSourceGenerationMode.Metadata, WriteIndented = true)]
    [JsonSerializable(typeof(EcosystemDiscovery))]
    [JsonSerializable(typeof(NodeInspection))]
    [JsonSerializable(typeof(NodeToolchainResolution))]
    [JsonSerializable(typeof(NodeToolchainInstallation))]
    private sealed partial class NodeWorkspaceJson : JsonSerializerContext;
}