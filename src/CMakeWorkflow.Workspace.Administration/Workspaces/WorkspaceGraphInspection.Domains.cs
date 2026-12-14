using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.History.Models;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Pipelines.Persistence;
using CMakeWorkflow.Sources;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;
using CMakeWorkflow.Tooling.Tools;
using ExperimentPlan = CMakeWorkflow.Client.Experiments.ExperimentPlan;

namespace CMakeWorkflow.Developer.Workspaces;

internal static partial class WorkspaceGraphInspection
{
    private static async ValueTask ReadLoreAsync(WorkspaceStorageDomain domain, ResourceGraphWriter writer,
        CancellationToken ct)
    {
        LoreSnapshotStore store = new(domain.Location);
        string manifests = WorkspaceStorageProbe.Canonical(Path.Combine(domain.Location, "manifests"));
        foreach (string path in Directory.EnumerateFiles(manifests))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            string id = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);
            if (extension is not (".capnp" or ".json") || name.EndsWith(".lore.json", StringComparison.Ordinal))
            {
                continue;
            }

            // Lore's native snapshot identities use the uppercase digest returned by CaptureAsync.
            if (id.Length != 64 || !id.All(char.IsAsciiHexDigitUpper))
            {
                writer.ReportGap("lore-manifest-layout", ReferenceCoverage.Unsupported,
                    "Unrecognized snapshot manifest identity.");
                continue;
            }

            if (extension == ".json" && File.Exists(Path.Combine(manifests, id + ".capnp")))
            {
                continue;
            }

            _ = WorkspaceStorageProbe.Canonical(path);
            string historicalBinding = WorkspaceStorageProbe.Canonical(Path.Combine(manifests, id + ".lore.json"));
            writer.ConsumeBytes(new FileInfo(path).Length);
            if (File.Exists(historicalBinding))
            {
                writer.ConsumeBytes(new FileInfo(historicalBinding).Length);
            }

            ResourceIdentity snapshot = new(domain.Id, ResourceKind.SourceSnapshot, id);
            GraphReferences.Inventory(writer, snapshot);
            await foreach ((string hash, string context) in store.GraphObjectsAsync(id, writer.ConsumeBytes, ct))
            {
                ResourceIdentity blob = new(domain.Id, ResourceKind.LoreObject, context + "/" + hash);
                writer.AddResource(blob);
                writer.AddReference(GraphReferences.Retain(snapshot, blob, "lore-file-binding"));
            }

