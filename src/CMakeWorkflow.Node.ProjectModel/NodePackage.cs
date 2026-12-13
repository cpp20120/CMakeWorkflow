using System.Collections.Immutable;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

public sealed record NodePackage(
    EcosystemProject Project,
    NodePackageManifest Manifest,
    EcosystemProjectId? WorkspaceRoot,
    ImmutableArray<string> ConfigurationFiles,
    ImmutableArray<NodeLockfile> Lockfiles,
    NodeToolchainRequirements Toolchain,
    ImmutableArray<string> TypeScriptConfigurations)
{
    public bool IsWorkspaceOnly => Path.GetFileName(Project.Manifest) == "pnpm-workspace.yaml";
}