using CMakeWorkflow.Contracts.Docker;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Contracts.Node;

namespace CMakeWorkflow.Scripting;

/// <summary>A detached snapshot of exact workflow manifest bytes and their SHA-256.</summary>
public sealed class WorkflowManifest
{
    private readonly byte[] bytes;
    private readonly DockerWorkflowDefinition? docker;

    internal WorkflowManifest(string name, byte[] bytes, string domain = "cmake",
        DockerWorkflowDefinition? docker = null)
    {
        Name = name;
        Domain = domain;
        this.bytes = bytes;
        this.docker = docker;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>The authoring label. It is not part of the wire manifest or its digest.</summary>
    public string Name { get; }

    public string Domain { get; }

    public string Sha256 { get; }
    public string FileName => ".cmwf-workflow-" + Sha256 + ".json";

    public byte[] CopyBytes() => (byte[])bytes.Clone();

    public WorkflowDocument ToDefinition() =>
        JsonSerializer.Deserialize(bytes, WorkflowDefinitionJson.Default.WorkflowDocument)!;

    public DockerWorkflowDefinition ToDockerDefinition() =>
        docker ?? JsonSerializer.Deserialize(bytes, DockerWorkflowJson.Default.DockerWorkflowDefinition)!;

    public NodeWorkflowDefinition ToNodeDefinition() =>
        JsonSerializer.Deserialize(bytes, NodeWorkflowJson.Default.NodeWorkflowDefinition)!;

    public DotNetWorkflowDefinition ToDotNetDefinition() =>
        JsonSerializer.Deserialize(bytes, DotNetWorkflowJson.Default.DotNetWorkflowDefinition)!;

    /// <summary>Publishes the exact bytes in an existing local directory and returns the local file path.</summary>
    /// <remarks>
    /// The Host resolves relative workflow paths from the directory containing the staged manifest.
    /// Choose the local directory explicitly. Save neither stages remote files nor starts an operation.
    /// </remarks>
    public async Task<string> SaveAsync(string absoluteDirectory, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absoluteDirectory);
        if (!Path.IsPathFullyQualified(absoluteDirectory))
        {
            throw new ArgumentException("Provide an absolute local manifest base directory.",
                nameof(absoluteDirectory));
        }

        string path = Path.Combine(Path.GetFullPath(absoluteDirectory), FileName);
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path))
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                 bufferSize: 8192, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(bytes, ct);
                    await stream.FlushAsync(ct);
                }

                ct.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporary, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // A concurrent publisher won. Check its exact bytes below.
                }
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        FileInfo info = new(path);
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("A saved workflow manifest must be a regular file.");
        }

        await using FileStream saved = File.OpenRead(path);
        return saved.Length == bytes.Length && Convert.ToHexStringLower(await SHA256.HashDataAsync(saved, ct)) == Sha256
            ? path
            : throw new InvalidDataException("The existing workflow manifest differs from the authored bytes.");
    }

    /// <summary>Stages the workflow in an existing directory on the connected Host.</summary>
    /// <remarks>Docker authoring exports remain JSON for interchange. Docker preparation returns the SHA-256
    /// of the Host's canonical binary source, not the optional JSON export digest.</remarks>
    public Task<PreparedWorkflow> PrepareAsync(WorkflowService workflows, string hostResultsDirectory,
        string manifestBase = ".", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workflows);
        return docker is null
            ? workflows.PrepareManifestAsync(bytes, Sha256, hostResultsDirectory, manifestBase, ct)
            : workflows.PrepareDockerAsync(docker, hostResultsDirectory, manifestBase, ct);
    }

    /// <summary>Creates a preflight request for explicitly staged authored bytes on the Host.</summary>
    /// <remarks>The Host validates paths and bytes. No controller path translation or file transfer is implied.
    /// For prepared binary Docker sources, use the SHA-256 from the preparation receipt with the process execution API.</remarks>
    public WorkflowPreflightOptions AtHost(string hostManifest, string hostResultsDirectory, int jobs = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostManifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostResultsDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(jobs, 1);
        return new(hostManifest, Sha256, jobs, hostResultsDirectory);
    }
}