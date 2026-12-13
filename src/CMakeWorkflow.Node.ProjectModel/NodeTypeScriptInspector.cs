using System.Collections.Immutable;
using System.Text.Json;
using CMakeWorkflow.Ecosystems;
using static CMakeWorkflow.Node.ProjectModel.NodeManifestReader;

namespace CMakeWorkflow.Node.ProjectModel;

internal sealed class NodeTypeScriptInspector(
    EcosystemWorkspace workspace,
    ICollection<EcosystemDiagnostic> diagnostics)
{
    private const int MaximumConfigurations = 4096;
    private const int MaximumDepth = 64;

    private readonly Dictionary<string, TypeScriptConfiguration?> configurations = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly HashSet<string> visiting =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly HashSet<string> referenced =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly Queue<string> pendingReferences = new();

    internal async Task<ImmutableArray<TypeScriptConfiguration>> CompleteAsync(CancellationToken cancellationToken)
    {
        while (pendingReferences.TryDequeue(out string? path))
        {
            _ = await ReadAsync(path, cancellationToken);
        }

        ImmutableArray<TypeScriptConfiguration> ordered =
        [
            .. configurations.Values.OfType<TypeScriptConfiguration>()
                .OrderBy(item => item.Path, StringComparer.Ordinal)
        ];
        InspectReferenceCycles(ordered, cancellationToken);
        return ordered;
    }

    internal async Task<TypeScriptConfiguration?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string relative = workspace.Relative(path);
        if (visiting.Contains(relative))
        {
            diagnostics.Add(new("typescript-cycle", relative,
                "TypeScript configuration inheritance contains a cycle."));
            return null;
        }

        if (configurations.TryGetValue(relative, out TypeScriptConfiguration? cached))
        {
            return cached;
        }

        if (configurations.Count + visiting.Count >= MaximumConfigurations || visiting.Count >= MaximumDepth)
        {
            throw new InvalidDataException("TypeScript configuration graph exceeds inspection limits.");
        }

        _ = visiting.Add(relative);
        try
        {
            TypeScriptConfiguration result = await InspectAsync(path, cancellationToken);
            configurations.Add(relative, result);
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or InvalidDataException or ArgumentException)
        {
            diagnostics.Add(new("invalid-typescript-config", relative, error.Message));
            configurations.Add(relative, null);
            return null;
        }
        finally
        {
            _ = visiting.Remove(relative);
        }
    }

    private async Task<TypeScriptConfiguration> InspectAsync(string path, CancellationToken cancellationToken)
    {
        byte[] bytes = await workspace.ReadAsync(path, MaximumManifestBytes, cancellationToken);
        using JsonDocument document = Parse(bytes, jsonc: true);
        JsonElement config = RequireObject(document.RootElement);
        string directory = Path.GetDirectoryName(path)!;
        TypeScriptCompilerOptions declared = Get(config, "compilerOptions") is { } options
            ? CompilerOptions(RequireObject(options), directory)
            : new();
        ImmutableArray<string> extends = Get(config, "extends") is { ValueKind: JsonValueKind.String } parent
            ? [parent.GetString()!]
            : Strings(Get(config, "extends"), "extends");
        ImmutableArray<string> references = Get(config, "references") switch
        {
            null => [],
            { ValueKind: JsonValueKind.Array } array =>
            [
                .. array.EnumerateArray().Select(reference =>
                    Text(RequireObject(reference), "path") ??
                    throw new InvalidDataException("Project reference requires a path."))
            ],
            _ => throw new InvalidDataException("references must be an array.")
        };

        List<string> parentPaths = [];
        List<string> referencePaths = [];
        TypeScriptCompilerOptions effective = new();
        bool validInheritance = true;
        foreach (string parentPath in extends)
        {
            TypeScriptConfiguration? baseConfig =
                await InspectLinkAsync(path, directory, parentPath, true, parentPaths, cancellationToken);
            validInheritance &= baseConfig?.Effective is not null;
            if (baseConfig?.Effective is { } inherited)
            {
                effective = effective.Overlay(inherited);
            }
        }

        foreach (string reference in references)
        {
            _ = await InspectLinkAsync(path, directory, reference, false, referencePaths, cancellationToken);
        }

        return new(workspace.Relative(path), [.. parentPaths], [.. referencePaths], declared,
            validInheritance ? effective.Overlay(declared) : null);
    }

    private async Task<TypeScriptConfiguration?> InspectLinkAsync(string configPath, string directory, string target,
        bool isExtends, List<string> paths, CancellationToken cancellationToken)
    {
        if (isExtends && !(target.StartsWith("./", StringComparison.Ordinal) ||
                           target.StartsWith("../", StringComparison.Ordinal)))
        {
            diagnostics.Add(new("unsupported-typescript-extends", workspace.Relative(configPath),
                "Only relative TypeScript extends paths are supported: " + target));
            return null;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(target) || Path.IsPathRooted(target))
            {
                throw new InvalidDataException("TypeScript reference must be a nonempty relative path.");
            }

            string resolved = workspace.RequirePath(Path.Combine(directory, target));
            if (Directory.Exists(resolved) && !isExtends)
            {
                resolved = workspace.RequirePath(Path.Combine(resolved, "tsconfig.json"));
            }
            else if (!File.Exists(resolved) && !resolved.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                resolved = workspace.RequirePath(resolved + ".json");
            }

            paths.Add(workspace.Relative(resolved));
            if (!File.Exists(resolved))
            {
                throw new InvalidDataException("Referenced configuration does not exist: " + target);
            }

            // TypeScript does not inherit references. Inspect their graph after resolving
            // compiler option inheritance, so a referenced project can extend its parent.
            if (isExtends)
            {
                return await ReadAsync(resolved, cancellationToken);
            }

            if (referenced.Add(resolved))
            {
                if (referenced.Count > MaximumConfigurations)
                {
                    throw new InvalidDataException("TypeScript configuration graph exceeds inspection limits.");
                }

                pendingReferences.Enqueue(resolved);
            }

            return null;
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException
                                          or UnauthorizedAccessException)
        {
            diagnostics.Add(new("invalid-typescript-reference", workspace.Relative(configPath), error.Message));
            return null;
        }
    }

    private void InspectReferenceCycles(ImmutableArray<TypeScriptConfiguration> ordered,
        CancellationToken cancellationToken)
    {
        HashSet<string> visited = new(configurations.Comparer);
        HashSet<string> active = new(configurations.Comparer);
        Stack<(string Path, bool Finished)> pending = new();
        foreach (TypeScriptConfiguration config in ordered)
        {
            pending.Push((config.Path, false));
            while (pending.TryPop(out (string Path, bool Finished) current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (current.Finished)
                {
                    _ = active.Remove(current.Path);
                }
                else if (active.Contains(current.Path))
                {
                    diagnostics.Add(new("typescript-reference-cycle", current.Path,
                        "TypeScript project references contain a cycle."));
                }
                else if (visited.Add(current.Path) && configurations.GetValueOrDefault(current.Path) is { } source)
                {
                    _ = active.Add(current.Path);
                    pending.Push((current.Path, true));
                    foreach (string reference in source.References)
                    {
                        pending.Push((reference, false));
                    }
                }
            }
        }
    }

    private TypeScriptCompilerOptions CompilerOptions(JsonElement options, string directory) => new(
        DirectoryOption(Text(options, "rootDir"), directory), DirectoryOption(Text(options, "outDir"), directory),
        Text(options, "module"), Text(options, "moduleResolution"), Text(options, "target"),
        Boolean(options, "composite"), Boolean(options, "noEmit"), Boolean(options, "declaration"),
        Boolean(options, "incremental"));

    private string? DirectoryOption(string? value, string directory) => value is null
        ? null
        : workspace.Relative(workspace.RequirePath(Path.Combine(directory, value)));
}