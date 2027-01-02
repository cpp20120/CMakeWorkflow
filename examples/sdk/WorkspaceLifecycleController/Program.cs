using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;

DirectoryInfo temp = OperatingSystem.IsMacOS()
    ? Directory.CreateDirectory(Path.Combine("/private/tmp", "cmwf-wl-" + Guid.NewGuid().ToString("N")[..12]))
    : Directory.CreateTempSubdirectory("cmwf-sdk-workspace-lifecycle-");
using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(5));
CancellationToken ct = deadline.Token;
try
{
    string root = temp.FullName;
    WorkspaceCatalog catalog = WorkspaceCatalogAccess.Open(Path.Combine(root, "catalog"));
    TenantId tenant = new(Guid.NewGuid());
    PrincipalId owner = new(Guid.NewGuid());
    WorkspaceDescriptor workspace = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "archived workspace", ct)).Descriptor;
    WorkspaceDescriptor unrelated = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "unrelated", ct)).Descriptor;
    string[] storage = [Path.Combine(root, "documents-0"), Path.Combine(root, "documents-1")];
    List<DocumentDescriptor> documents = [];
    foreach (string path in storage)
    {
        DocumentStore store = await DocumentStore.OpenProductionStoreAsync(path, ct);
        DocumentDescriptor doc = await store.PublishAsync(new WorkflowDocument
        {
            SchemaVersion = 2,
            Contexts = { ["tree"] = new() { BuildDirectory = root, Mode = "adopt" } },
            Nodes = [new() { Id = "compile", Kind = "invoke", Context = "tree", Target = Path.GetFileName(path) }]
        }, ct);
        await store.PinAsync("native-archive-retention", doc.Id, ct);
        documents.Add(doc);
        WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, path,
            "document-catalog-2", WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Dedicated, null);
        workspace = (await catalog.RegisterAsync(Guid.NewGuid(), workspace.Id, workspace.Revision, new(Guid.NewGuid()), domain, ct)).Descriptor;
    }

    catalog.UpgradeRetention(ct);
    catalog.UpgradeCollection(ct);
    catalog.UpgradeCollectionExecution(ct);
    catalog.UpgradeLifecycle(ct);
    LifecycleCapabilities capabilities = WorkspaceLifecycleService.Capabilities(catalog, workspace.Id);
    Check(capabilities.Domains.Length == 2 && capabilities.Domains.All(x => x.ArchiveCapability == "StandaloneDocumentStore"),
        "Standalone native capability discovery");

    string archive = Path.Combine(root, "archive");
    string archivePlan = Path.Combine(root, "archive.capnp");
    Guid archiveId = Guid.NewGuid();
    await RefuseAsync<InvalidOperationException>(() => WorkspaceLifecycleService.PlanArchiveAsync(catalog, workspace.Id,
        Path.Combine(storage[0], "nested"), archivePlan, archiveId, ct));
    LifecyclePlanProjection plan = await WorkspaceLifecycleService.PlanArchiveAsync(catalog, workspace.Id, archive, archivePlan, archiveId, ct);
    Check(!Directory.Exists(archive) && catalog.InspectLifecycle(workspace.Id).PendingOperation is null,
        "Plan-only did not publish archive or admit intent");
    await RefuseAsync<InvalidDataException>(() => WorkspaceLifecycleService.ApplyFileAsync(catalog, WorkspaceLifecycleKind.Archive,
        archivePlan, new string('0', 64), archiveId, ct));
    WorkspaceLifecycleReceipt published = await WorkspaceLifecycleService.ApplyFileAsync(catalog, WorkspaceLifecycleKind.Archive,
        plan.Path, plan.Sha256, archiveId, ct);
    Check(published == await WorkspaceLifecycleService.ApplyFileAsync(catalog, WorkspaceLifecycleKind.Archive,
        plan.Path, plan.Sha256, archiveId, ct) && published == catalog.InspectLifecycleReceipt(archiveId),
        "Archive durable receipt replay");
    LifecycleArchiveVerification verified = await WorkspaceLifecycleService.VerifyAsync(archive, plan.Sha256, ct);
    Check(verified.Roots == 2 && verified.Workspace == workspace.Id && verified.MatchingRuntime,
        "Archive native inventory verification");

    Guid retireId = Guid.NewGuid();
    LifecyclePlanProjection retirement = await WorkspaceLifecycleService.PlanTransitionAsync(catalog, WorkspaceLifecycleKind.Retirement,
        archive, plan.Sha256, Path.Combine(root, "retire.capnp"), retireId, ct);
    _ = await WorkspaceLifecycleService.ApplyFileAsync(catalog, WorkspaceLifecycleKind.Retirement, retirement.Path, retirement.Sha256, retireId, ct);
    WorkspaceLifecycleStatus retired = catalog.InspectLifecycle(workspace.Id);
    Check(retired.State == WorkspaceLifecycleState.Retired && retired.Workspace.Revision.Value == workspace.Revision.Value + 1,
        "Retirement preserved identity/revision");
    for (int i = 0; i < storage.Length; i++)
    {
        DocumentStore store = await DocumentStore.OpenProductionStoreAsync(storage[i], ct);
        Check(await store.FindAsync(documents[i].Id, ct) == documents[i], "Retirement did not delete original native evidence");
        Directory.Move(storage[i], storage[i] + "-saved");
    }

    Guid restoreId = Guid.NewGuid();
    await RefuseAsync<ArgumentOutOfRangeException>(() => WorkspaceLifecycleService.PlanTransitionAsync(catalog, WorkspaceLifecycleKind.None,
        archive, plan.Sha256, Path.Combine(root, "invalid.capnp"), restoreId, ct));
    LifecyclePlanProjection restoration = await WorkspaceLifecycleService.PlanTransitionAsync(catalog, WorkspaceLifecycleKind.Restore,
        archive, plan.Sha256, Path.Combine(root, "restore.capnp"), restoreId, ct);
    _ = Directory.CreateDirectory(storage[0]);
    string divergent = Path.Combine(storage[0], "later-work.txt");
    await File.WriteAllTextAsync(divergent, "later work", ct);
    await RefuseAsync<InvalidDataException>(() => WorkspaceLifecycleService.ApplyFileAsync(catalog, WorkspaceLifecycleKind.Restore,
        restoration.Path, restoration.Sha256, restoreId, ct));
    Check(await File.ReadAllTextAsync(divergent, ct) == "later work", "Divergent destination left intact");
    File.Delete(divergent);
    Directory.Delete(storage[0]);

    WorkspaceLifecycleReceipt restoredReceipt = await WorkspaceLifecycleService.ApplyFileAsync(catalog, WorkspaceLifecycleKind.Restore,
        restoration.Path, restoration.Sha256, restoreId, ct);
    Check(restoredReceipt == await WorkspaceLifecycleService.ResumeAsync(catalog, restoreId, ct) &&
        restoredReceipt == await WorkspaceLifecycleService.ApplyFileAsync(catalog, WorkspaceLifecycleKind.Restore,
            restoration.Path, restoration.Sha256, restoreId, ct), "Restore resume/replay exact receipt");
    WorkspaceLifecycleStatus restored = catalog.InspectLifecycle(workspace.Id);
    Check(restored.Workspace == (workspace with { Revision = new(workspace.Revision.Value + 2) }) &&
        restored.State == WorkspaceLifecycleState.Active && catalog.Inspect(unrelated.Id) == unrelated,
        "Restored and unrelated catalog authority");
    for (int i = 0; i < storage.Length; i++)
    {
        DocumentStore store = await DocumentStore.OpenProductionStoreAsync(storage[i], ct);
        Check(await store.FindAsync(documents[i].Id, ct) == documents[i], "Exact native descriptor restored");
    }

    await catalog.VerifyAsync(workspace.Id, ct);
    string payload = Directory.EnumerateFiles(Path.Combine(archive, "root-0", "blobs")).First();
    await File.WriteAllTextAsync(payload, "changed", ct);
    await RefuseAsync<InvalidDataException>(() => WorkspaceLifecycleService.VerifyAsync(archive, plan.Sha256, ct));
    Console.WriteLine("PASS package-only offline workspace catalog authority, archive/verify, retirement, restore, divergent destination refusal and durable receipt replay.");
}
finally
{
    temp.Delete(recursive: true);
}

static void Check(bool condition, string description)
{
    if (!condition)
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
