using System.Diagnostics;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Host.Execution;

// A launch adapter is deliberately narrower than durable admission. Only
// already validated, existing binary node shapes may be bound here. Ownership,
// permissions, checkpointing and child supervision stay with the runner.
internal sealed record ProcessLaunchContext(ProcessWorkflowNode Node, ProcessWorkflowManifest Manifest,
    IReadOnlyDictionary<string, ProcessNodeReport> Reports, WorkspaceReadPaths Paths, string Output,
    string Log, string OperationId);

internal sealed record PreparedProcessLaunch(ProcessStartInfo Info, ReadOnlyMemory<byte> Input = default, DotNetToolchainService? DotNetTools = null);

internal sealed record ProcessLaunchProvider(string Id, Func<ProcessWorkflowNode, bool> Supports,
    Func<ProcessLaunchContext, CancellationToken, Task<PreparedProcessLaunch>>? Prepare)
{
    // HTTP Docker is supervised at the existing network ownership boundary,
    // not by WorkflowProcessBackend, and never materializes a child process.
    internal bool UsesDockerHttp => Prepare is null;

    internal static ProcessLaunchProvider CMake { get; } = new("cmake", node => node.CMakeBuildDirectory is not null,
        (context, _) => Task.FromResult(new PreparedProcessLaunch(new ProcessStartInfo("cmake")
        {
            WorkingDirectory = context.Paths.WorkspaceDirectory,
            UseShellExecute = false,
            ArgumentList = { "--build", context.Paths.Require(Path.Combine(context.Paths.WorkspaceDirectory, context.Node.CMakeBuildDirectory!)) }
        })));

    internal static ProcessLaunchProvider DockerHttp { get; } = new("docker-http", node => node.Docker?.Backend == DockerBackend.EngineHttp, null);

    internal static ProcessLaunchProvider DockerChild { get; } = new("docker-child", node => node.Docker is not null &&
        node.Docker.Backend != DockerBackend.EngineHttp, async (context, ct) =>
        {
            DockerLaunch launch = await DockerProcessAdapter.PrepareAsync(context.Node, context.Manifest, context.Reports,
                context.Paths, context.Output, context.OperationId, ct);
            return new(launch.Info, launch.Input);
        });

    internal static ProcessLaunchProvider DotNet(Func<string?, DotNetToolchainService> tools) => new("dotnet",
        node => node.DotNet is not null, async (context, ct) =>
        {
            DotNetToolchainService toolchain = tools(null);
            ProcessStartInfo launch = await DotNetProcessAdapter.PrepareAsync(context.Node, context.Manifest, context.Reports,
                context.Paths, context.Output, context.Log, toolchain, ct);
            return new(launch, DotNetTools: toolchain);
        });

    internal static ProcessLaunchProvider Node(Func<string?, NodeToolchainService> tools) => new("node",
        node => node.Node is not null, async (context, ct) => new(await NodeProcessAdapter.PrepareAsync(context.Node,
            context.Paths, context.Output, context.Log, tools(null), ct)));

    internal static ProcessLaunchProvider Literal { get; } = new("literal", node => node.Executable is not null &&
        node.CMakeBuildDirectory is null && node.Docker is null && node.DotNet is null && node.Node is null,
        (context, _) => Task.FromResult(new PreparedProcessLaunch(PrepareLiteral(context.Node, context.Paths))));

    private static ProcessStartInfo PrepareLiteral(ProcessWorkflowNode node, WorkspaceReadPaths paths)
    {
        string wd = node.WorkingDirectory is null
            ? paths.WorkspaceDirectory
            : Path.IsPathFullyQualified(node.WorkingDirectory)
                ? node.WorkingDirectory
                : Path.Combine(paths.WorkspaceDirectory, node.WorkingDirectory);
        ProcessStartInfo info = new(node.Executable!)
        {
            UseShellExecute = false,
            WorkingDirectory = paths.Require(wd)
        };
        foreach (string arg in node.Arguments ?? [])
        {
            info.ArgumentList.Add(arg);
        }

        foreach ((string key, string value) in node.Environment ?? [])
        {
            info.Environment[key] = value;
        }

        return info;
    }
}

internal sealed class ProcessLaunchCatalog
{
    private readonly ProcessLaunchProvider[] providers;

    internal ProcessLaunchCatalog(IEnumerable<ProcessLaunchProvider> providers)
    {
        this.providers = [.. providers];
        if (this.providers.Select(provider => provider.Id).Distinct(StringComparer.Ordinal).Count() != this.providers.Length)
        {
            throw new ArgumentException("Duplicate process launch provider ID.", nameof(providers));
        }
    }

    // Compatibility for direct runtime callers; same adapters, no second DI root.
    internal static ProcessLaunchCatalog Default { get; } = new([ProcessLaunchProvider.CMake, ProcessLaunchProvider.DockerHttp,
        ProcessLaunchProvider.DockerChild, ProcessLaunchProvider.DotNet(store => new DotNetToolchainService(store)),
        ProcessLaunchProvider.Node(store => new NodeToolchainService(store)), ProcessLaunchProvider.Literal]);

    internal IReadOnlyDictionary<string, ProcessLaunchProvider> Bind(ProcessWorkflowManifest manifest)
    {
        Dictionary<string, ProcessLaunchProvider> bound = new(StringComparer.Ordinal);
        foreach (ProcessWorkflowNode node in manifest.Nodes)
        {
            ProcessLaunchProvider? selected = null;
            foreach (ProcessLaunchProvider provider in providers)
            {
                if (!provider.Supports(node))
                {
                    continue;
                }

                if (selected is not null)
                {
                    throw new InvalidOperationException($"Ambiguous launch provider for '{node.Id}'.");
                }

                selected = provider;
            }

            bound.Add(node.Id, selected ?? throw new InvalidOperationException($"No launch provider for '{node.Id}'."));
        }

        return bound;
    }
}
