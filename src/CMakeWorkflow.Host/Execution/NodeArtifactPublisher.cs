using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

internal static class NodeArtifactPublisher
{
    internal static string Source(NodeExecutionArtifact artifact, WorkspaceReadPaths paths, string runInput) =>
        Source(artifact.Path, paths, runInput);

    internal static string DotNetSource(NodeExecutionArtifact artifact, WorkspaceReadPaths paths, string runInput) =>
        Source(DotNetProcessContract.ArtifactPayloadPath(artifact), paths, runInput);

    private static string Source(string path, WorkspaceReadPaths paths, string runInput) =>
        path.StartsWith("@run/", StringComparison.Ordinal)
            ? Path.Combine(runInput, path[5..])
            : Path.Combine(paths.WorkspaceDirectory, path);

    internal static async Task<NodeArtifactPublication> PublishAsync(NodeExecutionSpec node,
        WorkspaceReadPaths paths, string output, string log, bool succeeded, CancellationToken cancellationToken)
        => await PublishAsync(node.Artifacts, paths, output, log, succeeded, node.Kind == NodeOperationKind.Vsix, false,
            cancellationToken);

    internal static Task<NodeArtifactPublication> PublishDotNetAsync(
        ImmutableArray<NodeExecutionArtifact> artifacts, WorkspaceReadPaths paths,
        string output, string log, bool succeeded, CancellationToken cancellationToken) =>
        PublishAsync(artifacts, paths, output, log, succeeded, false, true, cancellationToken);

    private static async Task<NodeArtifactPublication> PublishAsync(
        ImmutableArray<NodeExecutionArtifact> artifacts, WorkspaceReadPaths paths,
        string output, string log, bool succeeded, bool verifyVsix, bool dotnet, CancellationToken cancellationToken)
    {
        string stem = Path.GetFileNameWithoutExtension(log);
        string runInput = Path.Combine(output, stem + ".inputs");
        ImmutableArray<ProcessArtifactEvidence>.Builder evidence =
            ImmutableArray.CreateBuilder<ProcessArtifactEvidence>();
        List<string> errors = [];
        for (int i = 0; i < artifacts.Length; i++)
        {
            NodeExecutionArtifact artifact = artifacts[i];
            string source = Source(artifact, paths, runInput);
            string leaf = "process-artifact-" + stem + "-" + i.ToString(CultureInfo.InvariantCulture);
            try
            {
                if (dotnet && DotNetProcessContract.IsManagedAssemblyArtifact(artifact))
                {
                    if (succeeded)
                    {
                        string bundle = paths.Require(Path.Combine(output, leaf));
                        (string digest, long length) = await ManagedAssemblyArtifact.PublishAsync(paths,
                            DotNetSource(artifact, paths, runInput), bundle, cancellationToken);
                        evidence.Add(new(artifact.Name, leaf, digest, length));
                    }

                    continue;
                }

                await using FileStream? input = OperationArtifactFile.OpenCatalogFile(paths.WorkspaceDirectory, source,
                    optional: !artifact.Required || !succeeded);
                if (input is null)
                {
                    continue;
                }

                string snapshot = paths.Require(Path.Combine(output, leaf));
                (string hash, long bytes) = await SnapshotAsync(input, snapshot, cancellationToken);
                evidence.Add(new(artifact.Name, leaf, hash, bytes));
                if (verifyVsix && artifact.Path.EndsWith(".vsix", StringComparison.Ordinal))
                {
                    await VerifyVsixAsync(snapshot, cancellationToken);
                }

                if (artifact.ReportFormat is { } format)
                {
                    byte[] normalized =
                        await NodeTestNormalization.NormalizeAsync(snapshot, format, hash, succeeded,
                            cancellationToken);
                    string name = leaf + ".json";
                    await using FileStream published = new(paths.Require(Path.Combine(output, name)),
                        FileMode.CreateNew,
                        FileAccess.Write, FileShare.None);
                    await published.WriteAsync(normalized, cancellationToken);
                    evidence.Add(new(artifact.Name + ".normalized", name,
                        Convert.ToHexStringLower(SHA256.HashData(normalized)), normalized.Length));
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException
                                              or System.Xml.XmlException or KeyNotFoundException or FormatException
                                              or InvalidOperationException)
            {
                errors.Add(artifact.Name + ": " + error.Message);
            }
        }

        return new(evidence.ToImmutable(),
            errors.Count == 0 ? null : "Node.js artifact or report validation failed: " + string.Join(" ", errors));
    }

    private static async Task<(string Sha256, long Bytes)> SnapshotAsync(FileStream input, string snapshot,
        CancellationToken cancellationToken)
    {
        const long MaximumBytes = 256L * 1024 * 1024;
        long length = input.Length;
        if (length > MaximumBytes)
        {
            throw new InvalidDataException("Declared Node.js artifact exceeds 256 MiB.");
        }

        long stamp = File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks;
        await using FileStream file = new(snapshot, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        byte[] buffer = new byte[64 * 1024];
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (file.Position + count > length)
            {
                throw new InvalidDataException("Declared artifact grew during snapshot.");
            }

            await file.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }

        if (file.Length != length || input.Length != length ||
            File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks != stamp)
        {
            throw new InvalidDataException("Declared artifact changed during snapshot.");
        }

        await file.FlushAsync(cancellationToken);
        file.Position = 0;
        return (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken)), length);
    }

    private static async Task VerifyVsixAsync(string path, CancellationToken cancellationToken)
    {
        await using ZipArchive zip = await ZipFile.OpenReadAsync(path, cancellationToken);
        ZipArchiveEntry[] manifests = [.. zip.Entries.Where(item => item.FullName == "extension/package.json")];
        if (manifests is not [{ Length: > 0 and <= 1024 * 1024 } entry] ||
            zip.GetEntry("extension.vsixmanifest") is null ||
            zip.Entries.Any(item => item.FullName.StartsWith('/') ||
                                    item.FullName.Contains('\\', StringComparison.Ordinal) ||
                                    item.FullName.Split('/').Any(part => part is "." or "..")))
        {
            throw new InvalidDataException("VSIX archive lacks its manifest or contains an unsafe entry.");
        }

        await using Stream input = await entry.OpenAsync(cancellationToken);
        using JsonDocument manifest = await JsonDocument.ParseAsync(input, cancellationToken: cancellationToken);
        JsonElement value = manifest.RootElement;
        if (!value.TryGetProperty("publisher", out JsonElement publisher) ||
            publisher.ValueKind != JsonValueKind.String ||
            !value.TryGetProperty("name", out JsonElement name) || name.ValueKind != JsonValueKind.String ||
            !value.TryGetProperty("version", out JsonElement version) || version.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("VSIX extension identity is incomplete.");
        }
    }
}