using System.Collections.Immutable;
using System.Text.Json;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.Node.ProjectModel;

internal static class NodeManifestReader
{
    internal const int MaximumManifestBytes = 1024 * 1024;
    private static readonly string[] EntryPoints = ["main", "module", "types", "typings"];

    internal static async Task<NodePackageManifest> ReadAsync(EcosystemWorkspace workspace, string path,
        CancellationToken cancellationToken)
    {
        byte[] bytes = await workspace.ReadAsync(path, MaximumManifestBytes, cancellationToken);
        using JsonDocument document = Parse(bytes);
        JsonElement root = RequireObject(document.RootElement);
        string? name = Text(root, "name");
        string? version = Text(root, "version");
        if (name is not null &&
            (string.IsNullOrWhiteSpace(name) || name.Any(char.IsWhiteSpace) || name.Any(char.IsControl)))
        {
            throw new InvalidDataException("Package name is empty or contains whitespace.");
        }

        ImmutableArray<NodeNamedValue> binaries = Get(root, "bin") is { ValueKind: JsonValueKind.String } executable
            ? [new(name?.Split('/')[^1] ?? "", executable.GetString()!)]
            : Named(root, "bin");
        JsonElement? workspaces = Get(root, "workspaces");
        if (workspaces is { ValueKind: JsonValueKind.Object } workspaceObject)
        {
            workspaces = Get(RequireObject(workspaceObject), "packages") ??
                         throw new InvalidDataException("workspaces.packages is required in object syntax.");
        }

        return new(name, version, Boolean(root, "private") ?? false,
            Text(root, "type") switch
            {
                null => NodeModuleKind.Unspecified,
                "commonjs" => NodeModuleKind.CommonJs,
                "module" => NodeModuleKind.Module,
                _ => NodeModuleKind.Unsupported
            },
            Named(root, "scripts"),
            [
                .. Dependencies(root, "dependencies", NodeDependencyKind.Runtime),
                .. Dependencies(root, "devDependencies", NodeDependencyKind.Development),
                .. Dependencies(root, "peerDependencies", NodeDependencyKind.Peer),
                .. Dependencies(root, "optionalDependencies", NodeDependencyKind.Optional)
            ],
            Named(root, "engines"), ParseManager(Text(root, "packageManager")), Strings(workspaces, "workspaces"),
            [
                .. EntryPoints.Select(key => (key, Value: Text(root, key)))
                    .Where(field => field.Value is not null)
                    .Select(field => new NodeNamedValue(field.key, field.Value!))
            ],
            binaries, ReadMapping(Get(root, "exports")), ReadMapping(Get(root, "imports")))
        {
            Extension = Extension(root, name, version)
        };
    }

    private static VsCodeExtensionManifest? Extension(JsonElement root, string? name, string? version)
    {
        string? engine = Named(root, "engines").FirstOrDefault(item => item.Name == "vscode")?.Value;
        return engine is null
            ? null
            : new(name, Text(root, "publisher"), version, engine, Text(root, "main"), Text(root, "browser"),
                Strings(Get(root, "activationEvents"), "activationEvents"),
                Strings(Get(root, "extensionDependencies"), "extensionDependencies"),
                Strings(Get(root, "extensionPack"), "extensionPack"),
                Get(root, "contributes")?.Clone(), Get(root, "vsce")?.Clone());
    }

    private static NodeModuleMapping? ReadMapping(JsonElement? element)
    {
        if (element is null)
        {
            return null;
        }

        JsonElement value = element.Value;
        return value.ValueKind switch
        {
            JsonValueKind.Null => new(NodeModuleMappingKind.Blocked, null, [], [], null),
            JsonValueKind.String => new(NodeModuleMappingKind.Target, value.GetString(), [], [], null),
            JsonValueKind.Array => new(NodeModuleMappingKind.Fallbacks, null, [],
                [.. value.EnumerateArray().Select(item => ReadMapping(item)!)], null),
            JsonValueKind.Object => new(NodeModuleMappingKind.Mappings, null,
            [
                .. value.EnumerateObject()
                    .Select(item => new NodeModuleMappingEntry(item.Name, ReadMapping(item.Value)!))
            ], [], null),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Undefined =>
                new(NodeModuleMappingKind.Unsupported, null, [], [], value.Clone()),
            _ => throw new InvalidDataException("Unknown module mapping declaration.")
        };
    }

