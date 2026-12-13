using System.Collections.Immutable;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

internal static class NodePackageGraphBuilder
{
    internal static NodePackageGraph Build(EcosystemWorkspace workspace, ImmutableArray<NodePackage> packages,
        ICollection<EcosystemDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        ILookup<(EcosystemProjectId Group, string? Name), NodePackage> named =
            packages.ToLookup(package => (Group(package), package.Manifest.Name));
        Dictionary<EcosystemProjectId, NodePackage> identities = packages.ToDictionary(package => package.Project.Id);
        foreach (IGrouping<(EcosystemProjectId Group, string? Name), NodePackage> names in named)
        {
            if (names.Key.Name is { } name && names.Skip(1).Any())
            {
                diagnostics.Add(new("duplicate-package-name", names.Key.Group.Directory,
                    $"Package name '{name}' is ambiguous: {string.Join(", ", names.Select(package => package.Project.Id.Directory))}."));
            }
        }

        ImmutableArray<NodeDependencyEdge>.Builder edges = ImmutableArray.CreateBuilder<NodeDependencyEdge>();
        foreach (NodePackage package in packages)
        {
            foreach (NodeDependency declaration in package.Manifest.Dependencies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                NodeDependencyEdge edge = Bind(workspace, package, declaration, named, identities);
                edges.Add(edge);
                if (edge.Binding is NodeDependencyBinding.Unresolved or NodeDependencyBinding.Ambiguous
                    or NodeDependencyBinding.Unsupported)
                {
                    string code = edge.Binding == NodeDependencyBinding.Unsupported ? "dependency-unsupported" :
                        edge.Binding == NodeDependencyBinding.Unresolved ? "dependency-unresolved" :
                        "dependency-ambiguous";
                    diagnostics.Add(new(code, package.Project.Manifest,
                        $"{declaration.Name} ({declaration.Specification})",
                        edge.Binding != NodeDependencyBinding.Unsupported));
                }
            }
        }

        ImmutableArray<ImmutableArray<EcosystemProjectId>> cycles = Cycles(packages, edges, cancellationToken);
        foreach (ImmutableArray<EcosystemProjectId> cycle in cycles)
        {
            diagnostics.Add(new("package-cycle", cycle[0].Directory,
                "Package declaration cycle: " + string.Join(", ", cycle.Select(id => id.Directory)), false));
        }

        return new(edges.ToImmutable(), cycles);
    }

    private static NodeDependencyEdge Bind(EcosystemWorkspace workspace, NodePackage package,
        NodeDependency declaration,
        ILookup<(EcosystemProjectId Group, string? Name), NodePackage> named,
        Dictionary<EcosystemProjectId, NodePackage> identities)
    {
        string spec = declaration.Specification;
        bool workspaceReference = spec.StartsWith("workspace:", StringComparison.Ordinal);
        EcosystemProjectId id = package.Project.Id;
        if (workspaceReference && (package.WorkspaceRoot is null ||
                                   package.Toolchain.Manager == NodePackageManager.Npm ||
                                   package.Toolchain.YarnClassicLock ||
                                   package.Toolchain.PackageManager.Any(requirement =>
                                       package.Toolchain.Manager == NodePackageManager.Yarn &&
                                       requirement.Kind == NodeVersionKind.Exact &&
                                       requirement.Expression!.StartsWith("1.", StringComparison.Ordinal))))
        {
            return new(id, declaration, NodeDependencyBinding.Unsupported, null);
        }

        string name = declaration.Name;
        if (workspaceReference)
        {
            spec = spec["workspace:".Length..];
            int separator = spec.LastIndexOf('@');
            if (separator > 0)
            {
                name = spec[..separator];
                spec = spec[(separator + 1)..];
            }
        }

        bool workspacePath = workspaceReference &&
                             (spec.StartsWith("./", StringComparison.Ordinal) ||
                              spec.StartsWith("../", StringComparison.Ordinal) ||
                              (package.Toolchain.Manager == NodePackageManager.Yarn &&
                               spec.Contains('/', StringComparison.Ordinal)));
        if (workspacePath || spec.StartsWith("file:", StringComparison.Ordinal) ||
            spec.StartsWith("link:", StringComparison.Ordinal))
        {
            try
            {
                string relative = workspacePath ? spec : spec[(spec.IndexOf(':', StringComparison.Ordinal) + 1)..];
                string root = workspacePath && package.Toolchain.Manager == NodePackageManager.Yarn
                    ? Group(package).Directory
                    : id.Directory;
                if (Path.IsPathRooted(relative))
                {
                    return new(id, declaration, NodeDependencyBinding.Unresolved, null);
                }

                string targetPath = workspace.RequirePath(Path.Combine(workspace.Root, root, relative));
                EcosystemProjectId target = id with { Directory = workspace.Relative(targetPath) };
                if (identities.TryGetValue(target, out NodePackage? local) &&
                    (!workspaceReference || Group(local) == Group(package)))
                {
                    return new(id, declaration,
                        workspaceReference
                            ? NodeDependencyBinding.WorkspaceReference
                            : NodeDependencyBinding.LocalReference, target);
                }
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException
                                              or UnauthorizedAccessException)
            {
                // Preserve the declaration while refusing to traverse a foreign or redirected path.
            }

            return new(id, declaration, NodeDependencyBinding.Unresolved, null);
        }

        NodeVersionRequirement version = NodeVersions.Parse(spec, declaration.Name);
        NodePackage[] candidates = [.. named[(Group(package), name)]];
        if (candidates.Length > 1 &&
            (workspaceReference || version.Kind is NodeVersionKind.Range or NodeVersionKind.Exact))
        {
            return new(id, declaration, NodeDependencyBinding.Ambiguous, null);
        }

        bool matchesLocal = candidates.Length == 1 && package.WorkspaceRoot is not null &&
                            ((workspaceReference && spec is "*" or "^" or "~") ||
                             (candidates[0].Manifest.Version is { } actual &&
                              NodeVersions.MatchesDependency(spec, actual)));
        return matchesLocal
            ? new(id, declaration,
                workspaceReference
                    ? NodeDependencyBinding.WorkspaceReference
                    : NodeDependencyBinding.WorkspaceCandidate, candidates[0].Project.Id)
            : new(id, declaration,
                workspaceReference ? NodeDependencyBinding.Unresolved : NodeDependencyBinding.ExternalDeclaration,
                null);
    }

