using System.Collections.Immutable;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

internal static class NodeRequirements
{
    internal static async Task<NodeToolchainRequirements> ResolveAsync(EcosystemWorkspace workspace,
        NodePackageInput package, NodePackageInput root, NodeToolchainSelection selection,
        CancellationToken cancellationToken)
    {
        List<EcosystemDiagnostic> diagnostics = [];
        List<(NodePackageManager Kind, string Source)> managers = [];
        if (selection.Manager is { } configured)
        {
            if (!Enum.IsDefined(configured))
            {
                throw new ArgumentOutOfRangeException(nameof(selection), "Invalid package manager.");
            }

            managers.Add((configured, "workspace-selection"));
        }

        foreach (NodePackageInput input in Inputs(package, root))
        {
            if (input.Manifest.PackageManager is { } declaration)
            {
                if (declaration.Manager is { } declared)
                {
                    managers.Add((declared, input.Project.Manifest + ":packageManager"));
                }
                else
                {
                    diagnostics.Add(new("unsupported-package-manager", input.Project.Manifest,
                        $"Unsupported package manager '{declaration.Raw}'."));
                }
            }

            string? pnpmWorkspace = input.Files.FirstOrDefault(file => Path.GetFileName(file) == "pnpm-workspace.yaml");
            if (pnpmWorkspace is not null)
            {
                managers.Add((NodePackageManager.Pnpm, pnpmWorkspace));
            }

            managers.AddRange(input.Lockfiles.Select(item => (item.Manager, item.Path)));
            if (input.Lockfiles.Length > 1)
            {
                bool npmPair = input.Lockfiles.All(item => item.Manager == NodePackageManager.Npm);
                diagnostics.Add(new(npmPair ? "shadowed-package-lock" : "conflicting-lockfiles", input.Project.Manifest,
                    npmPair
                        ? "npm-shrinkwrap.json takes precedence over package-lock.json."
                        : "Multiple package managers have lockfiles at this root.", !npmPair));
            }
        }

        (NodePackageManager manager, string source) =
            managers.Count == 0 ? (NodePackageManager.Npm, "default-npm") : managers[0];
        if (managers.Exists(item => item.Kind != manager))
        {
            diagnostics.Add(new("conflicting-package-managers", package.Project.Manifest,
                string.Join(", ", managers.Select(item => $"{item.Kind} ({item.Source})"))));
        }

        if (package.Lockfiles.IsEmpty && root.Lockfiles.IsEmpty)
        {
            diagnostics.Add(new("missing-lockfile", root.Project.Manifest, "No package manager lockfile was found.",
                false));
        }

        List<NodeVersionRequirement> runtime = [];
        List<NodeVersionRequirement> managerVersion = [];
        Add(runtime, selection.RuntimeVersion, "workspace-selection", exactOnly: true);
        Add(managerVersion, selection.PackageManagerVersion, "workspace-selection", exactOnly: true);
        foreach (NodePackageInput input in Inputs(package, root))
        {
            string path = input.Project.Manifest;
            Add(runtime, Engine(input, "node"), path + ":engines.node");
            string engine = manager switch
            {
                NodePackageManager.Npm => "npm",
                NodePackageManager.Pnpm => "pnpm",
                NodePackageManager.Yarn => "yarn",
                _ => throw new InvalidOperationException("Unknown package manager.")
            };
            Add(managerVersion, Engine(input, engine), path + ":engines." + engine);
            if (input.Manifest.PackageManager is { } declaration)
            {
                Add(managerVersion, declaration.Version ?? "", path + ":packageManager", exactOnly: true);
                if (declaration.Integrity is { } integrity)
                {
                    diagnostics.Add(new("package-manager-integrity", path,
                        "Package manager integrity declaration requires a matching admitted distribution: " + integrity,
                        false));
                }
            }

            foreach (string file in input.Files.Where(file => Path.GetFileName(file) is ".nvmrc" or ".node-version"))
            {
                try
                {
                    byte[] bytes =
                        await workspace.ReadAsync(Path.Combine(workspace.Root, file), 8192, cancellationToken);
                    using StringReader reader = new(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\ufeff'));
                    List<string> lines = [];
                    while (await reader.ReadLineAsync(cancellationToken) is { } line)
                    {
                        string value = line.Split('#', 2)[0].Trim();
                        if (value.Length > 0)
                        {
                            lines.Add(value);
                        }
                    }

                    Add(runtime, lines.Count == 1 ? lines[0] : "", file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or InvalidDataException)
                {
                    diagnostics.Add(new("invalid-version-file", file, error.Message));
                }
            }
        }

        Validate(runtime, "Node.js");
        Validate(managerVersion, manager.ToString());
        ImmutableArray<string> integrityRequirements =
        [
            .. Inputs(package, root).Select(input => input.Manifest.PackageManager?.Integrity)
                .OfType<string>().Distinct(StringComparer.Ordinal)
        ];
        bool classic = package.Lockfiles.Concat(root.Lockfiles).Any(file => file.Kind == NodeLockfileKind.YarnClassic);
        bool modern = package.Lockfiles.Concat(root.Lockfiles).Any(file => file.Kind == NodeLockfileKind.YarnModern);
        if (classic && modern)
        {
            diagnostics.Add(new("conflicting-yarn-lock-formats", package.Project.Manifest,
                "The package and Workspace root have incompatible Yarn lockfile families."));
        }

        return new(manager, source, [.. runtime], [.. managerVersion], [.. diagnostics])
        {
            PackageManagerIntegrity = integrityRequirements,
            YarnClassicLock = classic,
            YarnModernLock = modern
        };

        void Validate(List<NodeVersionRequirement> constraints, string product)
        {
            foreach (NodeVersionRequirement invalid in constraints.Where(item =>
                         item.Kind == NodeVersionKind.Unsupported))
            {
                diagnostics.Add(new("unsupported-version-expression", invalid.Source,
                    $"{product} version expression '{invalid.Expression}' is unsupported."));
            }

            if (NodeVersions.Conflict(constraints))
            {
                diagnostics.Add(new("conflicting-version-requirements", package.Project.Manifest,
                    $"The {product} version requirements conflict: " +
                    string.Join(", ", constraints.Select(item => $"{item.Expression} ({item.Source})"))));
            }
        }
    }

    private static IEnumerable<NodePackageInput> Inputs(NodePackageInput package, NodePackageInput root) =>
        package == root ? [root] : [root, package];

    private static string? Engine(NodePackageInput input, string engine) =>
        input.Manifest.Engines.FirstOrDefault(item => item.Name == engine)?.Value;

    private static void Add(List<NodeVersionRequirement> requirements, string? expression, string source,
        bool exactOnly = false)
    {
        if (expression is not null)
        {
            NodeVersionRequirement requirement = NodeVersions.Parse(expression, source);
            requirements.Add(exactOnly && requirement.Kind != NodeVersionKind.Exact
                ? requirement with { Kind = NodeVersionKind.Unsupported }
                : requirement);
        }
    }
}