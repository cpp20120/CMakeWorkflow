using System.Collections.Immutable;
using System.Text.Json;
using CMakeWorkflow.Ecosystems;
using Microsoft.Extensions.FileSystemGlobbing;

namespace CMakeWorkflow.Node.ProjectModel;

/// <summary>Discovers packages and inspects declared metadata without running project code.</summary>
public sealed class NodeEcosystemProvider : IEcosystemInspector<NodeInspection>
{
    private const int MaximumPackages = 2048;
    private const int MaximumDependencies = 100_000;

    private static readonly string[] ConfigurationFiles =
        ["pnpm-workspace.yaml", ".npmrc", ".yarnrc.yml", ".nvmrc", ".node-version", "tsconfig.json"];

    public EcosystemId Id => EcosystemId.NodeJs;

    public EcosystemCapabilities Capabilities => EcosystemCapabilities.Discovery | EcosystemCapabilities.Inspection |
                                                 EcosystemCapabilities.ToolchainRequirements |
                                                 EcosystemCapabilities.ManagedProvisioning |
                                                 EcosystemCapabilities.EnvironmentBinding;

    public EcosystemProject? Discover(EcosystemWorkspace workspace, string directory)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        string manifest = Path.Combine(directory, "package.json");
        if (!workspace.HasFile(manifest))
        {
            manifest = Path.Combine(directory, "pnpm-workspace.yaml");
        }

        return workspace.HasFile(manifest)
            ? new(new(workspace.Id, Id, workspace.Relative(directory)), workspace.Relative(manifest), Capabilities)
            : null;
    }

    public Task<NodeInspection> InspectAsync(EcosystemWorkspace workspace, CancellationToken cancellationToken) =>
        InspectAsync(workspace, new NodeToolchainSelection(), cancellationToken);

    public async Task<NodeInspection> InspectAsync(EcosystemWorkspace workspace, NodeToolchainSelection selection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(selection);
        EcosystemDiscovery discovery = new EcosystemProviders(this).Discover(workspace, cancellationToken);
        if (discovery.Projects.Length > MaximumPackages)
        {
            throw new InvalidDataException("Node.js project discovery exceeded the package limit.");
        }

        List<EcosystemDiagnostic> diagnostics = [.. discovery.Diagnostics];
        Dictionary<string, NodePackageInput> inputs = new(StringComparer.Ordinal);
        Dictionary<string, (EcosystemProjectId Id, Matcher Matcher)> workspaceRoots = new(StringComparer.Ordinal);
        int dependencies = 0;
        foreach (EcosystemProject project in discovery.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(workspace.Root, project.Manifest);
            NodePackageManifest manifest;
            try
            {
                manifest = Path.GetFileName(path) == "package.json"
                    ? await NodeManifestReader.ReadAsync(workspace, path, cancellationToken)
                    : new(null, null, false, NodeModuleKind.Unspecified, [], [], [], null, [], [], [], null, null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                              or InvalidDataException)
            {
                diagnostics.Add(new("invalid-package-manifest", project.Manifest, error.Message));
                continue;
            }

            dependencies += manifest.Dependencies.Length;
            if (dependencies > MaximumDependencies)
            {
                throw new InvalidDataException("Node.js inspection exceeded the dependency declaration limit.");
            }

            if (manifest.ModuleType == NodeModuleKind.Unsupported)
            {
                diagnostics.Add(new("unsupported-module-type", project.Manifest,
                    "Expected package type module or commonjs."));
            }

            if (manifest.Version is { } version &&
                NodeVersions.Parse(version, project.Manifest).Kind != NodeVersionKind.Exact)
            {
                diagnostics.Add(new("invalid-package-version", project.Manifest,
                    "Package version is not an exact semantic version."));
            }

            string directory = Path.GetDirectoryName(path)!;
            ImmutableArray<string> files =
            [
                .. ConfigurationFiles.Select(file => Path.Combine(directory, file))
                    .Where(workspace.HasFile).Select(workspace.Relative)
            ];
            ImmutableArray<NodeLockfile> locks =
                await NodeLockfiles.InspectAsync(workspace, project, diagnostics, cancellationToken);
            inputs.Add(project.Id.Directory, new(project, manifest, files, locks));
            if (await NodeWorkspaces.ReadAsync(workspace, project, manifest, diagnostics, cancellationToken) is
                { } matcher)
            {
                workspaceRoots.Add(project.Id.Directory, (project.Id, matcher));
            }
        }

        NodeTypeScriptInspector typescript = new(workspace, diagnostics);
        ImmutableArray<NodePackage>.Builder packages = ImmutableArray.CreateBuilder<NodePackage>();
        foreach ((string directory, NodePackageInput input) in inputs.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EcosystemProjectId? root = workspaceRoots.ContainsKey(directory)
                ? input.Project.Id
                : NodeWorkspaces.FindRoot(directory, workspaceRoots);
            NodeToolchainRequirements requirements = await NodeRequirements.ResolveAsync(workspace, input,
                root is { } rootId ? inputs[rootId.Directory] : input, selection, cancellationToken);
            diagnostics.AddRange(requirements.Diagnostics);

            ImmutableArray<string> configs = [.. input.Files.Where(file => Path.GetFileName(file) == "tsconfig.json")];
            foreach (string config in configs)
            {
                _ = await typescript.ReadAsync(Path.Combine(workspace.Root, config), cancellationToken);
            }

            packages.Add(new(input.Project, input.Manifest, root, input.Files, input.Lockfiles, requirements, configs));
        }

        ImmutableArray<NodePackage> result = packages.ToImmutable();
        NodePackageGraph graph = NodePackageGraphBuilder.Build(workspace, result, diagnostics, cancellationToken);
        ImmutableArray<TypeScriptConfiguration> configurations = await typescript.CompleteAsync(cancellationToken);
        return new(1, workspace.Id, Capabilities, result, graph, configurations,
        [
            .. diagnostics.Distinct().OrderBy(item => item.Path, StringComparer.Ordinal)
                .ThenBy(item => item.Code, StringComparer.Ordinal)
                .ThenBy(item => item.Message, StringComparer.Ordinal)
        ]);
    }
}