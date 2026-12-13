using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Host.Workflows;

internal static class NativeWorkflowPreparation
{
    private static string Root(string workspace) => Path.Combine(workspace, ".cmakeworkflow", "prepared-workflows");

    internal static bool Contains(string workspace, string path)
    {
        string relative = Path.GetRelativePath(Root(workspace), path);
        return relative != ".." && !Path.IsPathRooted(relative) &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static DurableAcceptanceStore OpenLedger(WorkspaceReadPaths paths)
    {
        string workspace = paths.WorkspaceDirectory;
        string database = WorkflowLedgerPath.Resolve(workspace);
        if (!File.Exists(database))
        {
            BinaryWorkflowAdmission.InitializeWorkspace(workspace);
            database = WorkflowLedgerPath.Resolve(workspace);
        }

        if (!WorkflowLedgerPath.IsBinary(workspace, database) || !File.Exists(paths.Database(database)))
        {
            throw new InvalidOperationException("binary_workspace_not_initialized");
        }

        DurableAcceptanceStore ledger = new(workspace, readOnly: true);
        if (ledger.UsesNativeWorkflowCheckpoints)
        {
            return ledger;
        }

        ledger.Dispose();
        throw new InvalidOperationException("native_preparation_requires_native_checkpoints");
    }

    internal static async Task<(string Manifest, string Sha256)> PublishAsync(WorkspaceReadPaths paths,
        DurableAcceptanceStore ledger, string request, string results, WorkflowDocument workflow,
        ReplayPreparation? replay, CancellationToken ct)
    {
        string workspace = paths.WorkspaceDirectory;
        if (WorkflowLedgerPath.InBinaryMetadata(workspace, results) || Contains(workspace, results))
        {
            throw new ArgumentException("Preparation results cannot use execution metadata.", nameof(results));
        }

        string kind = replay is null ? "target" : "profile-replay";
        string manifest = Path.Combine(Root(workspace), kind, request + ".capnp");
        if (!WorkflowPlanner.PathComparer.Equals(paths.Require(manifest), manifest))
        {
            throw new InvalidDataException("Native preparation namespace is redirected.");
        }

        byte[] frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(workflow,
            new(ledger.WorkspaceId, request, results, replay))));
        string reference = Reference(kind, request);
        DocumentStore documents = await ledger.OpenExecutionDocumentsAsync(ct);
        if (await documents.ResolveReferenceAsync(reference, ct) is { } existing)
        {
            using DocumentSession prior = await documents.OpenAsync(existing.Id, ct: ct);
            return prior.InspectStoredBytes(bytes => bytes.SequenceEqual(frame))
                ? (manifest, prior.Descriptor.Blob.Value.ToUpperInvariant())
                : throw new InvalidOperationException("preparation_request_conflict");
        }

        await RecoveryFaults.HitAsync("before-preparation-publication", null, ct);
        DocumentDescriptor descriptor = await documents.ImportPreparedWorkflowAsync(frame, reference, ct);
        await RecoveryFaults.HitAsync("after-preparation-publication", null, ct);
        return (manifest, descriptor.Blob.Value.ToUpperInvariant());
    }

    internal static async Task<DocumentSession> OpenAsync(WorkspaceReadPaths paths, DurableAcceptanceStore ledger,
        string manifest, string results, BlobId expected, CancellationToken ct)
    {
        string relative = Path.GetRelativePath(Root(paths.WorkspaceDirectory), manifest);
        string[] components = relative.Split(Path.DirectorySeparatorChar);
        if (components is not [("target" or "profile-replay"), { Length: 38 } leaf] ||
            !leaf.EndsWith(".capnp", StringComparison.Ordinal) || !leaf[..32].All(char.IsAsciiHexDigitLower))
        {
            throw new InvalidDataException("Invalid native preparation identifier.");
        }

        string request = leaf[..32];
        string kind = components[0];
        if (!ledger.UsesNativeWorkflowCheckpoints)
        {
            throw new InvalidOperationException("native_preparation_requires_native_checkpoints");
        }

        DocumentStore documents =
            DocumentStore.OpenExistingReportStore(WorkflowLedgerPath.Documents(paths.WorkspaceDirectory));
        DocumentDescriptor descriptor = await documents.ResolveReferenceAsync(Reference(kind, request), ct)
                                        ?? throw new InvalidDataException("Missing native preparation reference.");
        if (descriptor.Blob != expected || descriptor.Codec != DocumentCodec.ProductionWorkflowCapnp)
        {
            throw new InvalidDataException("Native preparation digest differs from admission.");
        }

        DocumentSession session = await documents.OpenAsync(descriptor.Id, ct: ct);
        try
        {
            WorkflowPreparation? binding = session.InspectWire(ProductionWorkflowCodec.ReadPreparation);
            if (binding is null || binding.WorkspaceId != ledger.WorkspaceId || binding.RequestId != request ||
                !WorkflowPlanner.PathComparer.Equals(binding.ResultsDirectory, results) ||
                (binding.Replay is null) != (kind == "target"))
            {
                throw new InvalidDataException("Native preparation binding differs from admission.");
            }

            if (binding.Replay is { } replay)
            {
                await VerifyReplaySourceAsync(documents, replay.BaselineReport, ct);
                await VerifyReplaySourceAsync(documents, replay.CandidateReport, ct);
            }

            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static async Task VerifyReplaySourceAsync(DocumentStore documents, string id, CancellationToken ct)
    {
        using DocumentSession source = await documents.OpenAsync(new(id), ct: ct);
        if (source.Descriptor.Codec != DocumentCodec.ExecutionReportCapnp)
        {
            throw new InvalidDataException("Invalid native replay source document.");
        }
    }

    private static string Reference(string kind, string request) => $"workflow-preparation/{kind}/{request}";
}