using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyCollectionExecutionAsync(string cli, string? fault, bool measure = false)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(6));
        CancellationToken ct = timeout.Token;
        DirectoryInfo temp = OperatingSystem.IsMacOS()
            ? Directory.CreateDirectory(Path.Combine("/private/tmp", "cmwf-exec-" + Guid.NewGuid().ToString("N")[..12]))
            : Directory.CreateTempSubdirectory("cmwf-collection-execution-");
        try
        {
            if (measure)
            {
                foreach (int count in new[] { 1, 100, 1_000 })
                {
                    Fixture measured = await FixtureAsync(count, count > 1,
                        "measure-" + count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    long start = Stopwatch.GetTimestamp();
                    using JsonDocument result =
                        JsonDocument.Parse(await RunCommandExpectAsync(cli, measured.Apply, expectSuccess: true, ct));
                    TimeSpan time = Stopwatch.GetElapsedTime(start);
                    VerifyReceipt(result, count);
                    await VerifyEffectsAsync(measured);
                    Console.WriteLine(FormattableString.Invariant(
                        $"units={count} domains={(count > 1 ? 2 : 1)} native_cli_ms={time.TotalMilliseconds:F2} removed_file_bytes={result.RootElement.GetProperty("removedBlobFileBytes").GetInt64()}"));
                }

                return;
            }

            Fixture fixture = await FixtureAsync(4, true, "positive");
            await RunCommandRejectedAsync(cli, [.. fixture.Apply[..^1]], ct);
            await RunCommandRejectedAsync(cli, [.. fixture.Apply[..7], new string('0', 64), .. fixture.Apply[8..]], ct);
            using (FileStream held = Core.Persistence.DeploymentStorageLease.Open(fixture.KeptStorePath))
            {
                await RunCommandRejectedAsync(cli, fixture.Apply, ct);
            }

            using (DocumentSession reader = await fixture.Units[0].Store
                       .OpenAsync(fixture.Units[0].Document!.Id, DocumentAccess.Mapped, ct: ct))
            {
                await RunCommandRejectedAsync(cli, fixture.Apply, ct);
            }

            string receipt = await RunCommandExpectAsync(cli, fixture.Apply, expectSuccess: true, ct);
            using (JsonDocument result = JsonDocument.Parse(receipt))
            {
                VerifyReceipt(result, 4);
                Require(result.RootElement.GetProperty("removedDescriptors").GetInt32() == 3,
                    "The orphan was counted as a descriptor.");
            }

            await VerifyEffectsAsync(fixture);
            await RunCommandAsync(cli, [.. fixture.Prefix, "execution", "unit", fixture.Operation, "0"], ct);
            await fixture.KeptStore.PinAsync("unrelated-later-pin", fixture.Kept.Id, ct);
            Require(receipt == await RunCommandExpectAsync(cli, fixture.Apply, expectSuccess: true, ct),
                "Completed execution replay changed.");
            await RunCommandRejectedAsync(cli, [.. fixture.Apply[..^2], GuidText(), "--offline"], ct);

            Fixture stale = await FixtureAsync(1, false, "stale");
            NativeUnit protectedUnit = stale.Units.Single();
            await protectedUnit.Store.PinAsync("new-protection", protectedUnit.Document!.Id, ct);
            await RunCommandRejectedAsync(cli, stale.Apply, ct);
            Require(
                File.Exists(protectedUnit.Blob) &&
                await protectedUnit.Store.FindAsync(protectedUnit.Document.Id, ct) is not null,
                "A new native pin did not protect an approved candidate.");

            Fixture empty = await FixtureAsync(0, false, "empty");
            using (JsonDocument result =
                   JsonDocument.Parse(await RunCommandExpectAsync(cli, empty.Apply, expectSuccess: true, ct)))
            {
                VerifyReceipt(result, 0);
            }

            await VerifyEffectsAsync(empty);

            if (fault is not null)
            {
                string[] points =
                [
                    "before-admission", "after-admission", "before-unit-intent", "after-unit-intent",
                    "before-prune", "before-prune-commit", "after-prune-commit", "before-descriptor-progress",
                    "after-descriptor-progress", "before-reclaim", "after-reclaim", "before-unit-receipt",
                    "after-unit-receipt", "before-terminal-receipt", "after-terminal-receipt"
                ];
                foreach (string point in points)
                {
                    Fixture interrupted = await FixtureAsync(2, false, point);
                    await CrashExecutionAsync(fault, "collection-execution-" + point, interrupted.Apply, temp.FullName,
                        ct);
                    if (point == "after-prune-commit")
                    {
                        try
                        {
                            _ = await DocumentStore.OpenProductionStoreAsync(interrupted.KeptStorePath, ct);
                            throw new UnreachableException(
                                "An older cooperative store entry point bypassed the durable execution fence.");
                        }
                        catch (InvalidOperationException)
                        {
                        }
                    }

                    if (point is not ("before-admission" or "after-terminal-receipt"))
                    {
                        await RunCommandAsync(cli,
                            [.. interrupted.Prefix, "execution", "reconcile", interrupted.Operation, "--offline"], ct);
                    }

                    long recoveryStarted = Stopwatch.GetTimestamp();
                    string resumed = await RunCommandExpectAsync(cli, interrupted.Apply, expectSuccess: true, ct);
                    TimeSpan recoveryTime = Stopwatch.GetElapsedTime(recoveryStarted);
                    if (point == "after-prune-commit")
                    {
                        Console.WriteLine(
                            FormattableString.Invariant(
                                $"recovery_after_prune_ms={recoveryTime.TotalMilliseconds:F2} units=2"));
                    }

                    using JsonDocument result = JsonDocument.Parse(resumed);
                    VerifyReceipt(result, 2);
                    await VerifyEffectsAsync(interrupted);
                    Require(resumed == await RunCommandExpectAsync(cli, interrupted.Apply, expectSuccess: true, ct),
                        "An interruption changed the completed execution receipt on replay.");
                }

                Fixture changed = await FixtureAsync(2, false, "republished");
                byte[] reviewed = await File.ReadAllBytesAsync(changed.Apply[5], ct);
                CollectionPlan approved = CollectionPlan.Decode(reviewed);
                string previouslyRemoved = changed.Units.Single(unit =>
                    Path.GetFileName(unit.Blob) == approved.Effects[0].Unit.Blob.NativeId).Blob;
                byte[] originalBytes = await File.ReadAllBytesAsync(previouslyRemoved, ct);
                await CrashExecutionAsync(fault, "collection-execution-after-unit-receipt", changed.Apply,
                    temp.FullName, ct);
                Require(!File.Exists(previouslyRemoved), "The native fixture stopped before its committed prefix.");
                await File.WriteAllBytesAsync(previouslyRemoved, originalBytes, ct);
                await RunCommandRejectedAsync(cli,
                    [.. changed.Prefix, "execution", "resume", changed.Operation, "--offline"], ct);
                Require(changed.Units.All(static unit => File.Exists(unit.Blob)),
                    "Recovery removed a republished or pending blob.");
                using JsonDocument abandoned = JsonDocument.Parse(await RunCommandExpectAsync(cli,
                    [.. changed.Prefix, "execution", "abandon", changed.Operation, "--offline"], expectSuccess: true,
                    ct));
                Require(abandoned.RootElement.GetProperty("state").GetString() == "Abandoned" &&
                        abandoned.RootElement.GetProperty("completedUnits").GetInt32() == 1,
                    "The partial abandonment receipt lost progress.");
                await changed.KeptStore.PinAsync("fence-cleared", changed.Kept.Id, ct);
            }

            Console.WriteLine(
                "Workspace collection execution, scoped deletion, protection, replay and restart recovery passed.");

            async Task<Fixture> FixtureAsync(int count, bool multiple, string name)
            {
                string root =
                    BuildTreeOwnership.CanonicalPath(Directory.CreateDirectory(Path.Combine(temp.FullName, name))
                        .FullName);
                WorkspaceCatalog catalog = new(Path.Combine(root, "catalog"));
                TenantId tenant = new(Guid.NewGuid());
                PrincipalId owner = new(Guid.NewGuid());
                WorkspaceId workspace =
                    (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "execution fixture", ct)).Descriptor.Id;
                List<NativeUnit> units = [];
                string firstPath = Path.Combine(root, "documents-0");
                (DocumentStore first, WorkspaceStorageDomain firstDomain) = await CreateStoreAsync(firstPath, 1);
                string secondPath = Path.Combine(root, "documents-1");
                DocumentStore second = multiple ? (await CreateStoreAsync(secondPath, 2)).Store : first;
                DocumentDescriptor kept = await PublishAsync(first, "protected", root);
                await first.PinAsync("keeper", kept.Id, ct);
                for (int i = 0; i < count; i++)
                {
                    bool useSecond = multiple && i % 2 == 1;
                    DocumentStore store = useSecond ? second : first;
                    string path = useSecond ? secondPath : firstPath;
                    if (multiple && i == count - 1)
                    {
                        byte[] bytes = [73, 21, 54, 29];
                        string orphan = Path.Combine(path, "blobs", Convert.ToHexStringLower(SHA256.HashData(bytes)));
                        await File.WriteAllBytesAsync(orphan, bytes, ct);
                        units.Add(new(store, null, orphan));
                    }
                    else
                    {
                        DocumentDescriptor document =
                            await PublishAsync(store, FormattableString.Invariant($"collect-{i}"), root);
                        units.Add(new(store, document, Path.Combine(path, "blobs", document.Blob.Value)));
                    }
                }

                catalog.UpgradeRetention(ct);
                List<DocumentDescriptor> protectedDocuments = [];
                if (name == "positive")
                {
                    RetentionScope scope = new(workspace, new(multiple ? 3 : 2));
                    DocumentDescriptor workspacePin = await PublishAsync(first, "workspace-pin", root);
                    RetentionMutationReceipt pinned = await catalog.AddRetentionPinAsync(new(scope, new(Guid.NewGuid()),
                        new(Guid.NewGuid()),
                        owner, Subject(workspacePin), "execution fixture pin"), ct);
                    Require(pinned.State == RetentionObligationState.Effective,
                        "The fixture Workspace pin did not become effective.");
                    protectedDocuments.Add(workspacePin);
                    foreach (TimeSpan ttl in new[] { TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(1) })
                    {
                        DocumentDescriptor leased = await PublishAsync(first,
                            FormattableString.Invariant($"lease-{ttl.Ticks}"), root);
                        RetentionMutationReceipt lease = await catalog.AcquireRetentionLeaseAsync(new(scope,
                            new(Guid.NewGuid()), new(Guid.NewGuid()),
                            owner, Subject(leased), "execution fixture lease", ttl), ct: ct);
                        Require(lease.State == RetentionObligationState.Effective,
                            "The fixture Workspace lease did not become effective.");
                        protectedDocuments.Add(leased);
                    }
                }

                catalog.UpgradeCollection(ct);

                RetentionSubject Subject(DocumentDescriptor document) => new(new(firstDomain.Id,
                    Storage.Documents.Workspaces.Graph.ResourceKind.Document, document.Id.Value));

                string[] prefix = ["workspace", "--catalog", catalog.DirectoryPath, "gc"];
                bool migrateReviewedCatalog = name == "positive";
                if (!migrateReviewedCatalog)
                {
                    await RunCommandAsync(cli, [.. prefix, "execution", "migrate", "--offline"], ct);
                }

                string plan = Path.Combine(root, "review.capnp");
                string workspaceText = workspace.Value.ToString("D");
                using JsonDocument published = JsonDocument.Parse(await RunCommandExpectAsync(cli, [
                    .. prefix, "plan", workspaceText, plan,
                    "--operation", GuidText(), "--offline", "--max-resources", "20000"
                ], expectSuccess: true, ct));
                string sha = published.RootElement.GetProperty("sha256").GetString()!;
                await RunCommandAsync(cli, [
                    .. prefix, "approve", plan, "--plan-sha", sha, "--operation", GuidText(),
                    "--principal", owner.Value.ToString("D")
                ], ct);
                if (migrateReviewedCatalog)
                {
                    await RunCommandAsync(cli, [.. prefix, "execution", "migrate", "--offline"], ct);
                }

                string operation = GuidText();
                return new(prefix, [.. prefix, "apply", plan, "--plan-sha", sha, "--operation", operation, "--offline"],
                    operation, units, first, firstPath, kept, protectedDocuments);

                async Task<(DocumentStore Store, WorkspaceStorageDomain Domain)> CreateStoreAsync(string path,
                    long revision)
                {
                    DocumentStore store = await DocumentStore.OpenProductionStoreAsync(path, ct);
                    WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, path,
                        "document-catalog-2",
                        WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Dedicated, null);
                    _ = await catalog.RegisterAsync(Guid.NewGuid(), workspace, new(revision), new(Guid.NewGuid()),
                        domain, ct);
                    return (store, domain);
                }
            }

            async Task VerifyEffectsAsync(Fixture test)
            {
                foreach (NativeUnit unit in test.Units)
                {
                    Require(!File.Exists(unit.Blob), "An approved blob survived collection execution.");
                    if (unit.Document is { } document)
                    {
                        Require(await unit.Store.FindAsync(document.Id, ct) is null,
                            "An approved descriptor survived collection execution.");
                    }
                }

                foreach (DocumentDescriptor retained in test.AdditionallyProtected.Prepend(test.Kept))
                {
                    Require(await test.KeptStore.FindAsync(retained.Id, ct) == retained &&
                            File.Exists(Path.Combine(test.KeptStorePath, "blobs", retained.Blob.Value)),
                        "A retained document or blob was removed.");
                }
            }

            Task<DocumentDescriptor> PublishAsync(DocumentStore store, string target, string root) =>
                store.PublishAsync(new WorkflowDocument
                {
                    SchemaVersion = 2,
                    Contexts = { ["tree"] = new() { BuildDirectory = root, Mode = "adopt" } },
                    Nodes = [new() { Id = "compile", Kind = "invoke", Context = "tree", Target = target }]
                }, ct);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void VerifyReceipt(JsonDocument result, int count) =>
        Require(result.RootElement.GetProperty("state").GetString() == "Completed" &&
                result.RootElement.GetProperty("completedUnits").GetInt32() == count,
            "Collection did not return the exact terminal outcome.");

    private static async Task CrashExecutionAsync(string fault, string boundary, string[] arguments, string root,
        CancellationToken ct)
    {
        string marker = Path.Combine(root, "execution-marker");
        File.Delete(marker);
        ProcessStartInfo start = StartInfo(fault, arguments);
        start.Environment["CMAKEWORKFLOW_TEST_FAULT"] = boundary;
        start.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
        using Process process = Process.Start(start) ??
                                throw new InvalidOperationException("Could not start collection execution fault CLI.");
        try
        {
            await WaitForAsync(() => Task.FromResult(File.Exists(marker) || process.HasExited), ct);
            if (process.HasExited)
            {
                throw new InvalidOperationException(boundary + "\n" + await process.StandardError.ReadToEndAsync(ct) +
                                                    await process.StandardOutput.ReadToEndAsync(ct));
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private sealed record NativeUnit(DocumentStore Store, DocumentDescriptor? Document, string Blob);

    private sealed record Fixture(
        string[] Prefix,
        string[] Apply,
        string Operation,
        IReadOnlyList<NativeUnit> Units,
        DocumentStore KeptStore,
        string KeptStorePath,
        DocumentDescriptor Kept,
        IReadOnlyList<DocumentDescriptor> AdditionallyProtected);
}