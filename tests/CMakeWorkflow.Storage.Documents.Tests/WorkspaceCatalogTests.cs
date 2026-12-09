using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Storage.Documents.Tests;

internal static class WorkspaceCatalogTests
{
    internal static async Task RunAsync(CancellationToken ct)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-workspace-model-");
        try
        {
            string root = DirectoryIdentity.CanonicalExistingDirectory(temp.FullName, allowMissing: true);
            await VerifyConcurrentCreationAsync(Path.Combine(root, "concurrent"), ct);
            await VerifyPublicationAsync(root, ct);
            await VerifyRegistryAsync(root, ct);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
        Console.WriteLine("Workspace authority model, publication, and registry passed.");
    }

    private static async Task VerifyConcurrentCreationAsync(string root, CancellationToken ct)
    {
        WorkspaceCatalog catalog = new(root);
        TenantId tenant = new(Guid.NewGuid());
        PrincipalId owner = new(Guid.NewGuid());
        Guid operation = Guid.NewGuid();
        Check(catalog.List().IsEmpty && !Directory.Exists(root), "Listing a vacant catalog created storage.");
        Task<WorkspaceMutationResult>[] writers = [.. Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => new WorkspaceCatalog(root).CreateAsync(operation, tenant, owner, "concurrent", ct), ct))];
        WorkspaceMutationResult[] receipts = await Task.WhenAll(writers);
        Check(receipts.All(receipt => receipt == receipts[0]) && catalog.List().SequenceEqual([receipts[0].Descriptor]),
            "Concurrent callers disagreed on the creation receipt.");
        await RejectAsync<InvalidOperationException>(() => catalog.CreateAsync(operation, tenant, owner, "different", ct));
        await RejectAsync<ArgumentException>(() => catalog.CreateAsync(Guid.Empty, tenant, owner, "empty", ct));
        await catalog.VerifyAsync(receipts[0].Descriptor.Id, ct);
        string moved = root + "-relocated";
        Directory.Move(root, moved);
        WorkspaceCatalog reopened = new(moved);
        Check(await reopened.CreateAsync(operation, tenant, owner, "concurrent", ct) == receipts[0],
            "Moving the authority changed its logical Workspace identity or receipt.");
    }

    private static async Task VerifyPublicationAsync(string root, CancellationToken ct)
    {
        string[] phases = ["workspace-before-publication", "workspace-after-publication", "workspace-before-commit", "workspace-after-commit"];
        foreach (string phase in phases)
        {
            string path = Path.Combine(root, phase);
            Guid operation = Guid.NewGuid();
            TenantId tenant = new(Guid.NewGuid());
            PrincipalId owner = new(Guid.NewGuid());
            WorkspaceCatalog injected = new(path, (boundary, _) => boundary == phase
                ? Task.FromException(new IOException("Injected Workspace publication interruption.")) : Task.CompletedTask);
            await RejectAsync<IOException>(() => injected.CreateAsync(operation, tenant, owner, phase, ct));
            WorkspaceCatalog reopened = new(path);
            Check(reopened.List().Length == (phase == "workspace-after-commit" ? 1 : 0), "Interrupted authority transaction became partially visible.");
            WorkspaceMutationResult recovered = await reopened.CreateAsync(operation, tenant, owner, phase, ct);
            Check(await reopened.CreateAsync(operation, tenant, owner, phase, ct) == recovered, "Retry changed the immutable receipt.");
            await reopened.VerifyAsync(recovered.Descriptor.Id, ct);
        }
    }

    private static async Task VerifyRegistryAsync(string root, CancellationToken ct)
    {
        WorkspaceCatalog catalog = new(Path.Combine(root, "registry"));
        TenantId tenant = new(Guid.NewGuid());
        PrincipalId owner = new(Guid.NewGuid());
        WorkspaceMutationResult first = await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "first", ct);
        WorkspaceMutationResult second = await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "second", ct);
        WorkspaceId[] ids = [first.Descriptor.Id, second.Descriptor.Id];
        string shared = Path.Combine(root, "shared #store %");
        _ = await DocumentStore.OpenProductionStoreAsync(shared, ct);
        WorkspaceStorageDomain contract = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, shared, "document-catalog-2",
            WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Shared, "common-document-authority");
        Guid request = Guid.NewGuid();
        StorageBindingId firstBinding = new(Guid.NewGuid());
        WorkspaceMutationResult register = await catalog.RegisterAsync(request, ids[0], new(1), firstBinding, contract, ct);
        _ = await catalog.RegisterAsync(Guid.NewGuid(), ids[1], new(1), new(Guid.NewGuid()), contract, ct);
        await RejectAsync<InvalidOperationException>(() => catalog.RegisterAsync(Guid.NewGuid(), ids[1], new(2), new(Guid.NewGuid()), contract, ct));
        await RejectAsync<InvalidOperationException>(() => catalog.RegisterAsync(Guid.NewGuid(), ids[1], new(2), new(Guid.NewGuid()),
            contract with { ShareContract = "different-contract" }, ct));
        await RejectAsync<InvalidDataException>(() => catalog.RegisterAsync(Guid.NewGuid(), ids[1], new(2), new(Guid.NewGuid()),
            contract with { Schema = "unknown" }, ct));
        await RejectAsync<InvalidDataException>(() => catalog.RegisterAsync(Guid.NewGuid(), ids[1], new(2), new(Guid.NewGuid()),
            contract with { ShareContract = null }, ct));

        string nested = Path.Combine(shared, "nested");
        _ = await DocumentStore.OpenProductionStoreAsync(nested, ct);
        await RejectAsync<InvalidOperationException>(() => catalog.RegisterAsync(Guid.NewGuid(), ids[1], new(2), new(Guid.NewGuid()),
            contract with { Id = new(Guid.NewGuid()), Location = nested }, ct));

        if (!OperatingSystem.IsWindows())
        {
            string alias = Path.Combine(root, "redirect");
            _ = Directory.CreateSymbolicLink(alias, shared);
            await RejectAsync<InvalidDataException>(() => catalog.RegisterAsync(Guid.NewGuid(), ids[1], new(2), new(Guid.NewGuid()),
                contract with { Location = alias }, ct));
        }

        WorkspaceStorageDomain raceA = await DedicatedAsync("race-a");
        WorkspaceStorageDomain raceB = await DedicatedAsync("race-b");
        bool[] outcomes = await Task.WhenAll(
            Task.Run(() => TryRegisterAsync(raceA, 2, ids[0]), ct), Task.Run(() => TryRegisterAsync(raceB, 2, ids[0]), ct));
        Check(outcomes.Count(success => success) == 1, "Optimistic revision admitted two concurrent writers.");

        byte[] sequence = System.Security.Cryptography.SHA256.HashData("workspace-registry-model-seed"u8);
        int[] revisions = [3, 2];
        int[] counts = [2, 1];
        for (int step = 0; step < 24; step++)
        {
            int selected = sequence[step] % ids.Length;
            bool stale = sequence[step] % 3 == 0;
            WorkspaceStorageDomain domain = await DedicatedAsync("state-" + step);
            Check(await TryRegisterAsync(domain, revisions[selected] - (stale ? 1 : 0), ids[selected]) == !stale,
                "Registry transition differs from the revision model.");
            if (!stale)
            {
                revisions[selected]++;
                counts[selected]++;
                int other = 1 - selected;
                Check(!await TryRegisterAsync(domain, revisions[other], ids[other]), "Dedicated storage gained a second owner.");
            }
            Check(catalog.ListStorage(ids[selected]).Length == counts[selected] &&
                catalog.Inspect(ids[selected]).Revision.Value == revisions[selected], "Rejected transition changed catalog state.");
        }
        Check(await catalog.RegisterAsync(request, ids[0], new(1), firstBinding, contract, ct) == register,
            "An old registration retry returned the latest revision instead of its original receipt.");
        await catalog.VerifyAsync(ids[0], ct);
        await catalog.VerifyAsync(ids[1], ct);

        async Task<WorkspaceStorageDomain> DedicatedAsync(string label)
        {
            string path = Path.Join(root, label);
            _ = await DocumentStore.OpenProductionStoreAsync(path, ct);
            return contract with { Id = new(Guid.NewGuid()), Location = path, Mode = WorkspaceStorageMode.Dedicated, ShareContract = null };
        }

        async Task<bool> TryRegisterAsync(WorkspaceStorageDomain domain, int revision, WorkspaceId id)
        {
            try
            {
                _ = await catalog.RegisterAsync(Guid.NewGuid(), id, new(revision), new(Guid.NewGuid()), domain, ct);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    private static async Task RejectAsync<TError>(Func<Task> action) where TError : Exception
    {
        try
        {
            await action();
        }
        catch (TError)
        {
            return;
        }
        throw new InvalidOperationException("Expected exception " + typeof(TError).Name);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
