using System.Collections.Immutable;
using System.Text;
using CMakeWorkflow.Ecosystems;
using Microsoft.Extensions.FileSystemGlobbing;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CMakeWorkflow.Node.ProjectModel;

internal static class NodeWorkspaces
{
    internal static async Task<Matcher?> ReadAsync(EcosystemWorkspace workspace, EcosystemProject project,
        NodePackageManifest manifest, ICollection<EcosystemDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        ImmutableArray<string> patterns = manifest.WorkspacePatterns;
        string config = Path.Combine(workspace.Root, project.Id.Directory, "pnpm-workspace.yaml");
        if (workspace.HasFile(config))
        {
            try
            {
                byte[] bytes =
                    await workspace.ReadAsync(config, NodeManifestReader.MaximumManifestBytes, cancellationToken);
                YamlMappingNode yaml = NodeYaml.Read(bytes, cancellationToken);
                patterns = NodeYaml.Get(yaml, "packages") switch
                {
                    null => ["**"],
                    YamlSequenceNode list =>
                    [
                        .. list.Children.Select(item => item is YamlScalarNode { Value: { } value }
                            ? value
                            : throw new InvalidDataException("Expected a pnpm package glob string."))
                    ],
                    _ => throw new InvalidDataException("Expected a pnpm packages list.")
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                              or YamlException or DecoderFallbackException)
            {
                diagnostics.Add(new("invalid-pnpm-workspace", workspace.Relative(config), error.Message));
                return null;
            }
        }

        if (patterns.IsEmpty)
        {
            return null;
        }

        Matcher matcher = new(StringComparison.Ordinal, preserveFilterOrder: true);
        foreach (string pattern in patterns)
        {
            bool exclude = pattern.StartsWith('!');
            string glob = exclude ? pattern[1..] : pattern;
            glob = glob.StartsWith("./", StringComparison.Ordinal) ? glob[2..] : glob;
            glob = glob.TrimEnd('/');
            if (glob.Length is 0 or > 1024 || Path.IsPathRooted(glob) ||
                glob.Split('/').Any(part => part is "." or ".." or "") ||
                glob.IndexOfAny(['\\', ':', '[', ']', '{', '}', '(', ')', '?', '!']) >= 0)
            {
                diagnostics.Add(new("unsupported-workspace-pattern", project.Manifest,
                    "Unsupported or unconfined workspace pattern: " + pattern));
                continue;
            }

            _ = exclude ? matcher.AddExclude(glob) : matcher.AddInclude(glob);
        }

        return matcher;
    }

    internal static EcosystemProjectId? FindRoot(string directory,
        IReadOnlyDictionary<string, (EcosystemProjectId Id, Matcher Matcher)> roots)
    {
        for (int separator = directory.LastIndexOf('/');
             separator >= 0;
             separator = directory.LastIndexOf('/', separator - 1))
        {
            if (roots.TryGetValue(directory[..separator], out (EcosystemProjectId Id, Matcher Matcher) root) &&
                root.Matcher.Match(directory[(separator + 1)..]).HasMatches)
            {
                return root.Id;
            }
        }

        return directory != "." && roots.TryGetValue(".", out (EcosystemProjectId Id, Matcher Matcher) top) &&
               top.Matcher.Match(directory).HasMatches
            ? top.Id
            : null;
    }
}