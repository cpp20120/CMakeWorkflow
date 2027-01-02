using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Node.ProjectModel;

namespace CMakeWorkflow.Node.Tooling;

internal static class NodeHostInspection
{
    internal static async Task<NodeProjectInspection> InspectAsync(Guid id, string root, NodeProjectQuery query,
        NodeEcosystemProvider provider, Func<string?, NodeToolchainService> toolchains, CancellationToken cancellationToken)
    {
        EcosystemWorkspace scope = new(id, root);
        string? selected = query.Project is null ? null : scope.Relative(scope.RequirePath(query.Project));
        NodeInspection inspection = await provider.InspectAsync(scope, new(), cancellationToken);
        NodeToolchainResolution? resolution = null;
        if (selected is not null)
        {
            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            NodePackage package =
                inspection.Packages.SingleOrDefault(item => item.Project.Id.Directory.Equals(selected, comparison))
                ?? throw new InvalidDataException("A Node.js package was not found at the requested Workspace path.");
            resolution =
                await toolchains(null).ResolveAsync(package.Toolchain, query.ToolchainLock,
                    cancellationToken);
        }
        else if (query.ToolchainLock is not null)
        {
            throw new ArgumentException("Select a project to use a toolchain lock.", nameof(query));
        }

        return new(1, id,
            [
                .. inspection.Packages.Select(package => new NodeProjectSummary(package.Project.Id.Directory,
                    package.Manifest.Name, package.Manifest.Version, package.WorkspaceRoot?.Directory,
                    package.Toolchain.Manager?.ToString(), [.. package.Manifest.Scripts.Select(script => script.Name)],
                    package.TypeScriptConfigurations,
                    [.. package.Lockfiles.Select(file => new NodeExecutionInput(file.Path, file.Sha256))],
                    package.Manifest.Extension?.Engine))
            ],
            [
                .. inspection.Diagnostics.Concat(resolution?.Diagnostics ?? [])
                    .Select(diagnostic => diagnostic.Code + ": " + diagnostic.Message)
            ],
            resolution?.SelectionSha256, resolution?.Runtime?.Distribution.Version, resolution?.PackageManager?.Version,
            resolution?.OfflineAvailable == true);
    }
}