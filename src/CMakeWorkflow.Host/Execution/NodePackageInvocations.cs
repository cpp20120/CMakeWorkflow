using System.Diagnostics;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Host.Execution;

internal static class NodePackageInvocations
{
    internal static string[] Restore(NodeManagerFlavor version, NodeExecutionSpec node)
    {
        bool offline = node.Network == NodeNetworkPolicy.Offline;
        bool disabled = node.Lifecycle == NodeLifecyclePolicy.Disabled;
        return version switch
        {
            NodeManagerFlavor.BundledNpm or NodeManagerFlavor.Npm =>
            [
                "ci", .. disabled ? new[] { "--ignore-scripts" } : [],
                .. offline ? new[] { "--offline" } : []
            ],
            NodeManagerFlavor.Pnpm =>
            [
                "install", "--frozen-lockfile", .. disabled ? new[] { "--ignore-scripts", "--ignore-pnpmfile" } : [],
                .. offline ? new[] { "--offline" } : []
            ],
            NodeManagerFlavor.YarnClassic =>
            [
                "install", "--frozen-lockfile", "--non-interactive", .. disabled ? new[] { "--ignore-scripts" } : [],
                .. offline ? new[] { "--offline" } : []
            ],
            NodeManagerFlavor.YarnModern =>
                ["install", "--immutable", .. disabled ? new[] { "--mode=skip-build" } : []],
            _ => throw new InvalidDataException("Unsupported dependency acquisition policy.")
        };
    }

    internal static string[] Script(NodeManagerFlavor flavor, string script, IReadOnlyList<string> args) =>
        flavor is NodeManagerFlavor.BundledNpm or NodeManagerFlavor.Npm
            ? ["run", script, "--", .. args]
            : ["run", script, .. args];

    internal static string[] Package(NodeManagerFlavor flavor, NodeExecutionSpec node, string file) => flavor switch
    {
        NodeManagerFlavor.BundledNpm or NodeManagerFlavor.Npm =>
        [
            "pack", "--pack-destination", Path.GetDirectoryName(file)!,
            .. node.Lifecycle == NodeLifecyclePolicy.Disabled ? new[] { "--ignore-scripts" } : []
        ],
        NodeManagerFlavor.Pnpm => ["pack", "--pack-destination", Path.GetDirectoryName(file)!],
        NodeManagerFlavor.YarnClassic => ["pack", "--filename", file],
        NodeManagerFlavor.YarnModern => ["pack", "--out", file],
        _ => throw new InvalidDataException("Unsupported package archive operation.")
    };

    internal static string[] Publish(NodeManagerFlavor flavor, NodeExecutionSpec node, string archive)
    {
        return (flavor is NodeManagerFlavor.Npm or NodeManagerFlavor.BundledNpm) &&
               archive.EndsWith(".tgz", StringComparison.Ordinal)
            ? node.Kind == NodeOperationKind.PublishPlan
                ? ["publish", archive, "--dry-run", "--ignore-scripts", "--offline"]
                : ["publish", archive, "--ignore-scripts", "--registry", node.Registry!]
            : throw new InvalidDataException(
                "Registry publication requires an admitted npm toolchain and a local .tgz archive.");
    }

    internal static void Configure(ProcessStartInfo start, NodeManagerFlavor flavor, NodeExecutionSpec node,
        string cache, string session)
    {
        start.Environment["NPM_CONFIG_OFFLINE"] = node.Network == NodeNetworkPolicy.Offline ? "true" : "false";
        start.Environment["NPM_CONFIG_UPDATE_NOTIFIER"] = "false";
        start.Environment["NPM_CONFIG_CACHE"] = Path.Combine(cache, "npm");
        start.Environment["NPM_CONFIG_USERCONFIG"] = Path.Combine(session, "user.npmrc");
        start.Environment["NPM_CONFIG_GLOBALCONFIG"] = Path.Combine(session, "global.npmrc");
        start.Environment["npm_config_ignore_scripts"] =
            node.Lifecycle == NodeLifecyclePolicy.Disabled ? "true" : "false";
        if (flavor == NodeManagerFlavor.Pnpm)
        {
            start.Environment["npm_config_manage_package_manager_versions"] = "false";
            start.Environment["npm_config_store_dir"] = Path.Combine(cache, "pnpm");
        }

        if (flavor == NodeManagerFlavor.YarnClassic)
        {
            start.Environment["YARN_CACHE_FOLDER"] = Path.Combine(cache, "yarn-classic");
        }

        if (flavor == NodeManagerFlavor.YarnModern)
        {
            start.Environment["YARN_ENABLE_NETWORK"] = node.Network == NodeNetworkPolicy.Offline ? "0" : "1";
            start.Environment["YARN_ENABLE_SCRIPTS"] = node.Lifecycle == NodeLifecyclePolicy.Disabled ? "0" : "1";
            start.Environment["YARN_GLOBAL_FOLDER"] = Path.Combine(cache, "yarn");
        }

        if (node.Kind == NodeOperationKind.Publish)
        {
            string? auth = Environment.GetEnvironmentVariable("NODE_AUTH_TOKEN");
            if (Environment.GetEnvironmentVariable("CMAKEWORKFLOW_ALLOW_NODE_PUBLICATION") != "1" ||
                string.IsNullOrEmpty(auth))
            {
                throw new InvalidOperationException(
                    "The Host has not enabled npm publication with its own registry credential.");
            }

            Uri target = new(node.Registry!);
            string registry = target.GetComponents(UriComponents.HostAndPort | UriComponents.Path, UriFormat.UriEscaped)
                .TrimEnd('/');
            File.WriteAllText(start.Environment["NPM_CONFIG_USERCONFIG"]!,
                "//" + registry + "/:_authToken=${NODE_AUTH_TOKEN}\n");
            start.Environment["NODE_AUTH_TOKEN"] = auth;
        }
    }
}