    private static NodePackageManagerDeclaration? ParseManager(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        int separator = raw.IndexOf('@', StringComparison.Ordinal);
        NodePackageManager? manager = separator > 0
            ? raw[..separator] switch
            {
                "npm" => NodePackageManager.Npm,
                "pnpm" => NodePackageManager.Pnpm,
                "yarn" => NodePackageManager.Yarn,
                _ => null
            }
            : null;
        string? version = separator > 0 ? raw[(separator + 1)..] : null;
        int integrity = version?.IndexOf('+', StringComparison.Ordinal) ?? -1;
        string? suffix = integrity >= 0 ? version![(integrity + 1)..] : null;
        bool hasIntegrity = suffix is not null && (suffix.StartsWith("sha224.", StringComparison.Ordinal) ||
                                                   suffix.StartsWith("sha256.", StringComparison.Ordinal) ||
                                                   suffix.StartsWith("sha384.", StringComparison.Ordinal) ||
                                                   suffix.StartsWith("sha512.", StringComparison.Ordinal));
        return hasIntegrity ? new(raw, manager, version![..integrity], suffix) : new(raw, manager, version, null);
    }

    private static IEnumerable<NodeDependency>
        Dependencies(JsonElement root, string property, NodeDependencyKind kind) =>
        Named(root, property).Select(value => new NodeDependency(value.Name, value.Value, kind));

    internal static JsonDocument Parse(ReadOnlyMemory<byte> bytes, bool jsonc = false)
    {
        ReadOnlySpan<byte> bom = [0xef, 0xbb, 0xbf];
        return JsonDocument.Parse(bytes.Span.StartsWith(bom) ? bytes[3..] : bytes, new JsonDocumentOptions
        {
            MaxDepth = 48,
            AllowTrailingCommas = jsonc,
            CommentHandling = jsonc ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow,
            AllowDuplicateProperties = false
        });
    }

    internal static JsonElement RequireObject(JsonElement value) => value.ValueKind == JsonValueKind.Object
        ? value
        : throw new InvalidDataException("Expected a JSON object.");

    internal static JsonElement? Get(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement value) ? value : null;

    internal static string? Text(JsonElement root, string key) =>
        Get(root, key) is { } value ? RequireText(value, key) : null;

    internal static string RequireText(JsonElement value, string key) => value.ValueKind == JsonValueKind.String
        ? value.GetString()!
        : throw new InvalidDataException(key + " must be a string.");

    internal static bool? Boolean(JsonElement root, string key) => Get(root, key)?.ValueKind switch
    {
        null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array or JsonValueKind.Object
            or JsonValueKind.Number or JsonValueKind.String =>
            throw new InvalidDataException(key + " must be a Boolean."),
        _ => throw new InvalidDataException(key + " must be a Boolean.")
    };

    internal static ImmutableArray<string> Strings(JsonElement? element, string key) => element switch
    {
        null => [],
        { ValueKind: JsonValueKind.Array } array =>
            [.. array.EnumerateArray().Select(value => RequireText(value, key))],
        _ => throw new InvalidDataException(key + " must be an array of strings.")
    };

    private static ImmutableArray<NodeNamedValue> Named(JsonElement root, string key) =>
        Get(root, key) is { } map
            ?
            [
                .. RequireObject(map).EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal)
                    .Select(item => new NodeNamedValue(item.Name, RequireText(item.Value, key + "." + item.Name)))
            ]
            : [];
}