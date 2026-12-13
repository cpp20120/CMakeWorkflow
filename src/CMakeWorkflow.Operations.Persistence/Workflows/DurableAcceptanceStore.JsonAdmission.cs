using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Persistence;
using System.Text.Json;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Host.Workflows;

public sealed partial class DurableAcceptanceStore
{
    private const string NativeJsonAdmissionSchema = """
                                                     CREATE TABLE workflow_json_inputs (
                                                         operation_id TEXT PRIMARY KEY NOT NULL REFERENCES workflow_binary_inputs(operation_id),
                                                         source_sha256 TEXT NOT NULL CHECK(length(source_sha256)=64)
                                                     ) STRICT;
                                                     """;

    // JSON is an ingress format, not execution state. Keep the public SHA and request
    // identity intact while committing a separate, verified native document descriptor.
    internal async Task<AcceptedWorkflow> AcceptWorkflowAsync(WorkflowStartRequest request, CancellationToken ct)
    {
        DurableImmutableRequest normalized = NormalizeWorkflowRequest(request);
        if (!UsesNativeJsonAdmission)
        {
            return AcceptImmutableCanonical(normalized);
        }

        WorkspaceReadPaths paths = new(workspace);
        string source = normalized.SnapshotPath;
        string results = normalized.ResultsDirectory;
        if (WorkflowLedgerPath.InBinaryMetadata(workspace, source) ||
            WorkflowLedgerPath.InBinaryMetadata(workspace, results))
        {
            throw new ArgumentException("Submission and results paths must be outside execution metadata.",
                nameof(request));
        }

        string expected = Convert.ToHexStringLower(Convert.FromHexString(normalized.SnapshotSha256));
        if (Find(normalized.ClientRequestId) is { } existing)
        {
            if (existing.RequestDigest != normalized.RequestDigest ||
                ReadBinaryInput(existing.OperationId) is not { } retained || retained.JsonSourceSha256 != expected)
            {
                throw new InvalidOperationException("request_id_conflict");
            }

            using DocumentSession verified =
                await BinaryWorkflowAdmission.OpenVerifiedAsync(this, retained.Document, ct);
            return existing;
        }

        await using FileStream file = OperationArtifactFile.OpenRead(workspace, source);
        if (file.Length is < 1 or > DocumentStore.MaximumStoredDocumentBytes)
        {
            throw new InvalidDataException("Workflow JSON is outside the supported size range.");
        }

        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, ct);
        if (file.ReadByte() != -1 || !string.Equals(Hex(bytes), expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("stale_manifest");
        }

        WorkflowDocument workflow = JsonSerializer.Deserialize(bytes, WorkflowDefinitionJson.Default.WorkflowDocument)
                                    ?? throw new InvalidDataException("Empty workflow document.");
        string[] selection = WorkflowNodeSelection.Normalize(request.Only);
        if (normalized.SourceSnapshotId is { } snapshot)
        {
            await ValidateBinarySourceAsync(paths, source, workflow, selection, snapshot, ct);
        }
        else
        {
            RequireDispatchablePlan(await WorkflowPlanner.LoadDocumentAsync(source, workflow,
                expected.ToUpperInvariant(), selection, null, ct, paths.Read));
        }

        EncodedDocument encoded = WorkflowDocuments.Encode(workflow, production: true);
        WorkflowDocument projected = WorkflowDocuments.ReadBinary(encoded.Bytes, encoded.Descriptor.Codec);
        using JsonDocument submitted = JsonDocument.Parse(WorkflowDocuments.Project(workflow));
        using JsonDocument roundTrip = JsonDocument.Parse(WorkflowDocuments.Project(projected));
        if (!JsonElement.DeepEquals(submitted.RootElement, roundTrip.RootElement))
        {
            throw new InvalidDataException("Workflow JSON cannot be represented without loss in native persistence.");
        }

        DocumentStore documents = await OpenExecutionDocumentsAsync(ct);
        DocumentDescriptor descriptor =
            await documents.ImportBinaryRetainedAsync(encoded.Bytes, "execution-json-input/" + expected, ct);
        ct.ThrowIfCancellationRequested();
        BinaryWorkflowInput admitted = new(descriptor, source, results, request.Jobs, expected);
        AcceptedWorkflow accepted = AcceptImmutableCanonical(normalized, admitted);
        return ReadBinaryInput(accepted.OperationId) == admitted
            ? accepted
            : throw new InvalidDataException("Native JSON admission differs from the published document.");
    }
}