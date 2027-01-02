using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

DirectoryInfo temp = OperatingSystem.IsMacOS()
    ? Directory.CreateDirectory(Path.Combine("/private/tmp", "cmwf-ret-" + Guid.NewGuid().ToString("N")[..12]))
    : Directory.CreateTempSubdirectory("cmwf-sdk-retention-");
using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
CancellationToken ct = deadline.Token;
try
{
    var root = temp.FullName;
    LocalWorkspaceAdministration administration = new(WorkspaceCatalogAccess.Open(Path.Combine(root, "catalog")));
    WorkspaceCatalog catalog = administration.Catalog;
    TenantId tenant = new(Guid.NewGuid());
    PrincipalId owner = new(Guid.NewGuid());
    WorkspaceDescriptor workspace = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "retention", ct)).Descriptor;
    string storage = Path.Combine(root, "documents");
    DocumentStore store = await DocumentStore.OpenProductionStoreAsync(storage, ct);
    WorkspaceStorageObservation observation = LocalWorkspaceAdministration.ProbeStorageOffline(WorkspaceStorageKind.DocumentStore, storage);
    Check(observation.Schema == "document-catalog-2" && observation.Capabilities == WorkspaceStorageCapabilities.Documents, "Typed native storage probe");
    WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, storage,
        "document-catalog-2", WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Dedicated, null);
    workspace = (await catalog.RegisterAsync(Guid.NewGuid(), workspace.Id, workspace.Revision, new(Guid.NewGuid()), domain, ct)).Descriptor;
    catalog.UpgradeRetention(ct);
    catalog.UpgradeCollection(ct);
    catalog.UpgradeCollectionExecution(ct);

    DocumentDescriptor retained = await PublishAsync("retained");
    DocumentDescriptor candidate = await PublishAsync("candidate");
    DocumentDescriptor leased = await PublishAsync("leased");
    RetentionScope scope = new(workspace.Id, workspace.Revision);
    RetentionPolicyId policy = new(Guid.NewGuid());
    var draft = new RetentionPolicyChange(scope, Operation(), policy, new(0), "typed policy",
        [new(RetentionFamily.OperationEvidence, RetentionMode.Indefinite, Subject(retained).Resource)]);
    string planPath = Path.Combine(root, "policy.capnp");
    RetentionPlanArtifact plan = await administration.PlanRetentionPolicyAsync(draft, planPath, ct);
    byte[] original = await File.ReadAllBytesAsync(plan.Path, ct);
    Check(original.SequenceEqual(catalog.PlanRetentionPolicy(draft)), "Canonical typed policy bytes");
    await RefuseAsync<IOException>(() => administration.PlanRetentionPolicyAsync(draft with { Reason = "other" }, planPath, ct));
    byte[] afterRefusal = await File.ReadAllBytesAsync(plan.Path, ct);
    Check(original.SequenceEqual(afterRefusal), "Refusal preserved reviewed bytes");
    await RefuseAsync<InvalidDataException>(() => administration.ApplyRetentionPolicyAsync(plan.Path, new string('0', 64), ct));
    RetentionMutationReceipt published = await administration.ApplyRetentionPolicyAsync(plan.Path, plan.Sha256, ct);
    Check(published.State == RetentionObligationState.Published &&
          published == await administration.ApplyRetentionPolicyAsync(plan.Path, plan.Sha256, ct), "Policy receipt replay");
    _ = await catalog.ActivateRetentionPolicyAsync(new(scope, Operation(), policy, new(1), new(0)), ct);
    Check(administration.GetRetentionPolicy(workspace.Id, policy, new(1), ct).ActiveRevision.Value == 1, "Exact active revision");
    await RefuseAsync<KeyNotFoundException>(() => Task.FromResult(administration.GetRetentionPolicy(workspace.Id, policy, new(2), ct)));

    RetentionPinId pin = new(Guid.NewGuid());
    RetentionMutationReceipt pinned = await catalog.AddRetentionPinAsync(new(scope, Operation(), pin, owner, Subject(retained), "keeper"), ct);
    Check(pinned.State == RetentionObligationState.Effective &&
          administration.GetRetentionPin(workspace.Id, pin).Hold.Expiration == RetentionExpiration.None &&
          administration.ListRetentionPins(workspace.Id, ct: ct).Holds.Single().Lease.Pin == pin, "Native pin inventory");
    FixtureClock clock = new(new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero));
    RetentionLeaseId lease = new(Guid.NewGuid());
    _ = await catalog.AcquireRetentionLeaseAsync(new(scope, Operation(), lease, owner, Subject(leased), "keeper lease", TimeSpan.FromHours(1)), clock, ct);
    Check(administration.ListRetentionLeases(workspace.Id, clock, ct).Holds.Single().Expiration == RetentionExpiration.Active,
        "One-clock lease inventory");
    clock.Utc = clock.Utc.AddHours(-1);
    Check(administration.GetRetentionLease(workspace.Id, lease, clock).Hold.Expiration == RetentionExpiration.ClockUncertain,
        "Clock rollback is not expiration");
    clock.Utc = clock.Utc.AddHours(3);
    Check(administration.GetRetentionLease(workspace.Id, lease, clock).Hold.Expiration == RetentionExpiration.Elapsed,
        "Elapsed deadline does not release native hold");
    Check(await store.FindAsync(leased.Id, ct) == leased, "Lease payload preserved");

    WorkspaceGraphObservation observed = await administration.InspectGraphScopeAsync(workspace.Id, true, ct: ct);
    Check(observed.Workspace == workspace && observed.StorageUsage.Length == 1 && !observed.Graph.Complete &&
          observed.Graph.Diagnostics.Any(item => item.Problem == GraphProblem.UnresolvedProtection),
        "Offline graph preserves unresolved policy declaration instead of claiming complete protection");
    WorkspaceRetentionAnalysis stale = await administration.AnalyzeRetentionAsync([workspace.Id], true,
        resource: Subject(candidate).Resource, expectedGeneration: new string('0', 64), ct: ct);
    Check(stale.GenerationMismatch && !stale.Analysis.Complete, "Generation mismatch is fail-closed");
    await RefuseAsync<ArgumentException>(() => administration.EvaluateRetentionAsync([workspace.Id], false,
        expectedGeneration: new string('0', 64), ct: ct));
    WorkspaceRetentionEvaluation evaluation = await administration.EvaluateRetentionAsync([workspace.Id], true, ct: ct);
    Check(!evaluation.GenerationMismatch && evaluation.Evaluation.Inventory?.Policies.Single().Id == policy &&
          evaluation.Evaluation.Leases.Single().Lease.Lease == lease,
        "Typed policy/lease evaluation bound to the authority inventory");

    // Use a separate authority with no custom policy so one exact unpinned native unit is eligible.
    WorkspaceDescriptor gcWorkspace = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "collection", ct)).Descriptor;
    string gcStorage = Path.Combine(root, "collectible");
    DocumentStore gcStore = await DocumentStore.OpenProductionStoreAsync(gcStorage, ct);
    WorkspaceStorageDomain gcDomain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, gcStorage,
        "document-catalog-2", WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Dedicated, null);
    gcWorkspace = (await catalog.RegisterAsync(Guid.NewGuid(), gcWorkspace.Id, gcWorkspace.Revision, new(Guid.NewGuid()), gcDomain, ct)).Descriptor;
    DocumentDescriptor kept = await gcStore.PublishAsync(Workflow("protected"), ct);
    await gcStore.PinAsync("protected", kept.Id, ct);
    DocumentDescriptor collectible = await gcStore.PublishAsync(Workflow("collectible"), ct);
    CollectionObservationOptions options = new(new([gcWorkspace.Id], gcDomain.Id), new(), CollectionPlan.MaximumCandidates);
    Check(administration.GetCollectionCapabilities(gcWorkspace.Id).Domains.Single().Supported, "Typed collection capability");
    CollectionInspection inspection = await administration.InspectCollectionOfflineAsync(options, true, ct: ct);
    Check(inspection.Readiness == CollectionReadiness.Ready && inspection.Statistics.Eligible == 1, "Exact eligible native candidate");
    string collectionPath = Path.Combine(root, "gc.capnp");
    Guid publicationId = Guid.NewGuid();
    CollectionPublication publication = await administration.PlanCollectionOfflineAsync(options, collectionPath, publicationId, ct);
    Check(publication.Readiness == CollectionReadiness.Ready && publication.Sha256 is not null, "Canonical collection plan publication");
    string sha = publication.Sha256!;
    CollectionReview review = await administration.ShowCollectionAsync(collectionPath, ct);
    Check(review.Sha256 == sha && review.Plan.Effects.Single().Unit.Blob.NativeId == collectible.Blob.Value, "Review exact native unit");
    Check((await administration.VerifyCollectionOfflineAsync(collectionPath, ct)).State == CollectionValidationState.ApprovalMismatch,
        "No collection without reviewed approval");
    await RefuseAsync<InvalidDataException>(() => administration.ApproveCollectionAsync(collectionPath, new string('0', 64), Guid.NewGuid(), owner, ct));
    Guid approvalId = Guid.NewGuid();
    CollectionReceipt approval = await administration.ApproveCollectionAsync(collectionPath, sha, approvalId, owner, ct);
    Check(administration.GetCollection(gcWorkspace.Id, sha).Approval?.Operation == approval.Operation, "Authority lookup of reviewed approval");
    Check((await administration.VerifyCollectionOfflineAsync(collectionPath, ct)).State == CollectionValidationState.Valid, "Native revalidation");
    CollectionExecutionId execution = new(Guid.NewGuid());
    using (DocumentSession reader = await gcStore.OpenAsync(collectible.Id, DocumentAccess.Mapped, ct: ct))
    {
        CollectionExecutionOutcome refused = await administration.ApplyCollectionOfflineAsync(collectionPath, sha, execution, approvalId, ct);
        Check(!refused.Success && await gcStore.FindAsync(collectible.Id, ct) == collectible, "Live mapped reader blocks deletion");
    }

    CollectionExecutionOutcome done = await administration.ApplyCollectionOfflineAsync(collectionPath, sha, execution, approvalId, ct);
    Check(done.Success && done.Receipt is { State: CollectionExecutionState.Completed, CompletedUnits: 1, RemovedDescriptors: 1 }, "Native descriptor/blob deletion");
    Check(await gcStore.FindAsync(collectible.Id, ct) is null && await gcStore.FindAsync(kept.Id, ct) == kept, "Only approved native unit removed");
    Check(catalog.InspectCollectionExecution(execution).ReceiptSha256 == done.Receipt!.ReceiptSha256 &&
        (await administration.ResumeCollectionOfflineAsync(execution, ct)).Receipt?.ReceiptSha256 == done.Receipt!.ReceiptSha256 &&
        catalog.InspectCollectionExecutionUnit(execution, 0).Position == 0, "Durable execution receipt/unit and resume replay");
    Console.WriteLine("PASS package-only typed retention policy plan, revision/holds/clock/graph, approved native collection, reader fence, deletion and recovery replay.");

    Task<DocumentDescriptor> PublishAsync(string target) => store.PublishAsync(Workflow(target), ct);
    WorkflowDocument Workflow(string target) => new()
    {
        SchemaVersion = 2,
        Contexts = { ["tree"] = new() { BuildDirectory = root, Mode = "adopt" } },
        Nodes = [new() { Id = "compile", Kind = "invoke", Context = "tree", Target = target }]
    };
    RetentionSubject Subject(DocumentDescriptor descriptor) => new(new(domain.Id, ResourceKind.Document, descriptor.Id.Value));
}
finally
{
    temp.Delete(recursive: true);
}

static RetentionMutationId Operation() => new(Guid.NewGuid());

static void Check(bool success, string description)
{
    if (!success)
    {
        throw new InvalidOperationException(description);
    }
}

static async Task RefuseAsync<T>(Func<Task> operation) where T : Exception
{
    try
    {
        await operation();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException("Expected refusal: " + typeof(T).Name);
}

sealed class FixtureClock(DateTimeOffset utc) : TimeProvider
{
    public DateTimeOffset Utc { get; set; } = utc;
    public override DateTimeOffset GetUtcNow() => Utc;
}
