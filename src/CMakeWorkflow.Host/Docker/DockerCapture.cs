using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Contracts.Docker;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Execution;

internal sealed class DockerCapture : MemoryStream
{
    internal static DockerCapture? For(DockerExecutionSpec? spec) =>
        spec?.Backend == DockerBackend.ComposeWorker ||
        spec?.Kind is ComposeConfig or ContainerWait or ContainerInspect or NetworkInspect or VolumeInspect
            ? new() : null;

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return Length + buffer.Length > 8 * 1024 * 1024
            ? throw new InvalidDataException("Docker response exceeds 8 MiB.")
            : base.WriteAsync(buffer, cancellationToken);
    }

    internal static async Task<ProcessArtifactEvidence> PublishEvidenceAsync(WorkspaceReadPaths paths,
        string output, string log, CancellationToken cancellationToken)
    {
        string leaf = "process-artifact-" + log;
        await using FileStream source = new(paths.Require(Path.Combine(output, log)), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite);
        await using FileStream artifact = new(paths.Require(Path.Combine(output, leaf)), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.Read);
        await source.CopyToAsync(artifact, cancellationToken);
        artifact.Position = 0;
        string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(artifact, cancellationToken));
        return new("docker.stdout", leaf, digest, artifact.Length);
    }

    internal void Publish(Stream stdout, DockerExecutionSpec spec, ProcessNodeReport result, string operationId)
    {
        if (result.Status != "succeeded")
        {
            return;
        }

        ReadOnlyMemory<byte> bytes = GetBuffer().AsMemory(0, checked((int)Length));
        if (spec.Backend == DockerBackend.ComposeWorker)
        {
            ComposeWorkerAdapter.Publish(bytes.Span, stdout, spec, result);
            return;
        }

        if (spec.Kind == ComposeConfig)
        {
            ComposeAdapter.WriteGraph(bytes, stdout);
            return;
        }

        stdout.Write(bytes.Span);
        if (spec.Kind != ContainerWait)
        {
            if (!Encoding.UTF8.GetString(bytes.Span).StartsWith(DockerProcessAdapter.Identity(operationId) + " ",
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException("Docker resource ownership label mismatch.");
            }

            return;
        }

        int exit = int.Parse(bytes.Span, CultureInfo.InvariantCulture);
        if (exit != 0)
        {
            result.Status = "failed";
            result.Error = $"Container exited with code {exit}.";
        }
    }
}
