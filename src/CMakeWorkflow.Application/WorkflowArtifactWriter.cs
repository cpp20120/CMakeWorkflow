using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Application;

/// <summary>Publishes an external canonical workflow frame without overwriting existing evidence.</summary>
public static class WorkflowArtifactWriter
{
    public static async Task<AuthoredWorkflowArtifact> PublishAsync(WorkflowDocument workflow, string outputPath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        byte[] segment = CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(workflow));
        string destination = Path.GetFullPath(outputPath);
        string sha = await PublishFrameAsync(CapnpWire.Frame(segment), destination, ct);
        return new(destination, sha);
    }

    // Existing trusted internal codecs own validation; the temporary migration
    // friend CLI may call this until all authoring consumers have moved.
    internal static async Task<string> PublishFrameAsync(byte[] bytes, string frame, CancellationToken ct)
    {
        string destination = Path.GetFullPath(frame);
        string stage = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (FileStream output = new(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await output.WriteAsync(bytes, ct);
                await output.FlushAsync(ct);
                RandomAccess.FlushToDisk(output.SafeFileHandle);
            }

            ct.ThrowIfCancellationRequested();
            DurableByteWriter.PublishNewFile(stage, destination);
        }
        finally
        {
            File.Delete(stage);
        }

        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    }
}
