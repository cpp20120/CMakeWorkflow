using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CMakeWorkflow.DotNet.Tooling;

/// <summary>Package evidence as reported by NuGet, with request and resolution kept distinct.</summary>
public sealed record NuGetPackageEvidence(
    string Id,
    string? RequestedVersion,
    string ResolvedVersion,
    string? ContentHash,
    string? PackagePath,
    ImmutableArray<string> TargetFrameworks,
    ImmutableArray<string> RuntimeIdentifiers)
{
    public ImmutableArray<NuGetPackageTargetEvidence> Targets { get; init; } = [];
    public string? Source { get; init; }
    public string? SourceEvidencePath { get; init; }
}

/// <summary>Package requirements observed in one NuGet target framework and optional runtime.</summary>
public sealed record NuGetPackageTargetEvidence(
    string Framework,
    string? RuntimeIdentifier,
    string? RequestedVersion,
    string? DependencyKind,
    bool? CentrallyManaged,
    ImmutableArray<NuGetDependencyEvidence> Dependencies);

/// <summary>One dependency edge reported by a package in the resolved assets graph.</summary>
public sealed record NuGetDependencyEvidence(string Id, string? RequestedVersion);

public sealed record NuGetRestoreEvidence(
    string ProjectAssetsPath,
    string? LockFilePath,
    ImmutableArray<NuGetPackageEvidence> Packages,
    string FingerprintSha256,
    ImmutableArray<string> Inputs);

/// <summary>Reads evidence produced by NuGet. The reader does not resolve or rewrite dependencies.</summary>
public static class NuGetEvidenceReader
{
    private const int MaximumInputFiles = 4096;
    private const int MaximumInputBytes = 64 * 1024 * 1024;
    private const int MaximumMetadataBytes = 16 * 1024;
    private const long MaximumTotalInputBytes = 256L * 1024 * 1024;

    public static async Task<NuGetRestoreEvidence> ReadAsync(string assetsPath, string? lockFilePath = null,
        IEnumerable<string>? additionalInputs = null, string? workspaceRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetsPath);
        string? workspace = workspaceRoot is null ? null : Path.GetFullPath(workspaceRoot);
        string assets = Path.GetFullPath(assetsPath);
        string? lockPath = lockFilePath is null ? null : Path.GetFullPath(lockFilePath);
        if (lockPath is not null && workspace is not null)
        {
            RequireWorkspaceFile(workspace, lockPath);
        }

        if (lockPath is not null && !File.Exists(lockPath))
        {
            lockPath = null;
        }

        StringComparer pathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        Dictionary<string, byte[]> digests = new(pathComparer);
        long totalBytes = 0;

        async Task<byte[]> ReadInputAsync(string path, int maximumBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (workspace is not null)
            {
                RequireWorkspaceFile(workspace, path);
            }

            if (digests.Count >= MaximumInputFiles && !digests.ContainsKey(path))
            {
                throw new InvalidDataException("NuGet evidence exceeds the input file count limit.");
            }

            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = stream.Length;
            if (length > maximumBytes || totalBytes + length > MaximumTotalInputBytes)
            {
                throw new InvalidDataException("NuGet evidence exceeds the input size limit.");
            }

            byte[] data = new byte[(int)length];
            await stream.ReadExactlyAsync(data, cancellationToken);
            if (stream.ReadByte() != -1)
            {
                throw new InvalidDataException("NuGet evidence input size changed while reading it.");
            }

            totalBytes += data.Length;
            digests[path] = SHA256.HashData(data);
            return data;
        }

        using JsonDocument document = JsonDocument.Parse(await ReadInputAsync(assets, MaximumInputBytes));
        using JsonDocument? lockDocument =
            lockPath is null ? null : JsonDocument.Parse(await ReadInputAsync(lockPath, MaximumInputBytes));
        foreach (string input in additionalInputs ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            string full = Path.GetFullPath(input);
            if (!digests.ContainsKey(full))
            {
                _ = await ReadInputAsync(full, MaximumInputBytes);
            }
        }

