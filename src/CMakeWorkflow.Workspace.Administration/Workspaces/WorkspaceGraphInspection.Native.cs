using CMakeWorkflow.Execution.Persistence;
using System.Globalization;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Reporting;
using Dispatch = Capnp.Generated.ExecutionBinding.DispatchBinding;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Sources;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Developer.Workspaces;

internal static partial class WorkspaceGraphInspection
{
    private static void ReadOperations(WorkspaceGraphScope scope, WorkspaceStorageDomain domain,
        ResourceGraphWriter writer, CancellationToken ct)
    {
        string deployment = scope.Deployment ??
                            throw new InvalidDataException("Execution domain has no adopted deployment.");
        if (!string.Equals(WorkflowLedgerPath.Resolve(deployment), domain.Location, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Execution ledger placement changed.");
        }

        using DurableAcceptanceStore store = new(deployment, readOnly: true);
        if (store.WorkspaceId != scope.LegacyId)
        {
            throw new InvalidDataException("Native ledger identity changed.");
        }

        foreach (string family in new[]
                 {
                     "admitted-input", "authorized-plan", "terminal-report", "execution-source",
                     "dispatch-checkpoint-binding", "current-checkpoint", "dispatch-receipt",
                     "receipt-recovery-checkpoint",
                     "execution-history-acknowledgement", "process-terminal-evidence"
                 })
        {
            writer.DescribeReferenceFamily(family);
        }

        foreach (OperationGraphEvidence evidence in store.GraphOperations(writer.ConsumeBytes, ct))
        {
            ResourceIdentity operation = new(domain.Id, ResourceKind.Operation, evidence.Operation.OperationId);
            GraphReferences.Inventory(writer, operation);
            string documents = WorkflowLedgerPath.Documents(deployment);
            if (evidence.Input is { } input)
            {
                ResourceTarget admitted = AddDocument(input, "admitted-input");
                DeclareAdmission(admitted);
            }
            else if (evidence.InlineInput is { } digest)
            {
                ResourceIdentity admission = new(domain.Id, ResourceKind.AdmissionSnapshot, digest);
                writer.AddResource(admission);
                writer.AddReference(GraphReferences.Retain(operation, admission, "admitted-input"));
                DeclareAdmission(ResourceTarget.From(admission));
            }

            if (evidence.Plan is { } plan)
            {
                _ = AddDocument(plan, "authorized-plan");
            }

            if (evidence.Report is { } report)
            {
                _ = AddDocument(report, "terminal-report");
            }

            if (evidence.ProcessReport is { } reportDigest)
            {
                ResourceIdentity terminal = new(domain.Id, ResourceKind.ProcessReport, reportDigest);
                writer.AddResource(terminal);
                writer.AddReference(GraphReferences.Retain(operation, terminal, "process-terminal-evidence"));
                GraphReferences.Root(writer, operation, RetentionRootKind.RecoveryEvidence,
                    RetentionProtection.Authoritative,
                    "Durable native process terminal evidence", evidence.Operation.State, scope.Workspace.Id,
                    ResourceTarget.From(terminal));
            }

            if (evidence.Source is { } snapshot)
            {
                writer.AddReference(new(operation, Target(scope, WorkspaceStorageKind.Lore, ResourceKind.SourceSnapshot,
                        snapshot,
                        "deployment Lore namespace", SourceStorePaths.ForWorkspace(deployment)), "execution-source",
                    ReferenceSemantics.NonRetaining,
                    TargetExistence.Required, TargetRetention.Unretained));
            }

            AddCheckpoint(operation, evidence.DispatchCheckpoint, "dispatch-checkpoint-binding");
            AddCheckpoint(operation, evidence.CurrentCheckpoint, "current-checkpoint");
            foreach (DispatchGraphEvidence receipt in store.GraphDispatchReceipts(evidence.Operation.OperationId,
                         writer.ConsumeBytes, ct))
            {
                ResourceIdentity retained = new(domain.Id, ResourceKind.DispatchReceipt, receipt.Digest);
                writer.AddResource(retained);
                writer.AddReference(GraphReferences.Retain(operation, retained, "dispatch-receipt"));
                GraphReferences.Root(writer, operation, RetentionRootKind.RecoveryEvidence,
                    RetentionProtection.Recovery,
                    receipt.Current ? "Current durable dispatch receipt" : "Historical durable dispatch receipt",
                    evidence.Operation.State, scope.Workspace.Id, ResourceTarget.From(retained));
                AddCheckpoint(retained, receipt.RecoveryCheckpoint, "receipt-recovery-checkpoint");
            }

            bool active =
                evidence.Operation.State is "accepted_not_dispatched" or "dispatch_authorized" or "cancel_requested";
            if (active)
            {
                GraphReferences.Root(writer, operation, RetentionRootKind.ActiveExecution,
                    RetentionProtection.ActiveUsage,
                    "Nonterminal operation admission and dispatch", evidence.Operation.State, scope.Workspace.Id);
                if (evidence.Operation.State != "accepted_not_dispatched")
                {
                    GraphReferences.Root(writer, operation, RetentionRootKind.RecoveryEvidence,
                        RetentionProtection.Recovery,
                        "Dispatch may require recovery before a terminal result exists", evidence.Operation.State,
                        scope.Workspace.Id);
                }

                if (evidence.Operation.State == "dispatch_authorized" && evidence.DispatchCheckpoint is null &&
                    evidence.CurrentCheckpoint is null)
                {
                    GraphReferences.Root(writer, operation, RetentionRootKind.UnresolvedObligation,
                        RetentionProtection.Unresolved,
                        "Authorized execution has no enumerable checkpoint", evidence.Operation.State,
                        scope.Workspace.Id);
                }
            }

            if (evidence.History.DatabasePath is { } history)
            {
                if (evidence.History.State is HistoryIndexState.Pending or HistoryIndexState.Indexing
                    or HistoryIndexState.Failed)
                {
                    GraphReferences.Root(writer, operation, RetentionRootKind.RecoveryEvidence,
                        RetentionProtection.Recovery,
                        "History indexing acknowledgement can still require execution evidence",
                        evidence.History.State.ToString(), scope.Workspace.Id);
                }

                foreach (IndexedRunIdentity run in evidence.HistoryRuns)
                {
                    writer.AddReference(new(operation, Target(scope, WorkspaceStorageKind.History,
                            ResourceKind.HistoryRun,
                            run.RunId, "indexed execution History", history), "execution-history-acknowledgement",
                        ReferenceSemantics.NonRetaining,
                        TargetExistence.Required, TargetRetention.Unretained));
                }
            }

            if (evidence.InlineInput is not null && evidence.Operation.Kind != "process")
            {
                writer.ReportGap("ledger-inline-bindings", ReferenceCoverage.Partial,
                    "Historical inline admission is verified. Embedded tooling and historical artifact bindings are opaque.");
            }

            if (active && evidence.Operation.Kind == "process")
            {
                writer.ReportGap("process-attempts", ReferenceCoverage.Partial,
                    "Native process checkpoints are protected. Per-attempt lifecycle ancestry is not fully projected.");
            }

            void DeclareAdmission(ResourceTarget target) => GraphReferences.Root(writer, operation,
                RetentionRootKind.OperationAdmission,
                RetentionProtection.Authoritative, "Immutable accepted operation input", evidence.Operation.State,
                scope.Workspace.Id, target);

            ResourceTarget AddDocument(string documentId, string family)
            {
                ResourceTarget target = Target(scope, WorkspaceStorageKind.DocumentStore, ResourceKind.Document,
                    documentId, "execution Document Store", documents);
                writer.AddReference(new(operation, target, family, ReferenceSemantics.StrongRetaining,
                    TargetExistence.Required, TargetRetention.Retained));
                return target;
            }

            void AddCheckpoint(ResourceIdentity source, string? checkpoint, string family)
            {
                if (checkpoint is not null)
                {
                    ResourceIdentity bound = new(domain.Id, ResourceKind.Checkpoint, checkpoint);
                    writer.AddResource(bound);
                    writer.AddReference(GraphReferences.Retain(source, bound, family));
                }
            }
        }

        writer.CompleteKind(ResourceKind.Operation);
        writer.CompleteKind(ResourceKind.AdmissionSnapshot);
        writer.CompleteKind(ResourceKind.Checkpoint);
        writer.CompleteKind(ResourceKind.DispatchReceipt);
        writer.CompleteKind(ResourceKind.ProcessReport);
        writer.CompleteReferences();
        writer.CompleteRoots();
    }

    private static async ValueTask ReadDocumentStoreAsync(WorkspaceGraphScope scope, StorageDomainId domain,
        string path,
        int version, ResourceGraphWriter writer, CancellationToken ct)
    {
        ArtifactStoreFiles files = new(path);
        string database = Path.Combine(path, ArtifactStoreFiles.DocumentCatalogName);
        WorkspaceStorageProbe.RequireQuiescentDatabase(database);
        using Catalog catalog = new(database, version, graphReadOnly: true);
        await ReadBlobsAsync(files, domain, writer, ct);
        foreach (string family in new[]
                     { "document-stored-bytes", "named-document-reference", "document-pin", "migration-equivalence" })
        {
            writer.DescribeReferenceFamily(family);
        }

        foreach (DocumentDescriptor descriptor in catalog.GraphDocuments(ct))
        {
            ResourceIdentity document = new(domain, ResourceKind.Document, descriptor.Id.Value);
            writer.AddResource(document);
            if (writer.HasRetentionAuthority && DocumentRetentionFamily(descriptor.Codec) is { } family &&
                family != RetentionFamily.TerminalResult)
            {
                writer.AddRetentionFact(new(document, family));
            }

            string payload = WorkspaceStorageProbe.Canonical(files.Blob(descriptor.Blob.Value));
            if (File.Exists(payload) && new FileInfo(payload).Length != descriptor.StoredLength)
            {
                writer.ReportGap("document-content", ReferenceCoverage.Corrupt,
                    "Descriptor length differs from its stored bytes.");
            }

            writer.AddReference(GraphReferences.Retain(document,
                new ResourceIdentity(domain, ResourceKind.Blob, descriptor.Blob.Value),
                "document-stored-bytes"));
            bool typed = writer.IsInventory || descriptor.Codec is DocumentCodec.WorkspaceEvidenceCapnp
                or DocumentCodec.PipelineManifestCapnp or
                DocumentCodec.ProductionWorkflowCapnp or DocumentCodec.ExecutionPlanCapnp
                or DocumentCodec.ExecutionReportCapnp or
                DocumentCodec.FuzzResultCapnp or DocumentCodec.FuzzCorpusCapnp or
                DocumentCodec.MutationResultCapnp or DocumentCodec.QueueMutationResultCapnp
                or DocumentCodec.WeakMemoryResultCapnp;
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
                writer.AddReference(GraphReferences.Observe(GraphReferences.DomainRoot(domain), reference,
                    "document-root", TargetExistence.Required));
            }

            writer.AddReference(GraphReferences.Retain(reference,
                new ResourceIdentity(domain, ResourceKind.Document, id.Value),
                role == 1 ? "named-document-reference" : "document-pin"));
            GraphReferences.Root(writer, reference,
                role == 1 ? RetentionRootKind.DocumentReference : RetentionRootKind.DocumentPin,
                RetentionProtection.Authoritative,
                role == 1 ? "Existing named Document Store reference" : "Existing explicit Document Store pin",
                "retained");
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
                "Document retention is enumerated. Trial journals and unsealed publication prefixes have independent authority.");
            if (writer.IsInventory)
            {
                ResourceIdentity domainRoot = GraphReferences.DomainRoot(domain);
                GraphReferences.Root(writer, domainRoot, RetentionRootKind.UnresolvedObligation,
                    RetentionProtection.Unresolved,
                    "Incomplete campaign trials can still pin admission and recovery evidence", "unverified");
            }
        }

