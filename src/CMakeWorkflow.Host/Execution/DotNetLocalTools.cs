using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

internal static class DotNetLocalTools
{
    internal static async Task ValidateCommandAsync(DotNetExecutionSpec spec, string projectDirectory,
        WorkspaceReadPaths paths, CancellationToken cancellationToken)
    {
        string nested = paths.Require(Path.Combine(projectDirectory, ".config", "dotnet-tools.json"));
        string direct = paths.Require(Path.Combine(projectDirectory, "dotnet-tools.json"));
        string[] manifests = [.. new[] { nested, direct }.Where(File.Exists)];
        if (manifests is not [string manifest] || !spec.Inputs.Any(input =>
                input.Path == Path.GetRelativePath(paths.WorkspaceDirectory, manifest).Replace('\\', '/')))
        {
            throw new InvalidDataException(
                "Select a directory with exactly one fingerprinted local tool manifest: .config/dotnet-tools.json or dotnet-tools.json.");
        }

        await ValidateManifestAsync(manifest, spec.Entry, paths, cancellationToken);
    }

    internal static async Task ValidateManifestAsync(string manifest, string? command,
        WorkspaceReadPaths paths, CancellationToken cancellationToken)
    {
        using FileStream stream = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, manifest);
        if (stream.Length is < 1 or > 1024 * 1024)
        {
            throw new InvalidDataException("The local .NET tool manifest is empty or exceeds 1 MiB.");
        }

        using JsonDocument document = await JsonDocument.ParseAsync(stream,
            new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("isRoot", out JsonElement isRoot) ||
            isRoot.ValueKind != JsonValueKind.True || !root.TryGetProperty("tools", out JsonElement tools) ||
            tools.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                "The local .NET tool manifest must declare isRoot: true and a tools object.");
        }

        HashSet<string> commands = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty package in tools.EnumerateObject())
        {
            if (package.Value.ValueKind != JsonValueKind.Object ||
                !package.Value.TryGetProperty("version", out JsonElement version) ||
                version.ValueKind != JsonValueKind.String || !IsExactVersion(version.GetString()) ||
                !package.Value.TryGetProperty("commands", out JsonElement entries) ||
                entries.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException(
                    "Every local .NET tool requires an exact package version and an explicit command list.");
            }

            foreach (JsonElement entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: > 0 } name ||
                    !commands.Add(name))
                {
                    throw new InvalidDataException("Local .NET tool commands must be nonempty and unambiguous.");
                }
            }
        }

        if (command is not null && !commands.Contains(command))
        {
            throw new InvalidDataException(
                "The requested .NET tool command is absent from the pinned local tool manifest.");
        }
    }

    private static bool IsExactVersion(string? value)
    {
        if (value is not { Length: > 0 and <= 128 } ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '+')))
        {
            return false;
        }

        int suffix = value.IndexOfAny(['-', '+']);
        return Version.TryParse(suffix < 0 ? value : value[..suffix], out Version? version) && version.Build >= 0;
    }
}