            GraphReferences.Root(writer, snapshot, RetentionRootKind.SourceSnapshot, RetentionProtection.Authoritative,
                "Published Lore snapshot manifest binds verified file content", "published");
        }

        writer.CompleteKind(ResourceKind.SourceSnapshot);
        writer.DescribeReferenceFamily("lore-file-binding");
        if (writer.IsInventory)
        {
            writer.ReportGap("lore-physical-inventory", ReferenceCoverage.Partial,
                "Snapshot-bound Lore objects are enumerated. The private Lore namespace has no complete orphan enumeration.");
        }

        writer.CompleteReferences();
        writer.CompleteRoots();
    }

    private static async ValueTask ReadToolingAsync(WorkspaceStorageDomain domain, ResourceGraphWriter writer,
        CancellationToken ct)
    {
        string manifests = WorkspaceStorageProbe.Canonical(Path.Combine(domain.Location, "manifests"));
        bool historicalAlias = false;
        foreach (string path in Directory.EnumerateFiles(manifests, "*.capnp"))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path);
            bool native = name.EndsWith(".native", StringComparison.Ordinal);
            bool ecosystem = name.EndsWith(".ecosystem", StringComparison.Ordinal);
            string hash = ecosystem ? name[..^10] : native ? name[..^7] : name;
            writer.ConsumeBytes(new FileInfo(WorkspaceStorageProbe.Canonical(path)).Length);
            ResourceIdentity environment = new(domain.Id, ResourceKind.EnvironmentLock, hash);
            if (ecosystem)
            {
                EcosystemEnvironmentLock current =
                    await ManagedEnvironmentLocks.ReadEcosystemAsync(hash, domain.Location, ct);
                GraphReferences.Inventory(writer, environment);
                GraphReferences.Root(writer, environment, RetentionRootKind.ToolingEvidence,
                    RetentionProtection.Authoritative,
                    "Published managed ecosystem environment lock", "published");
                await AddPackageAsync(current.Runtime.Sha256, current.Runtime.TreeSha256, current.Runtime,
                    current.RuntimeAllowsLinks,
                    current.RuntimeExpandedByteLimit == 0 ? null : current.RuntimeExpandedByteLimit);
                if (current.ManagerDistribution is { } manager)
                {
                    await AddPackageAsync(manager.Sha256, manager.TreeSha256, manager, current.ManagerAllowsLinks);
                }
            }
            else if (native)
            {
                NativeEnvironmentLock current =
                    await ManagedEnvironmentLocks.ReadNativeAsync(hash, domain.Location, ct);
                GraphReferences.Inventory(writer, environment);
                GraphReferences.Root(writer, environment, RetentionRootKind.ToolingEvidence,
                    RetentionProtection.Authoritative,
                    "Published managed environment lock", "published");
                foreach (NativeComponentIdentity component in current.Components)
                {
                    ManagedToolRelease? release = ManagedComponentCatalog.Components
                        .Select(static entry => entry.Release)
                        .FirstOrDefault(item =>
                            item.Id == component.Id && item.Sha256 == component.Archive &&
                            item.TreeSha256 == component.Tree);
                    await AddPackageAsync(component.Archive, component.Tree, release);
                }
            }
            else
            {
                ToolchainEnvironmentLock? resource = await ManagedEnvironmentLocks.ReadAsync(hash, domain.Location, ct);
                GraphReferences.Inventory(writer, environment);
                GraphReferences.Root(writer, environment, RetentionRootKind.ToolingEvidence,
                    RetentionProtection.Authoritative,
                    "Published managed environment lock", "published");
                if (resource is null)
                {
                    historicalAlias = true;
                    continue;
                }

                foreach (EnvironmentComponent component in resource.Components)
                {
                    await AddPackageAsync(component.Distribution.Sha256, component.Distribution.TreeSha256,
                        component.Distribution);
                }
            }

            async Task AddPackageAsync(string? archive, string? tree, ManagedToolRelease? release,
                bool? allowLinks = null,
                long? maximumExpandedBytes = null)
            {
                if (archive is { Length: > 0 })
                {
                    ResourceIdentity package = new(domain.Id, ResourceKind.ToolPackage, archive);
                    writer.AddResource(package);
                    writer.AddReference(GraphReferences.Observe(environment, package, "tool-package-declaration",
                        TargetExistence.Required));
                }

                if (tree is { Length: > 0 })
                {
                    ResourceIdentity installation = new(domain.Id, ResourceKind.ToolInstallation, tree);
                    if (release is not null && await ManagedToolStore.IsInstalledAsync(domain.Location, release, ct,
                            writer.ConsumeBytes, allowLinks, maximumExpandedBytes))
                    {
                        writer.AddResource(installation);
                        writer.AddReference(GraphReferences.Observe(installation,
                            new(domain.Id, ResourceKind.ToolPackage, release.Sha256), "installation-package",
                            TargetExistence.Required));
                    }

                    writer.AddReference(GraphReferences.Observe(environment, installation,
                        "managed-installation-tree"));
                }
            }
        }

        writer.CompleteKind(ResourceKind.EnvironmentLock);
        writer.DescribeReferenceFamily("tool-package-declaration");
        writer.DescribeReferenceFamily("managed-installation-tree");
        writer.DescribeReferenceFamily("installation-package");
        writer.ReportGap("tool-installations-and-receipts", ReferenceCoverage.Partial, historicalAlias
            ? "Historical lock aliases and installation/receipt inventories require their provider-specific reader."
            : "Referenced installations can be verified. Unreferenced installs and project provisioning receipts have separate inventories.");
    }

    private static async ValueTask ReadEnvironmentStateAsync(WorkspaceStorageDomain domain, ResourceGraphWriter writer,
        CancellationToken ct)
    {
        writer.ConsumeBytes(new FileInfo(domain.Location).Length);
        string id = (await File.ReadAllTextAsync(domain.Location, ct)).Trim();
        if (!Guid.TryParseExact(id, "N", out _))
        {
            throw new InvalidDataException("Invalid Host identity evidence.");
        }

        GraphReferences.Inventory(writer, new(domain.Id, ResourceKind.HostIdentity, id));
        writer.CompleteKind(ResourceKind.HostIdentity);
        writer.CompleteReferences();
        writer.CompleteRoots();
    }

    private static void ReadHistory(WorkspaceGraphScope scope, WorkspaceStorageDomain domain,
        ResourceGraphWriter writer, CancellationToken ct)
    {
        using HistoryStore store = new(domain.Location, readOnly: true);
        bool native = domain.Schema == "history-8";
        bool hasHistorical = !native;
        foreach ((string id, string directory, NativeHistoryEvidence? evidence) in store.GraphRuns(native, ct))
        {
            ResourceIdentity run = new(domain.Id, ResourceKind.HistoryRun, id);
            GraphReferences.Inventory(writer, run);
            if (evidence is null)
            {
                hasHistorical = true;
                continue;
            }

            if (evidence.SchemaVersion != 1)
            {
                throw new NotSupportedException("Unknown History native evidence schema.");
            }

            string? deployment = Path.IsPathFullyQualified(directory)
                ? scope.Peers.Select(static peer => peer.Deployment).OfType<string>()
                    .FirstOrDefault(candidate =>
                        WorkspaceStorageProbe.Contains(candidate, WorkspaceStorageProbe.Normalize(directory)))
                : null;
            ResourceTarget operation = deployment is not null
                ? Target(scope, WorkspaceStorageKind.ExecutionLedger, ResourceKind.Operation, evidence.OperationId,
                    "History source execution ledger", WorkflowLedgerPath.Resolve(deployment))
                : new(null, ResourceKind.Operation, evidence.OperationId, "external History execution ledger");
            ResourceTarget document = deployment is not null
                ? Target(scope, WorkspaceStorageKind.DocumentStore, ResourceKind.Document, evidence.DocumentId,
                    "History source execution report",
                    WorkflowLedgerPath.Documents(deployment))
                : new(null, ResourceKind.Document, evidence.DocumentId, "external History report catalog");
            writer.AddReference(new(run, operation, "history-source-operation", ReferenceSemantics.DerivedIndex,
                TargetExistence.Optional,
                TargetRetention.Unretained));
            writer.AddReference(new(run, document, "history-source-report", ReferenceSemantics.DerivedIndex,
                TargetExistence.Optional,
                TargetRetention.Unretained));
        }

        writer.CompleteKind(ResourceKind.HistoryRun);
        if (hasHistorical)
        {
            writer.ReportGap("legacy-history-origin", ReferenceCoverage.Partial,
                "Historical History rows lack a typed execution evidence route.");
        }

        writer.DescribeReferenceFamily("history-source-operation");
        writer.DescribeReferenceFamily("history-source-report");
        writer.CompleteReferences();
        writer.CompleteRoots();
    }

    private static void ReadPipeline(WorkspaceGraphScope scope, WorkspaceStorageDomain domain,
        ResourceGraphWriter writer, CancellationToken ct)
    {
        using PipelineLedger ledger = PipelineLedger.OpenGraphReadOnly(domain.Location);
        foreach (PipelineGraphRun run in ledger.GraphRuns(ct))
        {
            ResourceIdentity operation = new(domain.Id, ResourceKind.PipelineRun, run.Operation);
            GraphReferences.Inventory(writer, operation);
            GraphReferences.Root(writer, operation, RetentionRootKind.PipelineEvidence,
                RetentionProtection.Authoritative,
                "Committed pipeline admission and retained manifest", "admitted");
            writer.AddReference(new(operation, Target(scope, WorkspaceStorageKind.DocumentStore, ResourceKind.Document,
                    run.Manifest.Value,
                    "pipeline manifest catalog", PipelineLedger.GraphDocuments(domain.Location)), "pipeline-manifest",
                ReferenceSemantics.StrongRetaining, TargetExistence.Required, TargetRetention.Retained));
        }

        writer.CompleteKind(ResourceKind.PipelineRun);
        foreach (PipelineGraphStage stage in ledger.GraphStages(ct))
        {
            ResourceIdentity pipeline = new(domain.Id, ResourceKind.PipelineRun, stage.Operation);
            ResourceIdentity stageResource =
                new(domain.Id, ResourceKind.PipelineStage, stage.Operation + "/" + stage.Stage);
            writer.AddResource(stageResource);
            writer.AddReference(GraphReferences.Retain(pipeline, stageResource, "pipeline-stage"));
            if (stage.Child is { } child)
            {
                string? deployment = scope.Peers.Select(static peer => peer.Deployment).OfType<string>()
                    .FirstOrDefault(candidate => stage.Workspace is { } workspace &&
                                                 string.Equals(candidate, WorkspaceStorageProbe.Normalize(workspace),
                                                     StringComparison.OrdinalIgnoreCase));
                ResourceTarget operation = deployment is not null
                    ? Target(scope, WorkspaceStorageKind.ExecutionLedger, ResourceKind.Operation, child,
                        "pipeline child execution ledger", WorkflowLedgerPath.Resolve(deployment))
                    : new(null, ResourceKind.Operation, child, "external pipeline child execution ledger");
                writer.AddReference(new(stageResource, operation, "pipeline-child-operation",
                    ReferenceSemantics.NonRetaining,
                    TargetExistence.Required, TargetRetention.Unretained));
            }

            if (stage.Status is "dispatch_intent" or "waiting_external" or "outcome_unknown")
            {
                GraphReferences.Root(writer, stageResource, RetentionRootKind.RecoveryEvidence,
                    RetentionProtection.Recovery,
                    "Unfinished pipeline stage has durable launch or provider state", stage.Status);
            }

            if (stage.Evidence is not null || stage.ProviderRun is not null)
            {
                writer.ReportGap("pipeline-stage-evidence", ReferenceCoverage.Partial,
                    "Provider attempts and stage evidence strings do not have a safe local target namespace.");
                if (stage.ProviderRun is { } provider)
                {
                    writer.AddReference(new(stageResource,
                        new(null, ResourceKind.PipelineStage, provider, "remote provider run and attempt"),
                        "pipeline-provider-attempt", ReferenceSemantics.ExternalUnresolved, TargetExistence.Optional,
                        TargetRetention.Unknown));
                }
            }
        }

        writer.CompleteKind(ResourceKind.PipelineStage);
        writer.DescribeReferenceFamily("pipeline-manifest");
        writer.DescribeReferenceFamily("pipeline-stage");
        writer.DescribeReferenceFamily("pipeline-child-operation");
        writer.DescribeReferenceFamily("pipeline-provider-attempt");
        writer.CompleteReferences();
        writer.CompleteRoots();
    }

    private static async ValueTask ReadControllerAsync(WorkspaceStorageDomain domain,
        ResourceGraphWriter writer, CancellationToken ct)
    {
        foreach (string directory in Directory.EnumerateDirectories(domain.Location))
        {
            ct.ThrowIfCancellationRequested();
            string id = Path.GetFileName(directory);
            if (id.Length != 64 || !id.All(char.IsAsciiHexDigitUpper))
            {
                continue;
            }

            string planPath =
                WorkspaceStorageProbe.Canonical(Path.Combine(directory, NativeExperimentController.PlanFile));
            writer.ConsumeBytes(new FileInfo(planPath).Length);
            (ExperimentPlan plan, Storage.Documents.DocumentDescriptor reference) =
                await NativeExperimentController.ReadGraphAsync(planPath, id, ct);
            ResourceIdentity experiment = new(domain.Id, ResourceKind.Experiment, id);
            GraphReferences.Inventory(writer, experiment);
            GraphReferences.Root(writer, experiment, RetentionRootKind.ControllerEvidence,
                RetentionProtection.Authoritative,
                "Approved native experiment plan retains its workflow", "approved");
            ResourceIdentity workflow = new(domain.Id, ResourceKind.Document, reference.Id.Value);
            writer.AddResource(workflow);
            writer.AddReference(GraphReferences.Retain(experiment, workflow, "experiment-workflow"));
            writer.AddReference(new(experiment,
                new(null, ResourceKind.SourceSnapshot, plan.SourceSnapshotId, "controller or remote source authority"),
                "experiment-source", ReferenceSemantics.NonRetaining, TargetExistence.Required,
                TargetRetention.Unretained));
            if (plan.Bundle is { } bundle)
            {
                writer.AddReference(new(experiment,
                    new(null, ResourceKind.SourceBundle, bundle.Sha256, "experiment bundle storage"),
                    "experiment-source-bundle", ReferenceSemantics.NonRetaining, TargetExistence.Required,
                    TargetRetention.Unretained));
            }

            string database = WorkspaceStorageProbe.Canonical(Path.Combine(directory, "pipeline.db"));
            if (File.Exists(database))
            {
                WorkspaceStorageProbe.RequireQuiescentDatabase(database);
                using PipelineLedger ledger = PipelineLedger.OpenGraphReadOnly(database);
                if (ledger.ReadExperimentEvidence(id) is { } result)
                {
                    ResourceTarget operation = new(null, ResourceKind.Operation, result.Operation,
                        "experiment execution Host");
                    writer.AddReference(new(experiment, operation, "experiment-execution",
                        ReferenceSemantics.NonRetaining,
                        TargetExistence.Required, TargetRetention.Unretained));
                    if (result.Document is { } report)
                    {
                        writer.AddReference(new(experiment,
                            new(null, ResourceKind.Document, report.Id, "run-local experiment report catalog"),
                            "experiment-retained-report", ReferenceSemantics.StrongRetaining, TargetExistence.Required,
                            TargetRetention.Retained));
                    }
                }
            }
        }

        writer.CompleteKind(ResourceKind.Experiment);
        writer.ReportGap("controller-child-namespaces", ReferenceCoverage.Partial,
            "Remote source and execution scopes and run-local report catalogs are independently owned.");
    }
}