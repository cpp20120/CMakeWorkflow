using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Ecosystems;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CMakeWorkflow.Node.ProjectModel;

internal static class NodeLockfiles
{
    private const int MaximumLockBytes = 32 * 1024 * 1024;

    private static readonly string[] Names =
        ["npm-shrinkwrap.json", "package-lock.json", "pnpm-lock.yaml", "yarn.lock"];

    internal static async Task<ImmutableArray<NodeLockfile>> InspectAsync(EcosystemWorkspace workspace,
        EcosystemProject project,
        ICollection<EcosystemDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        ImmutableArray<NodeLockfile>.Builder locks = ImmutableArray.CreateBuilder<NodeLockfile>();
        foreach (string name in Names)
        {
            string path = Path.Combine(workspace.Root, project.Id.Directory, name);
            if (!workspace.HasFile(path))
            {
                continue;
            }

            NodeLockfileKind kind = name switch
            {
                "npm-shrinkwrap.json" => NodeLockfileKind.NpmShrinkwrap,
                "package-lock.json" => NodeLockfileKind.Npm,
                "pnpm-lock.yaml" => NodeLockfileKind.Pnpm,
                _ => NodeLockfileKind.YarnUnknown
            };
            NodePackageManager manager = kind switch
            {
                NodeLockfileKind.Pnpm => NodePackageManager.Pnpm,
                NodeLockfileKind.YarnUnknown => NodePackageManager.Yarn,
                NodeLockfileKind.YarnClassic or NodeLockfileKind.YarnModern => NodePackageManager.Yarn,
                NodeLockfileKind.Npm or NodeLockfileKind.NpmShrinkwrap => NodePackageManager.Npm,
                _ => throw new InvalidOperationException("Unknown lockfile kind.")
            };
            try
            {
                byte[] bytes = await workspace.ReadAsync(path, MaximumLockBytes, cancellationToken);
                string relative = workspace.Relative(path);
                string fingerprint = Convert.ToHexStringLower(SHA256.HashData(bytes));
                string? version = null;
                bool supported = false;
                try
                {
                    (kind, version, supported) = Identify(kind, bytes, cancellationToken);
                    if (!supported)
                    {
                        diagnostics.Add(new("unsupported-lockfile", relative,
                            $"Unsupported lockfile format version '{version}'."));
                    }
                }
                catch (Exception error) when (error is JsonException or YamlException or DecoderFallbackException
                                                  or InvalidDataException)
                {
                    diagnostics.Add(new("invalid-lockfile", relative, error.Message));
                }

                locks.Add(new(project.Id, relative, kind, manager, fingerprint, version, supported));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                diagnostics.Add(new("unreadable-lockfile", workspace.Relative(path), error.Message));
            }
        }

        return locks.ToImmutable();
    }

    private static (NodeLockfileKind Kind, string? Version, bool Supported) Identify(NodeLockfileKind kind,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        if (kind is NodeLockfileKind.Npm or NodeLockfileKind.NpmShrinkwrap)
        {
            using JsonDocument document = NodeManifestReader.Parse(bytes);
            JsonElement root = NodeManifestReader.RequireObject(document.RootElement);
            int? npmVersion = NodeManifestReader.Get(root, "lockfileVersion") is
            { ValueKind: JsonValueKind.Number } number &&
                              number.TryGetInt32(out int parsed)
                ? parsed
                : null;
            return (kind, npmVersion?.ToString(CultureInfo.InvariantCulture), npmVersion is 1 or 2 or 3);
        }

        if (kind == NodeLockfileKind.YarnUnknown)
        {
            string text = Encoding.UTF8.GetString(bytes.AsSpan(0, Math.Min(bytes.Length, 4096))).TrimStart('\ufeff');
            using StringReader reader = new(text);
            while (reader.ReadLine() is { } line && (line.Length == 0 || line.StartsWith('#')))
            {
                if (line == "# yarn lockfile v1")
                {
                    return (NodeLockfileKind.YarnClassic, "1", true);
                }
            }
        }

        YamlMappingNode rootMap = NodeYaml.Read(bytes, cancellationToken, allowAliases: true);
        if (kind == NodeLockfileKind.Pnpm)
        {
            string? version = (NodeYaml.Get(rootMap, "lockfileVersion") as YamlScalarNode)?.Value;
            return (kind, version, version is "5.3" or "5.4" or "6.0" or "9.0");
        }

        string? yarnVersion = NodeYaml.Get(rootMap, "__metadata") is YamlMappingNode metadata
            ? (NodeYaml.Get(metadata, "version") as YamlScalarNode)?.Value
            : null;
        return (yarnVersion is null ? kind : NodeLockfileKind.YarnModern, yarnVersion,
            yarnVersion is "4" or "5" or "6" or "8");
    }
}