        JsonElement root = document.RootElement;
        Dictionary<string, Dictionary<string, JsonElement>> locked = ReadRequirements(
            ObjectProperty(lockDocument?.RootElement ?? default, "dependencies"));
        Dictionary<string, Dictionary<string, JsonElement>> declared = ReadRequirements(
            ObjectProperty(ObjectProperty(root, "project"), "frameworks"), "dependencies");
        Dictionary<string, List<NuGetPackageTargetEvidence>> targets = ReadTargets(root, declared, locked,
            cancellationToken);
        string? packageDirectory = SingleWorkspacePackageDirectory(root, workspace);
        List<NuGetPackageEvidence> packages = [];
        foreach (JsonProperty library in Fields(ObjectProperty(root, "libraries")))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryIdentity(library.Name, out string id, out string version) ||
                Text(library.Value, "type") != "package")
            {
                continue;
            }

            string? path = Text(library.Value, "path");
            string? hash = Text(library.Value, "sha512");
            ImmutableArray<NuGetPackageTargetEvidence> scopes =
                targets.TryGetValue(library.Name, out List<NuGetPackageTargetEvidence>? evidence)
                    ?
                    [
                        .. evidence.OrderBy(item => item.Framework, StringComparer.Ordinal)
                            .ThenBy(item => item.RuntimeIdentifier, StringComparer.Ordinal)
                    ]
                    : [];
            string? commonRequest =
                scopes.Select(item => item.RequestedVersion).Distinct(StringComparer.Ordinal).Take(2).ToArray() is
                    [
                        { } request]
                    ? request
                    : null;
            NuGetPackageEvidence package = new(id, commonRequest, version, hash, path,
                [.. scopes.Select(item => item.Framework).Distinct(StringComparer.Ordinal)],
                [
                    .. scopes.Select(item => item.RuntimeIdentifier).OfType<string>().Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)
                ])
            {
                Targets = scopes
            };
            if (workspace is not null && packageDirectory is not null && path is not null && hash is not null &&
                WorkspaceRelativePackagePath(path))
            {
                string metadata = Path.Combine(packageDirectory, path, ".nupkg.metadata");
                if (File.Exists(metadata))
                {
                    using JsonDocument sourceDocument =
                        JsonDocument.Parse(await ReadInputAsync(metadata, MaximumMetadataBytes));
                    JsonElement source = sourceDocument.RootElement;
                    if (Text(source, "contentHash") == hash && Text(source, "source") is { } sourceValue &&
                        SafeSource(sourceValue))
                    {
                        package = package with
                        {
                            Source = sourceValue,
                            SourceEvidencePath = PortablePath(workspace, metadata)
                        };
                    }
                }
            }

            packages.Add(package);
        }

        using IncrementalHash fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        fingerprint.AppendData("cmwf-nuget-evidence-v2\0"u8);
        byte[] pathLength = new byte[sizeof(int)];
        string[] orderedInputs =
            [.. digests.Keys.OrderBy(path => PortablePath(workspace, path), StringComparer.Ordinal)];
        foreach (string path in orderedInputs)
        {
            byte[] encodedPath = Encoding.UTF8.GetBytes(PortablePath(workspace, path));
            BinaryPrimitives.WriteInt32LittleEndian(pathLength, encodedPath.Length);
            fingerprint.AppendData(pathLength);
            fingerprint.AppendData(encodedPath);
            fingerprint.AppendData(digests[path]);
        }

        return new(assets, lockPath, [
                .. packages.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.Id, StringComparer.Ordinal)
                    .ThenBy(item => item.ResolvedVersion, StringComparer.Ordinal)
            ],
            Convert.ToHexStringLower(fingerprint.GetHashAndReset()), [.. orderedInputs]);
    }

    private static Dictionary<string, List<NuGetPackageTargetEvidence>> ReadTargets(JsonElement root,
        Dictionary<string, Dictionary<string, JsonElement>> declared,
        Dictionary<string, Dictionary<string, JsonElement>> locked, CancellationToken cancellationToken)
    {
        Dictionary<string, List<NuGetPackageTargetEvidence>> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty target in Fields(ObjectProperty(root, "targets")))
        {
            string[] name = target.Name.Split('/', 2);
            string framework = name[0];
            string? rid = name.Length == 2 ? name[1] : null;
            Dictionary<string, JsonElement>? lockForTarget = locked.GetValueOrDefault(target.Name);
            Dictionary<string, JsonElement>? declaredForFramework = declared.GetValueOrDefault(framework);
            foreach (JsonProperty package in Fields(target.Value))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryIdentity(package.Name, out string id, out string version))
                {
                    continue;
                }

                JsonElement lockEntry = lockForTarget?.GetValueOrDefault(id) ?? default;
                if (!string.Equals(Text(lockEntry, "resolved"), version, StringComparison.OrdinalIgnoreCase))
                {
                    lockEntry = default;
                }

                JsonElement declaredEntry = declaredForFramework?.GetValueOrDefault(id) ?? default;
                string? kind = Text(lockEntry, "type");
                if (kind is null && declaredEntry.ValueKind == JsonValueKind.Object)
                {
                    kind = Boolean(declaredEntry, "autoReferenced") == true ? "AutoReferenced" : "Direct";
                }

                string? request = Text(lockEntry, "requested") ?? Text(declaredEntry, "version");
                ImmutableArray<NuGetDependencyEvidence> dependencies =
                [
                    .. Fields(ObjectProperty(package.Value, "dependencies"))
                        .Select(item => new NuGetDependencyEvidence(item.Name, TextValue(item.Value)))
                        .OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(item => item.Id, StringComparer.Ordinal)
                ];
                if (!result.TryGetValue(package.Name, out List<NuGetPackageTargetEvidence>? scopes))
                {
                    result.Add(package.Name, scopes = []);
                }

                scopes.Add(new(framework, rid, request, kind, Boolean(declaredEntry, "versionCentrallyManaged"),
                    dependencies));
            }
        }

        return result;
    }

    private static Dictionary<string, Dictionary<string, JsonElement>> ReadRequirements(JsonElement scopes,
        string? property = null) =>
        Fields(scopes).ToDictionary(scope => scope.Name,
            scope => Fields(property is null ? scope.Value : ObjectProperty(scope.Value, property))
                .ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

    private static bool TryIdentity(string key, out string id, out string version)
    {
        int slash = key.IndexOf('/', StringComparison.Ordinal);
        id = slash > 0 ? key[..slash] : string.Empty;
        version = slash > 0 ? key[(slash + 1)..] : string.Empty;
        return id.Length > 0 && version.Length > 0;
    }

    private static IEnumerable<JsonProperty> Fields(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object ? element.EnumerateObject() : [];

    private static JsonElement ObjectProperty(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement value)
            ? value
            : default;

    private static string? Text(JsonElement element, string property) => TextValue(ObjectProperty(element, property));

    private static string? TextValue(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static bool? Boolean(JsonElement element, string property) =>
        ObjectProperty(element, property).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Undefined => throw new NotImplementedException(),
            JsonValueKind.Object => throw new NotImplementedException(),
            JsonValueKind.Array => throw new NotImplementedException(),
            JsonValueKind.String => throw new NotImplementedException(),
            JsonValueKind.Number => throw new NotImplementedException(),
            JsonValueKind.Null => throw new NotImplementedException(),
            _ => null
        };

    private static string? SingleWorkspacePackageDirectory(JsonElement root, string? workspace)
    {
        string[] configured = [.. Fields(ObjectProperty(root, "packageFolders")).Select(item => item.Name).Take(2)];
        if (workspace is null || configured is not [string directory] || !Path.IsPathFullyQualified(directory))
        {
            return null;
        }

        string full = Path.GetFullPath(directory);
        return IsWithinWorkspace(workspace, full) ? full : null;
    }

    private static bool WorkspaceRelativePackagePath(string path) => path.Length <= 512 &&
                                                                     !path.Contains('\\') &&
                                                                     !path.Contains(':') && path.Split('/').All(part =>
                                                                         part is not ("" or "." or "..") &&
                                                                         !part.Any(char.IsControl));

    private static bool SafeSource(string source) =>
        source.Length <= 4096 && Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme is "https" or "http" or "file" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 &&
        uri.Fragment.Length == 0;

    private static string PortablePath(string? workspace, string path) =>
        (workspace is null ? path : Path.GetRelativePath(workspace, path)).Replace(Path.DirectorySeparatorChar, '/');

    private static bool IsWithinWorkspace(string root, string path)
    {
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        StringComparison comparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(prefix, comparison) && path.Length > prefix.Length;
    }

    private static void RequireWorkspaceFile(string root, string file)
    {
        if (!IsWithinWorkspace(root, file))
        {
            throw new InvalidDataException("NuGet evidence input escapes the Workspace.");
        }

        string current = root;
        foreach (string segment in Path.GetRelativePath(root, file)
                     .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo entry = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (entry.LinkTarget is not null || (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0))
            {
                throw new InvalidDataException("NuGet evidence input traverses a symbolic link or reparse point.");
            }
        }
    }
}