    // Kosaraju's two passes produce exact strongly connected components without recursion.
    private static ImmutableArray<ImmutableArray<EcosystemProjectId>> Cycles(ImmutableArray<NodePackage> packages,
        IEnumerable<NodeDependencyEdge> edges, CancellationToken cancellationToken)
    {
        (EcosystemProjectId Source, EcosystemProjectId Target)[] links =
            [.. edges.Where(edge => edge.Target.HasValue).Select(edge => (edge.Source, Target: edge.Target!.Value))];
        ILookup<EcosystemProjectId, EcosystemProjectId> forward =
            links.ToLookup(link => link.Source, link => link.Target);
        ILookup<EcosystemProjectId, EcosystemProjectId> reverse =
            links.ToLookup(link => link.Target, link => link.Source);
        HashSet<EcosystemProjectId> visited = [];
        Stack<EcosystemProjectId> finished = new();
        foreach (NodePackage package in packages)
        {
            Stack<(EcosystemProjectId Id, bool Finish)> pending = new();
            pending.Push((package.Project.Id, false));
            while (pending.TryPop(out (EcosystemProjectId Id, bool Finish) current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (current.Finish)
                {
                    finished.Push(current.Id);
                }
                else if (visited.Add(current.Id))
                {
                    pending.Push((current.Id, true));
                    foreach (EcosystemProjectId target in forward[current.Id])
                    {
                        pending.Push((target, false));
                    }
                }
            }
        }

        visited.Clear();
        List<ImmutableArray<EcosystemProjectId>> cycles = [];
        while (finished.TryPop(out EcosystemProjectId id))
        {
            List<EcosystemProjectId> component = [];
            Stack<EcosystemProjectId> pending = new();
            pending.Push(id);
            while (pending.TryPop(out EcosystemProjectId current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (visited.Add(current))
                {
                    component.Add(current);
                    foreach (EcosystemProjectId source in reverse[current])
                    {
                        pending.Push(source);
                    }
                }
            }

            if (component.Count > 1 || (component.Count == 1 && forward[id].Contains(id)))
            {
                cycles.Add([.. component.OrderBy(item => item.Directory, StringComparer.Ordinal)]);
            }
        }

        return [.. cycles.OrderBy(cycle => cycle[0].Directory, StringComparer.Ordinal)];
    }

    private static EcosystemProjectId Group(NodePackage package) => package.WorkspaceRoot ?? package.Project.Id;
}