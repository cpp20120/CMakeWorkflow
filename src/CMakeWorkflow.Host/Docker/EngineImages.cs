using System.Formats.Tar;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

internal sealed record RegistryBinding(string Endpoint, string DaemonId, string Registry, string Auth);

[JsonSerializable(typeof(RegistryBinding))]
internal partial class RegistryJson : JsonSerializerContext;

internal interface IEngineImages
{
    Task PullAsync(string image, string endpoint, string daemon, CancellationToken cancellationToken);
    Task BuildAsync(string image, string owner, byte[] context, CancellationToken cancellationToken);
}

internal sealed partial class EngineHttp : IEngineImages
{
    public async Task PullAsync(string image, string endpoint, string daemon, CancellationToken cancellationToken)
    {
        int slash = image.LastIndexOf('/');
        int separator = image.LastIndexOf('@');
        if (separator < 0)
        {
            separator = image.LastIndexOf(':');
        }

        string repository = separator > slash ? image[..separator] : image;
        string tag = separator > slash ? image[(separator + 1)..] : "latest";
        if (tag.Length == 0 || repository.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new InvalidDataException("Expected a single image reference.");
        }

        string route = prefix + "/images/create?fromImage=" + Uri.EscapeDataString(repository) +
                       "&tag=" + Uri.EscapeDataString(tag);
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(route, UriKind.Relative));
        string? path = Environment.GetEnvironmentVariable("CMWF_DOCKER_PULL_BINDING");
        if (!string.IsNullOrEmpty(path))
        {
            if (!Path.IsPathFullyQualified(path) || new FileInfo(path).Length > 16384)
            {
                throw new InvalidDataException("Invalid Host registry credential binding.");
            }

            byte[] data = await File.ReadAllBytesAsync(path, cancellationToken);
            RegistryBinding? binding;
            try
            {
                binding = JsonSerializer.Deserialize(data, RegistryJson.Default.RegistryBinding);
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Malformed Host registry credential binding.");
            }

            if (binding is not null && MatchesRegistry(binding, repository, endpoint, daemon))
            {
                request.Headers.Add("X-Registry-Auth", binding.Auth);
            }
        }

        await TransferAsync(request, cancellationToken);
    }

    internal static bool MatchesRegistry(RegistryBinding binding, string repository, string endpoint, string daemon)
    {
        int slash = repository.IndexOf('/', StringComparison.Ordinal);
        return slash > 0 && binding.Endpoint == endpoint && binding.DaemonId == daemon &&
               repository[..slash] == binding.Registry && (binding.Registry.Contains('.', StringComparison.Ordinal) ||
               binding.Registry.Contains(':', StringComparison.Ordinal) || binding.Registry == "localhost") &&
               !string.IsNullOrEmpty(binding.Auth) &&
               binding.Auth.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=');
    }

    public async Task BuildAsync(string image, string owner, byte[] context, CancellationToken cancellationToken)
    {
        string labels = Uri.EscapeDataString("{\"" + Owner + "\":\"" + owner + "\"}");
        string route = prefix + "/build?rm=1&t=" + Uri.EscapeDataString(image) + "&labels=" + labels;
        using ByteArrayContent content = new(context);
        content.Headers.ContentType = new("application/x-tar");
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(route, UriKind.Relative)) { Content = content };
        await TransferAsync(request, cancellationToken);
    }

    private async Task TransferAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        _ = response.EnsureSuccessStatusCode();
        string payload = await response.Content.ReadAsStringAsync(cancellationToken);
        ValidateProgress(payload);
    }

    // Docker can report a failed transfer inside an HTTP 200 response. Never surface the raw progress stream.
    internal static void ValidateProgress(string payload)
    {
        bool observed = false;
        using StringReader lines = new(payload);
        while (lines.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement item = document.RootElement;
            if (item.TryGetProperty("error", out _) || item.TryGetProperty("errorDetail", out _))
            {
                throw new InvalidDataException("Docker image transfer failed.");
            }

            observed |= item.TryGetProperty("status", out _) || item.TryGetProperty("stream", out _) ||
                        item.TryGetProperty("aux", out _);
        }

        if (!observed)
        {
            throw new InvalidDataException("Docker image transfer was not acknowledged.");
        }
    }

    // Only an explicitly staged directory is accepted. Do not guess Docker ignore-file semantics.
    internal static async Task<byte[]> ArchiveAsync(WorkspaceReadPaths paths, string directory,
        CancellationToken cancellationToken)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(paths.WorkspaceDirectory, directory)));
        if (paths.Require(root) != root)
        {
            throw new InvalidDataException("A staged Docker context cannot be redirected.");
        }

        if (Path.TrimEndingDirectorySeparator(root) == Path.TrimEndingDirectorySeparator(paths.WorkspaceDirectory))
        {
            throw new InvalidDataException("Stage a dedicated Docker build directory.");
        }

        using MemoryStream archive = new();
        int remaining = 4096;
        bool dockerfile = false;
        Stack<string> pending = new();
        pending.Push(root);
        using (TarWriter writer = new(archive, TarEntryFormat.Pax, leaveOpen: true))
        {
            while (pending.TryPop(out string? folder))
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(folder))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string leaf = Path.GetFileName(path);
                    if (paths.Require(path) != path)
                    {
                        throw new InvalidDataException("Redirected Docker build input.");
                    }

                    FileAttributes attributes = File.GetAttributes(path);
                    if (--remaining < 0 || attributes.HasFlag(FileAttributes.ReparsePoint) ||
                        leaf.EndsWith(".dockerignore", StringComparison.OrdinalIgnoreCase) ||
                        leaf.StartsWith('.') || leaf.Contains('\\', StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Use a staged context without links, hidden files or ignore rules.");
                    }

                    if (attributes.HasFlag(FileAttributes.Directory))
                    {
                        pending.Push(path);
                        continue;
                    }

                    string relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                    dockerfile |= relative == "Dockerfile";
                    await using FileStream source = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, path);
                    if (source.Length > (32 * 1024 * 1024) - archive.Length)
                    {
                        throw new InvalidDataException("Docker build context exceeds 32 MiB.");
                    }

                    PaxTarEntry entry = new(TarEntryType.RegularFile, relative) { DataStream = source };
                    await writer.WriteEntryAsync(entry, cancellationToken);
                }
            }
        }

        return dockerfile ? archive.ToArray() : throw new InvalidDataException("Staged context needs a Dockerfile.");
    }
}
