using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace CMakeWorkflow.DotNet.Tooling;

/// <summary>Package evidence as reported by NuGet, with request and resolution kept distinct.</summary>
public sealed record NuGetPackageEvidence(string Id, string RequestedVersion, string ResolvedVersion,
    string? ContentHash, string? PackagePath, ImmutableArray<string> TargetFrameworks,
    ImmutableArray<string> RuntimeIdentifiers);
public sealed record NuGetRestoreEvidence(string ProjectAssetsPath, string? LockFilePath,
    ImmutableArray<NuGetPackageEvidence> Packages, string FingerprintSha256, ImmutableArray<string> Inputs);

/// <summary>Reads evidence produced by NuGet; it never resolves or rewrites dependencies.</summary>
public static class NuGetEvidenceReader
{
    private const int MaximumInputFiles = 4096;
    private const long MaximumInputBytes = 64L * 1024 * 1024;

    public static async Task<NuGetRestoreEvidence> ReadAsync(string assetsPath, string? lockFilePath = null,
        IEnumerable<string>? additionalInputs = null, string? workspaceRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetsPath);
        string assets = Path.GetFullPath(assetsPath);
        string? lockPath = lockFilePath is null ? null : Path.GetFullPath(lockFilePath);
        List<string> inputs = [assets];
        if (lockPath is not null && File.Exists(lockPath))
        {
            inputs.Add(lockPath);
        }

        inputs.AddRange((additionalInputs ?? []).Select(Path.GetFullPath));
        if (workspaceRoot is not null)
        {
            string rootPath = Path.GetFullPath(workspaceRoot);
            foreach (string input in inputs)
            {
                RequireWorkspaceFile(rootPath, input);
            }
        }
        if (inputs.Count > MaximumInputFiles)
        {
            throw new InvalidDataException("NuGet evidence input count exceeds the configured bound.");
        }

        byte[][] data = new byte[inputs.Count][];
        for (int i = 0; i < inputs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileInfo file = new(inputs[i]);
            if (!file.Exists || file.Length > MaximumInputBytes)
            {
                throw new InvalidDataException("NuGet evidence input is missing or exceeds the 64 MiB bound: " + inputs[i]);
            }

            data[i] = await File.ReadAllBytesAsync(inputs[i], cancellationToken);
        }
        using JsonDocument document = JsonDocument.Parse(data[0]);
        JsonElement root = document.RootElement;
        Dictionary<string, HashSet<string>> frameworkByPackage = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> ridsByPackage = new(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("targets", out JsonElement targets))
        {
            foreach (JsonProperty target in targets.EnumerateObject())
            {
                int slash = target.Name.IndexOf('/', StringComparison.Ordinal);
                string framework = slash < 0 ? target.Name : target.Name[..slash];
                string? rid = slash < 0 ? null : target.Name[(slash + 1)..];
                foreach (JsonProperty package in target.Value.EnumerateObject())
                {
                    string key = package.Name;
                    if (!frameworkByPackage.TryGetValue(key, out HashSet<string>? frameworks))
                    {
                        frameworkByPackage.Add(key, frameworks = new(StringComparer.Ordinal));
                    }

                    _ = frameworks.Add(framework);
                    if (rid is not null)
                    {
                        if (!ridsByPackage.TryGetValue(key, out HashSet<string>? rids))
                        {
                            ridsByPackage.Add(key, rids = new(StringComparer.Ordinal));
                        }

                        _ = rids.Add(rid);
                    }
                }
            }
        }
        Dictionary<string, (string Requested, string Resolved)> locked = new(StringComparer.OrdinalIgnoreCase);
        if (lockPath is not null && File.Exists(lockPath))
        {
            using JsonDocument lockDocument = JsonDocument.Parse(data[1]);
            if (lockDocument.RootElement.TryGetProperty("dependencies", out JsonElement dependencies))
            {
                foreach (JsonProperty framework in dependencies.EnumerateObject())
                {
                    foreach (JsonProperty package in framework.Value.EnumerateObject())
                    {
                        string resolved = package.Value.TryGetProperty("resolved", out JsonElement resolvedNode) ? resolvedNode.GetString() ?? string.Empty : string.Empty;
                        string requested = package.Value.TryGetProperty("requested", out JsonElement requestedNode) ? requestedNode.GetString() ?? string.Empty : string.Empty;
                        locked[package.Name + "/" + resolved] = (requested, resolved);
                    }
                }
            }
        }
        List<NuGetPackageEvidence> packages = [];
        if (root.TryGetProperty("libraries", out JsonElement libraries))
        {
            foreach (JsonProperty library in libraries.EnumerateObject())
            {
                string[] identity = library.Name.Split('/', 2);
                if (identity.Length != 2 || !library.Value.TryGetProperty("type", out JsonElement type) ||
                    !string.Equals(type.GetString(), "package", StringComparison.Ordinal))
                {
                    continue;
                }

                string? path = library.Value.TryGetProperty("path", out JsonElement pathElement) ? pathElement.GetString() : null;
                string? hash = library.Value.TryGetProperty("sha512", out JsonElement hashElement) ? hashElement.GetString() : null;
                string key = identity[0] + "/" + identity[1];
                (string requested, string resolved) = locked.GetValueOrDefault(key, (identity[1], identity[1]));
                string packageKey = library.Name;
                packages.Add(new(identity[0], requested, resolved, hash, path,
                    frameworkByPackage.TryGetValue(packageKey, out HashSet<string>? frameworks) ? [.. frameworks.Order(StringComparer.Ordinal)] : [],
                    ridsByPackage.TryGetValue(packageKey, out HashSet<string>? rids) ? [.. rids.Order(StringComparer.Ordinal)] : []));
            }
        }
        using IncrementalHash fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach ((string path, byte[] bytes) in inputs.Select((path, index) => (path, data[index]))
                     .OrderBy(item => item.path, StringComparer.Ordinal))
        {
            fingerprint.AppendData(System.Text.Encoding.UTF8.GetBytes(path));
            fingerprint.AppendData([0]);
            fingerprint.AppendData(bytes);
            fingerprint.AppendData([0]);
        }
        return new(assets, lockPath, [.. packages.OrderBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.ResolvedVersion, StringComparer.Ordinal)],
            Convert.ToHexStringLower(fingerprint.GetHashAndReset()), [.. inputs]);
    }

    private static void RequireWorkspaceFile(string root, string file)
    {
        string prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!file.StartsWith(prefix, comparison))
        {
            throw new InvalidDataException("NuGet evidence input escapes the Workspace.");
        }

        string current = root;
        string relative = Path.GetRelativePath(root, file);
        foreach (string segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo entry = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("NuGet evidence input traverses a symbolic link or reparse point.");
            }
        }
    }
}
