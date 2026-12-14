using System.Security.Cryptography;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Client;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task ArtifactScalingAsync(string cli, int count)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(15));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-artifact-scale-");
        try
        {
            string root = temp.FullName;
            string build = Path.Combine(root, "build");
            string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
            await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "CMakeLists.txt"),
                "cmake_minimum_required(VERSION 3.26)\nproject(artifact_scale NONE)\n", ct);
            await RunCommandAsync("cmake", ["-S", root, "-B", build, "-G", "Ninja"], ct);
            BinaryWorkflowSubmission.InitializeWorkspace(root);
            WorkflowDocument document = new()
            {
                SchemaVersion = 2,
                Contexts = { ["tree"] = new() { BuildDirectory = build } },
                Nodes =
                [
                    .. Enumerable.Range(0, count).Select(i => new WorkflowNode
                    {
                        Id = FormattableString.Invariant($"node-{i:D6}"), Context = "tree", Kind = "inspect"
                    })
                ]
            };
            byte[] frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(document)));
            string manifest = Path.Combine(root, "workflow.capnp");
            await File.WriteAllBytesAsync(manifest, frame, ct);
            using Peer peer = await Peer.StartAsync(cli, root, ct);
            await using CMakeWorkflowClient client =
                await CMakeWorkflowClient.ConnectAsync(new(peer.Endpoint, root), ct);
            WorkflowOperation operation = await client.Executions.StartAsync(new(BinaryWorkflowSubmission.Domain,
                "artifact-scale", manifest, Convert.ToHexString(SHA256.HashData(frame)), 4, Path.Combine(root, "run"))
            {
                HistoryPolicy = new(HistoryPolicyMode.Disabled)
            }, ct);
            OperationSnapshot terminal = await operation.WaitForCompletionAsync(ct: ct);
            Require(terminal.State == "succeeded", "Artifact verification prevented durable finalization.");

            // Inspect nodes name optional logs without creating them. Materialize those files to
            // exercise the full page size and a real chunk at the end of the catalog.
            for (int i = 0; i < count; i++)
            {
                string stem = FormattableString.Invariant($"node-{i:D6}");
                await File.WriteAllTextAsync(Path.Combine(root, "run", stem + ".stdout.log"), stem, ct);
                await File.WriteAllTextAsync(Path.Combine(root, "run", stem + ".stderr.log"), "", ct);
            }

            int? cursor = 0;
            string? revision = null;
            HashSet<string> ids = new(StringComparer.Ordinal);
            Client.Workflows.OperationArtifactInfo? lateArtifact = null;
            while (cursor is int offset)
            {
                Client.Workflows.OperationArtifactList page =
                    await operation.ListArtifactPageAsync(offset, ct);
                revision ??= page.ReportSha256;
                Require(page.ReportSha256 == revision && page.Artifacts.Count <= 512,
                    "Artifact page exceeds its bound or changed terminal report identity.");
                foreach (Client.Workflows.OperationArtifactInfo entry in page.Artifacts)
                {
                    Require(ids.Add(entry.ArtifactId), "An artifact appeared on multiple pages.");
                    if (entry.ArtifactId == FormattableString.Invariant($"stdout:node-{count - 1:D6}"))
                    {
                        lateArtifact = entry;
                    }
                }

                cursor = page.NextCandidateOffset;
                Require(cursor is null || cursor > offset, "Artifact cursor did not advance.");
            }

            int expectedCount = (count * 2) + 2;
            Require(ids.Count == expectedCount && lateArtifact is not null,
                "Paged discovery did not expose both logs per node and both report artifacts.");
            Client.Workflows.OperationArtifactChunk chunk =
                await operation.ReadArtifactChunkAsync(lateArtifact!, 0, ct: ct);
            Require(chunk.Eof && Convert.ToHexString(SHA256.HashData(chunk.Content)) == lateArtifact!.Sha256,
                "Late artifact chunk did not match the page digest.");
            Console.WriteLine($"PASS {nameof(ArtifactScalingAsync)} ({count} nodes, {ids.Count} artifacts)");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}