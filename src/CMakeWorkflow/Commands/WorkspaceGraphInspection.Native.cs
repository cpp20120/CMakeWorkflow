using System.Globalization;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Reporting;
using Dispatch = Capnp.Generated.ExecutionBinding.DispatchBinding;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Sources;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Commands;

internal static partial class WorkspaceGraphInspection
{
    private static void ReadOperations(WorkspaceGraphScope scope, WorkspaceStorageDomain domain, ResourceGraphWriter writer, CancellationToken ct)
    {
        string deployment = scope.Deployment ?? throw new InvalidDataException("Execution domain has no adopted deployment.");
        if (!string.Equals(WorkflowLedgerPath.Resolve(deployment), domain.Location, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Execution ledger placement changed.");
        }
        using DurableAcceptanceStore store = new(deployment, readOnly: true);
        if (store.WorkspaceId != scope.LegacyId)
        {
            throw new InvalidDataException("Native ledger identity changed.");
        }
        bool opaque = false;
        foreach (OperationGraphEvidence evidence in store.GraphOperations(ct))
        {
            ResourceIdentity operation = new(domain.Id, ResourceKind.Operation, evidence.Operation.OperationId);
            GraphReferences.Inventory(writer, operation);
            string documents = WorkflowLedgerPath.Documents(deployment);
            AddDocument(evidence.Input, "admitted-input");
            AddDocument(evidence.Plan, "authorized-plan");
            AddDocument(evidence.Report, "terminal-report");
            if (evidence.Source is { } snapshot)
            {
                writer.AddReference(new(operation, Target(scope, WorkspaceStorageKind.Lore, ResourceKind.SourceSnapshot, snapshot,
                    "deployment Lore namespace", SourceStorePaths.ForWorkspace(deployment)), "execution-source", ReferenceSemantics.NonRetaining,
                    TargetExistence.Required, TargetRetention.Unretained));
            }
            if (evidence.Checkpoint is { } checkpoint)
            {
                ResourceIdentity bound = new(domain.Id, ResourceKind.Checkpoint, checkpoint);
                writer.AddResource(bound);
                writer.AddReference(GraphReferences.Retain(operation, bound, "dispatch-checkpoint-binding"));
            }
            if (evidence.HistoryDatabase is { } history)
            {
                foreach (CMakeWorkflow.Contracts.History.IndexedRunIdentity run in evidence.HistoryRuns)
                {
                    writer.AddReference(new(operation, Target(scope, WorkspaceStorageKind.History, ResourceKind.HistoryRun,
                        run.RunId, "indexed execution History", history), "execution-history-acknowledgement", ReferenceSemantics.NonRetaining,
                        TargetExistence.Required, TargetRetention.Unretained));
                }
            }
            opaque |= evidence.Input is null || (store.NativeFormatEpoch == 13 && evidence.Checkpoint is not null);

            void AddDocument(string? id, string family)
            {
                if (id is not null)
                {
                    writer.AddReference(new(operation, Target(scope, WorkspaceStorageKind.DocumentStore, ResourceKind.Document,
                        id, "execution Document Store", documents), family, ReferenceSemantics.StrongRetaining,
                        TargetExistence.Required, TargetRetention.Retained));
                }
            }
        }
        writer.CompleteKind(ResourceKind.Operation);
        writer.CompleteKind(ResourceKind.Checkpoint);
        if (opaque)
        {
            writer.ReportGap("ledger-inline-and-recovery", ReferenceCoverage.Partial,
                "Inline process/admission evidence and checkpoint/dispatch receipt ancestry require their native recovery reader.");
        }
    }

    private static async ValueTask ReadDocumentStoreAsync(WorkspaceGraphScope scope, StorageDomainId domain, string path,
        int version, ResourceGraphWriter writer, CancellationToken ct)
    {
        ArtifactStoreFiles files = new(path);
        string database = Path.Combine(path, ArtifactStoreFiles.DocumentCatalogName);
        WorkspaceStorageProbe.RequireQuiescentDatabase(database);
        using Catalog catalog = new(database, version, graphReadOnly: true);
        ReadBlobs(files, domain, writer, ct);
        foreach (DocumentDescriptor descriptor in catalog.GraphDocuments(ct))
        {
            ResourceIdentity document = new(domain, ResourceKind.Document, descriptor.Id.Value);
            writer.AddResource(document);
            string payload = WorkspaceStorageProbe.Canonical(files.Blob(descriptor.Blob.Value));
            if (File.Exists(payload) && new FileInfo(payload).Length != descriptor.StoredLength)
            {
                writer.ReportGap("document-content", ReferenceCoverage.Partial, "Descriptor length differs from its stored bytes.");
            }
            writer.AddReference(GraphReferences.Retain(document, new ResourceIdentity(domain, ResourceKind.Blob, descriptor.Blob.Value),
                "document-stored-bytes"));
            bool typed = descriptor.Codec is DocumentCodec.WorkspaceEvidenceCapnp or DocumentCodec.PipelineManifestCapnp or
                DocumentCodec.ProductionWorkflowCapnp or DocumentCodec.ExecutionPlanCapnp or DocumentCodec.ExecutionReportCapnp or
                DocumentCodec.FuzzResultCapnp or DocumentCodec.FuzzCorpusCapnp or
                DocumentCodec.MutationResultCapnp or DocumentCodec.QueueMutationResultCapnp or DocumentCodec.WeakMemoryResultCapnp;
            if (typed && File.Exists(payload))
            {
                await ReadDocumentBindingsAsync(scope, document, descriptor, path, payload, writer, ct);
            }
            if (descriptor.Codec is DocumentCodec.WorkflowJson or DocumentCodec.WorkflowCapnp)
            {
                writer.ReportGap("historical-workflow-document", ReferenceCoverage.Partial,
                    "Historical workflow document identities are retained. Historical workflow context bindings are opaque here.");
            }
        }
        writer.CompleteKind(ResourceKind.Document);

        foreach ((int role, string name, DocumentId id) in catalog.GraphRetention(ct))
        {
            ResourceIdentity reference = new(domain, ResourceKind.DocumentRetention,
                role.ToString(CultureInfo.InvariantCulture) + "/" + name);
            writer.AddResource(reference);
            if (domain != scope.EvidenceDomain)
            {
                writer.AddReference(GraphReferences.Observe(GraphReferences.DomainRoot(domain), reference, "document-root", TargetExistence.Required));
            }
            writer.AddReference(GraphReferences.Retain(reference, new ResourceIdentity(domain, ResourceKind.Document, id.Value),
                role == 1 ? "named-document-reference" : "document-pin"));
        }
        writer.CompleteKind(ResourceKind.DocumentRetention);
        foreach ((DocumentId legacy, DocumentId binary) in catalog.GraphEquivalence(ct))
        {
            writer.AddReference(GraphReferences.Observe(new(domain, ResourceKind.Document, legacy.Value),
                new(domain, ResourceKind.Document, binary.Value), "migration-equivalence"));
        }

        if (version is >= 6 and <= 12)
        {
            writer.ReportGap("campaign-trial-authority", ReferenceCoverage.Partial,
                "Document retention is enumerated. Trial journals and run-local corpus indices have their own authority.");
        }
    }

    private static async Task ReadDocumentBindingsAsync(WorkspaceGraphScope scope, ResourceIdentity document,
        DocumentDescriptor descriptor, string storePath, string payload, ResourceGraphWriter writer, CancellationToken ct)
    {
        await using FileStream stream = new(payload, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != descriptor.StoredLength || stream.Length > DocumentStore.MaximumStoredDocumentBytes)
        {
            throw new InvalidDataException("Invalid graph document length.");
        }
        writer.ConsumeBytes(stream.Length);
        byte[] frame = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(frame, ct);
        _ = WorkflowDocuments.Verify(frame, descriptor, VerificationMode.Full);
        if (descriptor.Codec is DocumentCodec.WorkspaceEvidenceCapnp or DocumentCodec.PipelineManifestCapnp)
        {
            return;
        }
        if (descriptor.Codec == DocumentCodec.ProductionWorkflowCapnp)
        {
            WorkflowDocument manifest = WorkflowDocuments.ReadBinary(frame, descriptor.Codec);
            foreach (string lockId in manifest.Contexts.Values.Select(static value => value.Toolchain?.EnvironmentLockSha256)
                .OfType<string>().Distinct(StringComparer.Ordinal))
            {
                writer.AddReference(new(document, Target(scope, WorkspaceStorageKind.ManagedTooling, ResourceKind.EnvironmentLock,
                    lockId, "managed environment lock store"), "workflow-environment-lock", ReferenceSemantics.NonRetaining,
                    TargetExistence.Required, TargetRetention.Unretained));
            }
            return;
        }

        if (descriptor.Codec == DocumentCodec.ExecutionPlanCapnp)
        {
            ReadPlanBindings(scope, document, frame, writer);
            return;
        }

        if (descriptor.Codec != DocumentCodec.ExecutionReportCapnp)
        {
            ReadCampaignBindings(scope, document, descriptor, storePath, frame, writer);
            return;
        }

        NativeExecutionReport report = NativeExecutionReportCodec.Decode(frame);
        writer.AddReference(GraphReferences.Observe(document, new(document.Domain, ResourceKind.Document, report.WorkflowDocumentId),
            "report-admitted-input", TargetExistence.Required));
        writer.AddReference(GraphReferences.Observe(document, new(document.Domain, ResourceKind.Document, report.PlanDocumentId),
            "report-authorized-plan", TargetExistence.Required));
        ResourceTarget operation = scope.LegacyId == report.WorkspaceId
            ? Target(scope, WorkspaceStorageKind.ExecutionLedger, ResourceKind.Operation, report.OperationId, "origin execution ledger")
            : new(null, ResourceKind.Operation, report.OperationId, "another execution workspace");
        writer.AddReference(new(document, operation, "report-origin-operation", ReferenceSemantics.NonRetaining,
            TargetExistence.Optional, TargetRetention.Unretained));
    }

    private static void ReadPlanBindings(WorkspaceGraphScope scope, ResourceIdentity document, ReadOnlySpan<byte> frame,
        ResourceGraphWriter writer)
    {
        Dispatch.Reader plan = Dispatch.ReadRoot(FrameCodec.Read(frame, WorkflowDocuments.ViewPolicy));
        writer.AddReference(GraphReferences.Observe(document, new(document.Domain, ResourceKind.Document, plan.DecodeDocumentId()!),
            "plan-admitted-input", TargetExistence.Required));
        if (plan.DecodeSourceSnapshotId() is { Length: > 0 } source)
        {
            string? path = plan.DecodeWorkspaceId() == scope.LegacyId && scope.Deployment is { } deployment
                ? SourceStorePaths.ForWorkspace(deployment) : null;
            ResourceTarget target = path is null ? new(null, ResourceKind.SourceSnapshot, source, "plan source deployment") :
                Target(scope, WorkspaceStorageKind.Lore, ResourceKind.SourceSnapshot, source, "plan Lore namespace", path);
            writer.AddReference(new(document, target, "plan-source", ReferenceSemantics.NonRetaining,
                TargetExistence.Required, TargetRetention.Unretained));
        }
        foreach (Capnp.Generated.ExecutionBinding.NodeBinding.Reader node in plan.Nodes)
        {
            Add(node.DecodeEnvironmentLockIdentity() ?? node.DecodeManagedEnvironmentSha256(), ResourceKind.EnvironmentLock,
                "dispatch-environment-lock", TargetExistence.Required);
            Add(node.DecodeDependencyReceiptIdentity(), ResourceKind.ProvisioningReceipt, "dispatch-dependency-receipt", TargetExistence.Required);
        }

        void Add(string? digest, ResourceKind kind, string family, TargetExistence existence)
        {
            if (digest is { Length: > 0 })
            {
                writer.AddReference(new(document, Target(scope, WorkspaceStorageKind.ManagedTooling, kind, digest, "dispatch tooling authority"),
                    family, ReferenceSemantics.NonRetaining, existence, TargetRetention.Unretained));
            }
        }
    }

    private static void ReadCampaignBindings(WorkspaceGraphScope scope, ResourceIdentity document, DocumentDescriptor descriptor,
        string storePath, ReadOnlySpan<byte> frame, ResourceGraphWriter writer)
    {
        (string Trial, string Definition)? result = descriptor.Codec == DocumentCodec.MutationResultCapnp
            ? Mutation(MutationResultEvidence.Decode(frame)) : descriptor.Codec == DocumentCodec.QueueMutationResultCapnp
            ? Queue(QueueMutationResultEvidence.Decode(frame)) : descriptor.Codec == DocumentCodec.WeakMemoryResultCapnp
            ? Weak(WeakMemoryResultEvidence.Decode(frame)) : null;
        if (result is { } binding)
        {
            ResourceIdentity trial = new(document.Domain, ResourceKind.CampaignResult, binding.Trial);
            writer.AddResource(trial);
            writer.AddReference(GraphReferences.Retain(trial, document, "campaign-trial-evidence"));
            writer.AddReference(GraphReferences.Observe(document, trial, "campaign-trial-identity", TargetExistence.Required));
            writer.AddReference(GraphReferences.Observe(document, new(document.Domain, ResourceKind.Document, binding.Definition),
                "campaign-admitted-definition", TargetExistence.Required));
            return;
        }
        string corpusPath = Path.Combine(Path.GetDirectoryName(storePath)!, "corpus.cas");
        if (descriptor.Codec == DocumentCodec.FuzzCorpusCapnp)
        {
            ResourceTarget target = Target(scope, WorkspaceStorageKind.IndexedCas, ResourceKind.CampaignCorpus,
                descriptor.Blob.Value, "run-local corpus CAS", corpusPath);
            writer.AddReference(new(document, target, "fuzz-corpus-inventory", ReferenceSemantics.NonRetaining,
                TargetExistence.Required, TargetRetention.Unretained));
            if (target.Domain is null)
            {
                foreach (string digest in FuzzCorpusInventory.Decode(frame, descriptor.Blob.Value).Values.Distinct(StringComparer.Ordinal))
                {
                    writer.AddReference(new(document, new(null, ResourceKind.Blob, digest, "run-local corpus payload"),
                        "corpus-input-payload", ReferenceSemantics.ExternalUnresolved, TargetExistence.Required, TargetRetention.Unknown));
                }
            }
        }
        else if (descriptor.Codec == DocumentCodec.FuzzResultCapnp)
        {
            Capnp.Generated.FuzzResult.Result.Reader report = Capnp.Generated.FuzzResult.Result.ReadRoot(
                FrameCodec.Read(frame, WorkflowDocuments.ViewPolicy));
            if (report.DecodeFinalCorpusSha256() is { Length: > 0 } digest)
            {
                writer.AddReference(new(document, new(null, ResourceKind.CampaignCorpus, digest, "legacy corpus inventory projection SHA-256"),
                    "fuzz-result-corpus-projection", ReferenceSemantics.NonRetaining, TargetExistence.Optional, TargetRetention.Unretained));
            }
        }

        static (string, string) Mutation(MutationResultEvidence item) => (item.TrialJournal, item.DefinitionDocumentId);
        static (string, string) Queue(QueueMutationResultEvidence item) => (item.TrialJournal, item.DefinitionDocumentId);
        static (string, string) Weak(WeakMemoryResultEvidence item) => (item.TrialJournal, item.DefinitionDocumentId);
    }

    private static void ReadBlobs(ArtifactStoreFiles files, StorageDomainId domain, ResourceGraphWriter writer, CancellationToken ct)
    {
        foreach (string blob in Directory.EnumerateFiles(WorkspaceStorageProbe.Canonical(files.Blobs)))
        {
            ct.ThrowIfCancellationRequested();
            string digest = Path.GetFileName(blob);
            if (ArtifactStoreFiles.IsCanonicalHex(digest, 64))
            {
                _ = WorkspaceStorageProbe.Canonical(blob);
                writer.AddResource(new(domain, ResourceKind.Blob, digest));
            }
            else
            {
                writer.ReportGap("blob-namespace", ReferenceCoverage.Partial, "Unrecognized physical blob entry.");
            }
        }
        writer.CompleteKind(ResourceKind.Blob);
    }

    private static async ValueTask ReadIndexedCasAsync(WorkspaceGraphScope scope, WorkspaceStorageDomain domain, ResourceGraphWriter writer,
        bool enumerateBlobs, CancellationToken ct)
    {
        ArtifactStoreFiles files = new(domain.Location);
        WorkspaceStorageProbe.RequireQuiescentDatabase(Path.Combine(files.Actions, "index.sqlite"));
        using CasReferenceIndex index = new(files, graphReadOnly: true);
        if (enumerateBlobs)
        {
            ReadBlobs(files, domain.Id, writer, ct);
        }
        if (domain.Capabilities.HasFlag(WorkspaceStorageCapabilities.Corpus))
        {
            CasReferenceIndex.CorpusRoot corpus = index.ReadCorpusRoot() ?? throw new InvalidDataException("Corpus retention root is missing.");
            ResourceIdentity inventory = new(domain.Id, ResourceKind.CampaignCorpus, corpus.Inventory);
            GraphReferences.Inventory(writer, inventory);
            foreach ((string digest, long size) in corpus.Payloads)
            {
                CheckSize(files, digest, size, writer);
                writer.AddReference(GraphReferences.Retain(inventory, new ResourceIdentity(domain.Id, ResourceKind.Blob, digest),
                    "indexed-corpus-payload"));
            }
            writer.CompleteKind(ResourceKind.CampaignCorpus);
            return;
        }

        foreach (CasActionResult action in index.GraphActions(ct))
        {
            ResourceIdentity key = new(domain.Id, ResourceKind.ActionKey, action.ActionDigest);
            GraphReferences.Inventory(writer, key);
            CheckSize(files, action.Digest, action.Size, writer);
            writer.AddReference(GraphReferences.Retain(key, new ResourceIdentity(domain.Id, ResourceKind.Blob, action.Digest), "action-output"));
        }
        writer.CompleteKind(ResourceKind.ActionKey);

        foreach (CasReferenceIndex.ReceiptReference reference in index.Receipts(ct))
        {
            ResourceIdentity manifest = new(domain.Id, ResourceKind.ArtifactManifest, reference.Blob);
            GraphReferences.Inventory(writer, manifest);
            writer.AddReference(GraphReferences.Retain(manifest, new ResourceIdentity(domain.Id, ResourceKind.Blob, reference.Blob),
                "artifact-manifest-bytes"));
            if (!File.Exists(files.Blob(reference.Blob)))
            {
                continue;
            }

            writer.ConsumeBytes(reference.Size);
            CasOperation operation = await BinaryArtifactManifest.ReadAsync(files, reference, ct);
            ResourceTarget origin = scope.LegacyId == operation.WorkspaceId
                ? Target(scope, WorkspaceStorageKind.ExecutionLedger, ResourceKind.Operation, operation.OperationId, "origin execution ledger")
                : new(null, ResourceKind.Operation, operation.OperationId, "another execution workspace");
            writer.AddReference(new(manifest, origin, "artifact-origin-operation", ReferenceSemantics.NonRetaining,
                TargetExistence.Optional, TargetRetention.Unretained));
            foreach (CasArtifact artifact in operation.Artifacts)
            {
                ResourceIdentity blob = new(domain.Id, ResourceKind.Blob, artifact.Digest);
                CheckSize(files, artifact.Digest, artifact.Size, writer);
                writer.AddReference(reference.Pinned ? GraphReferences.Retain(manifest, blob, "artifact-payload") :
                    GraphReferences.Observe(manifest, blob, "artifact-payload"));
            }
        }
        writer.CompleteKind(ResourceKind.ArtifactManifest);
        if (Directory.Exists(files.Operations) && Directory.EnumerateFiles(files.Operations, "*.json").Any())
        {
            writer.ReportGap("legacy-cas-receipt", ReferenceCoverage.Unsupported, "Indexed store contains historical JSON operation receipts.");
        }
    }

    private static void CheckSize(ArtifactStoreFiles files, string digest, long expected, ResourceGraphWriter writer)
    {
        string path = WorkspaceStorageProbe.Canonical(files.Blob(digest));
        if (File.Exists(path) && new FileInfo(path).Length != expected)
        {
            writer.ReportGap("blob-length", ReferenceCoverage.Partial, "Blob length differs from its authority's descriptor: " + digest);
        }
    }
}