        writer.CompleteReferences();
        writer.CompleteRoots();
    }

    private static async Task ReadDocumentBindingsAsync(WorkspaceGraphScope scope, ResourceIdentity document,
        DocumentDescriptor descriptor, string storePath, string payload, ResourceGraphWriter writer,
        CancellationToken ct)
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
            foreach (string lockId in manifest.Contexts.Values
                         .Select(static value => value.Toolchain?.EnvironmentLockSha256)
                         .OfType<string>().Distinct(StringComparer.Ordinal))
            {
                writer.AddReference(new(document, Target(scope, WorkspaceStorageKind.ManagedTooling,
                        ResourceKind.EnvironmentLock,
                        lockId, "managed environment lock store"), "workflow-environment-lock",
                    ReferenceSemantics.NonRetaining,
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
            if (writer.IsInventory)
            {
                ReadHistoricalBindings(document, descriptor.Codec, frame, writer);
            }

            ReadCampaignBindings(scope, document, descriptor, storePath, frame, writer);
            return;
        }

        NativeExecutionReport report = NativeExecutionReportCodec.Decode(frame);
        if (writer.HasRetentionAuthority)
        {
            writer.AddRetentionFact(new(document, RetentionFamily.TerminalResult,
                report.Report.Status is "succeeded" or "failed" or "canceled" ? report.Report.FinishedAt : null));
        }

        writer.AddReference(GraphReferences.Observe(document,
            new(document.Domain, ResourceKind.Document, report.WorkflowDocumentId),
            "report-admitted-input", TargetExistence.Required));
        writer.AddReference(GraphReferences.Observe(document,
            new(document.Domain, ResourceKind.Document, report.PlanDocumentId),
            "report-authorized-plan", TargetExistence.Required));
        ResourceTarget operation = OperationTarget(scope, report.WorkspaceId, report.OperationId,
            "terminal report origin execution ledger");
        writer.AddReference(new(document, operation, "report-origin-operation", ReferenceSemantics.NonRetaining,
            TargetExistence.Optional, TargetRetention.Unretained));
    }

    private static RetentionFamily? DocumentRetentionFamily(DocumentCodec codec) => codec switch
    {
        DocumentCodec.WorkflowJson or DocumentCodec.WorkflowCapnp or DocumentCodec.ProductionWorkflowCapnp
            or DocumentCodec.ExecutionPlanCapnp =>
            RetentionFamily.OperationEvidence,
        DocumentCodec.ExecutionReportCapnp => RetentionFamily.TerminalResult,
        DocumentCodec.PipelineManifestCapnp => RetentionFamily.Pipeline,
        DocumentCodec.FuzzDefinitionCapnp or DocumentCodec.FuzzResultCapnp or DocumentCodec.FuzzCorpusCapnp or
            DocumentCodec.MutationDefinitionCapnp or DocumentCodec.MutationResultCapnp
            or DocumentCodec.QueueMutationDefinitionCapnp or
            DocumentCodec.QueueMutationResultCapnp or DocumentCodec.WeakMemoryDefinitionCapnp
            or DocumentCodec.WeakMemoryResultCapnp => RetentionFamily.Campaign,
        DocumentCodec.HistoricalScheduleCapnp or DocumentCodec.HistoricalNumericalCapnp
            or DocumentCodec.HistoricalSealCapnp or
            DocumentCodec.HistoricalAdmissionCapnp or DocumentCodec.HistoricalResultCapnp
            or DocumentCodec.HistoricalCompletionCapnp or
            DocumentCodec.HistoricalSeriesAdmissionCapnp or DocumentCodec.HistoricalSeriesCompletionCapnp
            or DocumentCodec.HistoricalMigrationCapnp =>
            RetentionFamily.HistoricalMeasurement,
        DocumentCodec.None or DocumentCodec.WorkspaceEvidenceCapnp => null,
        _ => null
    };

    private static void ReadPlanBindings(WorkspaceGraphScope scope, ResourceIdentity document, ReadOnlySpan<byte> frame,
        ResourceGraphWriter writer)
    {
        Dispatch.Reader plan = Dispatch.ReadRoot(FrameCodec.Read(frame, WorkflowDocuments.ViewPolicy));
        writer.AddReference(GraphReferences.Observe(document,
            new(document.Domain, ResourceKind.Document, plan.DecodeDocumentId()!),
            "plan-admitted-input", TargetExistence.Required));
        if (plan.DecodeSourceSnapshotId() is { Length: > 0 } source)
        {
            string? legacy = plan.DecodeWorkspaceId();
            string? deployment = scope.Peers.FirstOrDefault(peer => peer.LegacyId == legacy)?.Deployment;
            string? path = deployment is not null ? SourceStorePaths.ForWorkspace(deployment) : null;
            ResourceTarget target = path is null
                ? new(null, ResourceKind.SourceSnapshot, source, "plan source deployment")
                : Target(scope, WorkspaceStorageKind.Lore, ResourceKind.SourceSnapshot, source, "plan Lore namespace",
                    path);
            writer.AddReference(new(document, target, "plan-source", ReferenceSemantics.NonRetaining,
                TargetExistence.Required, TargetRetention.Unretained));
        }

        foreach (Capnp.Generated.ExecutionBinding.NodeBinding.Reader node in plan.Nodes)
        {
            Add(node.DecodeEnvironmentLockIdentity() ?? node.DecodeManagedEnvironmentSha256(),
                ResourceKind.EnvironmentLock,
                "dispatch-environment-lock", TargetExistence.Required);
            Add(node.DecodeDependencyReceiptIdentity(), ResourceKind.ProvisioningReceipt, "dispatch-dependency-receipt",
                TargetExistence.Required);
        }

        void Add(string? digest, ResourceKind kind, string family, TargetExistence existence)
        {
            if (digest is { Length: > 0 })
            {
                writer.AddReference(new(document,
                    Target(scope, WorkspaceStorageKind.ManagedTooling, kind, digest, "dispatch tooling authority"),
                    family, ReferenceSemantics.NonRetaining, existence, TargetRetention.Unretained));
            }
        }
    }

    private static void ReadHistoricalBindings(ResourceIdentity document, DocumentCodec codec, ReadOnlySpan<byte> frame,
        ResourceGraphWriter writer)
    {
        if (codec == DocumentCodec.HistoricalNumericalCapnp)
        {
            Add(HistoricalNumericalBatch.Decode(frame).ScheduleDocument, "measurement-schedule");
        }
        else if (codec == DocumentCodec.HistoricalSealCapnp)
        {
            HistoricalMeasurementSeal seal = HistoricalMeasurementSeal.Decode(frame);
            Add(seal.ScheduleDocument, "seal-schedule");
            foreach (HistoricalSealedBatch batch in seal.Batches)
            {
                Add(batch.Document, "sealed-measurement-batch");
            }
        }
        else if (codec == DocumentCodec.HistoricalAdmissionCapnp)
        {
            Add(HistoricalAdmissionEvidence.Decode(frame).Schedule.Document, "historical-admitted-schedule");
        }
        else if (codec == DocumentCodec.HistoricalResultCapnp)
        {
            HistoricalResultEvidence result = HistoricalResultEvidence.Decode(frame);
            Add(result.Admission.Document, "historical-result-admission");
            Add(result.Seal.Document, "historical-result-seal");
        }
        else if (codec == DocumentCodec.HistoricalCompletionCapnp)
        {
            HistoricalCompletionEvidence completion = HistoricalCompletionEvidence.Decode(frame);
            Add(completion.Admission.Document, "historical-completion-admission");
            Add(completion.Schedule.Document, "historical-completion-schedule");
            Add(completion.Seal.Document, "historical-completion-seal");
            Add(completion.Result.Document, "historical-completion-result");
        }
        else if (codec == DocumentCodec.HistoricalSeriesCompletionCapnp)
        {
            HistoricalSeriesCompletion series = HistoricalSeriesCompletion.Decode(frame);
            Add(series.Admission.Document, "historical-series-admission");
            foreach (HistoricalSeriesChild child in series.Children)
            {
                writer.AddReference(new(document,
                    new(null, ResourceKind.Document, child.Completion.Document, "run-local historical child evidence"),
                    "historical-series-child", ReferenceSemantics.NonRetaining, TargetExistence.Required,
                    TargetRetention.Unretained));
            }
        }
        else if (codec == DocumentCodec.HistoricalMigrationCapnp)
        {
            Add(HistoricalMigrationEvidence.Decode(frame).Admission.Document, "historical-migration-admission");
        }

        void Add(string id, string family) => writer.AddReference(GraphReferences.Observe(document,
            new(document.Domain, ResourceKind.Document, id), family, TargetExistence.Required));
    }

    private static void ReadCampaignBindings(WorkspaceGraphScope scope, ResourceIdentity document,
        DocumentDescriptor descriptor,
        string storePath, ReadOnlySpan<byte> frame, ResourceGraphWriter writer)
    {
        (string Trial, string Definition)? result = descriptor.Codec == DocumentCodec.MutationResultCapnp
            ? Mutation(MutationResultEvidence.Decode(frame))
            : descriptor.Codec == DocumentCodec.QueueMutationResultCapnp
                ? Queue(QueueMutationResultEvidence.Decode(frame))
                : descriptor.Codec == DocumentCodec.WeakMemoryResultCapnp
                    ? Weak(WeakMemoryResultEvidence.Decode(frame))
                    : null;
        if (result is { } binding)
        {
            ResourceIdentity trial = new(document.Domain, ResourceKind.CampaignResult, binding.Trial);
            writer.AddResource(trial);
            writer.AddReference(GraphReferences.Retain(trial, document, "campaign-trial-evidence"));
            writer.AddReference(GraphReferences.Observe(document, trial, "campaign-trial-identity",
                TargetExistence.Required));
            writer.AddReference(GraphReferences.Observe(document,
                new(document.Domain, ResourceKind.Document, binding.Definition),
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
                foreach (string digest in FuzzCorpusInventory.Decode(frame, descriptor.Blob.Value).Values
                             .Distinct(StringComparer.Ordinal))
                {
                    writer.AddReference(new(document, new(null, ResourceKind.Blob, digest, "run-local corpus payload"),
                        "corpus-input-payload", ReferenceSemantics.ExternalUnresolved, TargetExistence.Required,
                        TargetRetention.Unknown));
                }
            }
        }
        else if (descriptor.Codec == DocumentCodec.FuzzResultCapnp)
        {
            Capnp.Generated.FuzzResult.Result.Reader report = Capnp.Generated.FuzzResult.Result.ReadRoot(
                FrameCodec.Read(frame, WorkflowDocuments.ViewPolicy));
            if (report.DecodeFinalCorpusSha256() is { Length: > 0 } digest)
            {
                writer.AddReference(new(document,
                    new(null, ResourceKind.CampaignCorpus, digest, "legacy corpus inventory projection SHA-256"),
                    "fuzz-result-corpus-projection", ReferenceSemantics.NonRetaining, TargetExistence.Optional,
                    TargetRetention.Unretained));
            }
        }

        static (string, string) Mutation(MutationResultEvidence item) => (item.TrialJournal, item.DefinitionDocumentId);

        static (string, string) Queue(QueueMutationResultEvidence item) =>
            (item.TrialJournal, item.DefinitionDocumentId);

        static (string, string) Weak(WeakMemoryResultEvidence item) => (item.TrialJournal, item.DefinitionDocumentId);
    }

    private static async Task ReadBlobsAsync(ArtifactStoreFiles files, StorageDomainId domain,
        ResourceGraphWriter writer, CancellationToken ct)
    {
        foreach (string blob in Directory.EnumerateFiles(WorkspaceStorageProbe.Canonical(files.Blobs)))
        {
            ct.ThrowIfCancellationRequested();
            string digest = Path.GetFileName(blob);
            if (ArtifactStoreFiles.IsCanonicalHex(digest, 64))
            {
                _ = WorkspaceStorageProbe.Canonical(blob);
                if (writer.IsInventory)
                {
                    DeploymentStorageFile.RequireRegular(blob);
                    long size = new FileInfo(blob).Length;
                    writer.ConsumeBytes(size);
                    await ArtifactStoreFiles.VerifyAsync(blob, digest, size, ct);
                }

                writer.AddResource(new(domain, ResourceKind.Blob, digest));
            }
            else
            {
                writer.ReportGap("blob-namespace", ReferenceCoverage.Partial, "Unrecognized physical blob entry.");
            }
        }

        writer.CompleteKind(ResourceKind.Blob);
    }

    private static async ValueTask ReadIndexedCasAsync(WorkspaceGraphScope scope, WorkspaceStorageDomain domain,
        ResourceGraphWriter writer,
        bool enumerateBlobs, CancellationToken ct)
    {
        ArtifactStoreFiles files = new(domain.Location);
        WorkspaceStorageProbe.RequireQuiescentDatabase(Path.Combine(files.Actions, "index.sqlite"));
        using CasReferenceIndex index = new(files, graphReadOnly: true);
        if (enumerateBlobs)
        {
            await ReadBlobsAsync(files, domain.Id, writer, ct);
        }

        if (domain.Capabilities.HasFlag(WorkspaceStorageCapabilities.Corpus))
        {
            CasReferenceIndex.CorpusRoot corpus = index.ReadCorpusRoot() ??
                                                  throw new InvalidDataException("Corpus retention root is missing.");
            ResourceIdentity inventory = new(domain.Id, ResourceKind.CampaignCorpus, corpus.Inventory);
            GraphReferences.Inventory(writer, inventory);
            GraphReferences.Root(writer, inventory, RetentionRootKind.CorpusInventory,
                RetentionProtection.Authoritative,
                "Dedicated indexed corpus retains the immutable payload set", "retained");
            foreach ((string digest, long size) in corpus.Payloads)
            {
                CheckSize(files, digest, size, writer);
                writer.AddReference(GraphReferences.Retain(inventory,
                    new ResourceIdentity(domain.Id, ResourceKind.Blob, digest),
                    "indexed-corpus-payload"));
            }

            writer.CompleteKind(ResourceKind.CampaignCorpus);
            writer.DescribeReferenceFamily("indexed-corpus-payload");
            writer.CompleteReferences();
            writer.CompleteRoots();
            return;
        }

        foreach (string family in new[]
                     { "action-output", "artifact-manifest-bytes", "artifact-origin-operation", "artifact-payload" })
        {
            writer.DescribeReferenceFamily(family);
        }

        foreach (CasActionResult action in index.GraphActions(ct))
        {
            ResourceIdentity key = new(domain.Id, ResourceKind.ActionKey, action.ActionDigest);
            GraphReferences.Inventory(writer, key);
            GraphReferences.Root(writer, key, RetentionRootKind.ActionCache, RetentionProtection.Authoritative,
                "Live action index entry retains its output", "live");
            CheckSize(files, action.Digest, action.Size, writer);
            writer.AddReference(GraphReferences.Retain(key,
                new ResourceIdentity(domain.Id, ResourceKind.Blob, action.Digest), "action-output"));
        }

        writer.CompleteKind(ResourceKind.ActionKey);

        foreach (CasReferenceIndex.ReceiptReference reference in index.Receipts(ct))
        {
            ResourceIdentity manifest = new(domain.Id, ResourceKind.ArtifactManifest, reference.Blob);
            GraphReferences.Inventory(writer, manifest);
            GraphReferences.Root(writer, manifest,
                reference.Pinned ? RetentionRootKind.ArtifactPin : RetentionRootKind.ArtifactIndex,
                RetentionProtection.Authoritative,
                reference.Pinned
                    ? "Pinned manifest retains its artifact payloads"
                    : "Indexed manifest retains its receipt bytes",
                reference.Pinned ? "pinned" : "unpinned");
            writer.AddReference(GraphReferences.Retain(manifest,
                new ResourceIdentity(domain.Id, ResourceKind.Blob, reference.Blob),
                "artifact-manifest-bytes"));
            if (!File.Exists(files.Blob(reference.Blob)))
            {
                continue;
            }

            writer.ConsumeBytes(reference.Size);
            CasOperation operation = await BinaryArtifactManifest.ReadAsync(files, reference, ct);
            ResourceTarget origin = OperationTarget(scope, operation.WorkspaceId, operation.OperationId,
                "artifact origin execution ledger");
            writer.AddReference(new(manifest, origin, "artifact-origin-operation", ReferenceSemantics.NonRetaining,
                TargetExistence.Optional, TargetRetention.Unretained));
            foreach (CasArtifact artifact in operation.Artifacts)
            {
                ResourceIdentity blob = new(domain.Id, ResourceKind.Blob, artifact.Digest);
                CheckSize(files, artifact.Digest, artifact.Size, writer);
                writer.AddReference(reference.Pinned
                    ? GraphReferences.Retain(manifest, blob, "artifact-payload")
                    : GraphReferences.Observe(manifest, blob, "artifact-payload"));
                if (writer.HasRetentionAuthority && artifact.Role == "trace" &&
                    File.Exists(files.Blob(artifact.Digest)))
                {
                    writer.AddRetentionFact(new(blob, RetentionFamily.Profiling));
                }
            }
        }

        writer.CompleteKind(ResourceKind.ArtifactManifest);
        if (Directory.Exists(files.Operations) && Directory.EnumerateFiles(files.Operations, "*.json").Any())
        {
            writer.ReportGap("legacy-cas-receipt", ReferenceCoverage.Unsupported,
                "Indexed store contains historical JSON operation receipts.");
        }

        writer.CompleteReferences();
        writer.CompleteRoots();
    }

    private static void CheckSize(ArtifactStoreFiles files, string digest, long expected, ResourceGraphWriter writer)
    {
        string path = WorkspaceStorageProbe.Canonical(files.Blob(digest));
        if (File.Exists(path) && new FileInfo(path).Length != expected)
        {
            writer.ReportGap("blob-length", ReferenceCoverage.Corrupt,
                "Blob length differs from its authority's descriptor: " + digest);
        }
    }
}