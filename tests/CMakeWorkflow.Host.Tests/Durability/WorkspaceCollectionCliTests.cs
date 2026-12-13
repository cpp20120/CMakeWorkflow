using System.Diagnostics;
using System.Text.Json;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyCollectionPlanningAsync(string cli, string? fault)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = timeout.Token;
        DirectoryInfo temp = OperatingSystem.IsMacOS()
            ? Directory.CreateDirectory(Path.Combine("/private/tmp", "cmwf-gc-" + Guid.NewGuid().ToString("N")[..12]))
            : Directory.CreateTempSubdirectory("cmwf-collection-native-");
        try
        {
            string root = BuildTreeOwnership.CanonicalPath(temp.FullName);
            WorkspaceCatalog catalog = new(Path.Combine(root, "catalog"));
            TenantId tenant = new(Guid.NewGuid());
            PrincipalId owner = new(Guid.NewGuid());
            WorkspaceId workspace = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "collection fixture", ct))
                .Descriptor.Id;
            string storage = Path.Combine(root, "documents");
            DocumentStore store = await DocumentStore.OpenProductionStoreAsync(storage, ct);
            DocumentDescriptor target = await PublishAsync("compile");
            DocumentDescriptor retained = await PublishAsync("retained");
            await store.PinAsync("native-retention", retained.Id, ct);
            WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, storage,
                "document-catalog-2",
                WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Dedicated, null);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), workspace, new(1), new(Guid.NewGuid()), domain, ct);
            catalog.UpgradeRetention(ct);
            DocumentDescriptor explicitlyPinned = await PublishAsync("workspace-pin");
            DocumentDescriptor leased = await PublishAsync("lease");
            DocumentDescriptor elapsed = await PublishAsync("elapsed-lease");
            RetentionScope retentionScope = new(workspace, new(2));
            RetentionMutationReceipt pinned = await catalog.AddRetentionPinAsync(new(retentionScope,
                new(Guid.NewGuid()), new(Guid.NewGuid()),
                owner, Subject(explicitlyPinned), "collection Workspace pin"), ct);
            RetentionMutationReceipt active = await catalog.AcquireRetentionLeaseAsync(new(retentionScope,
                new(Guid.NewGuid()), new(Guid.NewGuid()),
                owner, Subject(leased), "collection active lease", TimeSpan.FromHours(1)), ct: ct);
            RetentionMutationReceipt expired = await catalog.AcquireRetentionLeaseAsync(new(retentionScope,
                new(Guid.NewGuid()), new(Guid.NewGuid()),
                owner, Subject(elapsed), "collection expired lease", TimeSpan.FromMilliseconds(1)), ct: ct);
            Require(
                new[] { pinned, active, expired }.All(static item => item.State == RetentionObligationState.Effective),
                "Workspace native holds failed to establish production preconditions.");
            string workspaceId = workspace.Value.ToString("D");
            string domainId = domain.Id.Value.ToString("D");
            string[] prefix = ["workspace", "--catalog", catalog.DirectoryPath, "gc"];
            await RunCommandAsync(cli, [.. prefix, "migrate", "--offline"], ct);
            string destination = Path.Combine(root, "plan.capnp");
            string operation = GuidText();
            string[] publish =
            [
                .. prefix, "plan", workspaceId, destination, "--operation", operation, "--offline", "--domain", domainId
            ];
            string db = Path.Combine(storage, "documents.sqlite");
            byte[] baseline = await File.ReadAllBytesAsync(db, ct);
            long timingStart = Stopwatch.GetTimestamp();
            using JsonDocument planned =
                JsonDocument.Parse(await RunCommandExpectAsync(cli, publish, expectSuccess: true, ct));
            TimeSpan publication = Stopwatch.GetElapsedTime(timingStart);
            string sha = planned.RootElement.GetProperty("sha256").GetString()!;
            byte[] frame = await File.ReadAllBytesAsync(destination, ct);
            CollectionPlan plan = CollectionPlan.Decode(frame);
            Require(frame.SequenceEqual(plan.Encode()) && plan.Effects.Length == 1 &&
                    plan.Effects[0].Unit.Blob.NativeId == target.Blob.Value &&
                    plan.Effects[0].Unit.Descriptors.Single().NativeId == target.Id.Value,
                "The production planner did not prove exactly the unreferenced blob with its descriptor.");
            File.Delete(destination);
            await RunCommandAsync(cli, publish, ct);
            byte[] replayedFrame = await File.ReadAllBytesAsync(destination, ct);
            Require(frame.SequenceEqual(replayedFrame), "Publication replay changed the exact plan bytes.");
            await RunCommandRejectedAsync(cli, [.. publish, "--max-candidates", "1"], ct);
            await RunCommandRejectedAsync(cli,
            [
                .. prefix, "plan", workspaceId, Path.Combine(storage, "plan.capnp"), "--operation", GuidText(),
                "--offline"
            ], ct);
            await RunCommandRejectedAsync(cli, [
                .. prefix, "plan", workspaceId, Path.Combine(root, "limited.capnp"),
                "--operation", GuidText(), "--offline", "--max-candidates", "1"
            ], ct);

            string approvalOperation = GuidText();
            string[] approve =
            [
                .. prefix, "approve", destination, "--plan-sha", sha, "--operation", approvalOperation,
                "--principal", owner.Value.ToString("D")
            ];
            string[] verify = [.. prefix, "verify", destination, "--offline"];
            await RunCommandRejectedAsync(cli, verify, ct);
            await RunCommandRejectedAsync(cli, [
                .. prefix, "approve", destination, "--plan-sha", new string('0', 64), "--operation",
                GuidText(), "--principal", owner.Value.ToString("D")
            ], ct);
            timingStart = Stopwatch.GetTimestamp();
            string receipt = await RunCommandExpectAsync(cli, approve, expectSuccess: true, ct);
            TimeSpan approval = Stopwatch.GetElapsedTime(timingStart);
            Require(receipt == await RunCommandExpectAsync(cli, approve, expectSuccess: true, ct),
                "Approval replay changed its receipt.");
            await RunCommandRejectedAsync(cli, [.. approve[..^1], GuidText()], ct);
            timingStart = Stopwatch.GetTimestamp();
            await RunCommandAsync(cli, verify, ct);
            TimeSpan verification = Stopwatch.GetElapsedTime(timingStart);
            using (FileStream held = DeploymentStorageLease.Open(storage))
            using (JsonDocument blocked =
                   JsonDocument.Parse(await RunCommandExpectAsync(cli, verify, expectSuccess: false, ct)))
            {
                Require(blocked.RootElement.GetProperty("state").GetString() == "OfflineLeaseUnavailable",
                    "An active native writer lease did not block coordinated revalidation.");
            }

            using (DocumentSession mapped = await store.OpenAsync(target.Id, DocumentAccess.Mapped, ct: ct))
            using (JsonDocument blocked =
                   JsonDocument.Parse(await RunCommandExpectAsync(cli, verify, expectSuccess: false, ct)))
            {
                Require(blocked.RootElement.GetProperty("state").GetString() == "NativePreconditionsChanged",
                    "A mapped native reader did not invalidate the reviewed candidate.");
            }

            await RunCommandAsync(cli, [.. prefix, "status", workspaceId, sha], ct);

            string tampered = Path.Combine(root, "tampered.capnp");
            await File.WriteAllBytesAsync(tampered, frame[..^1], ct);
            await RunCommandRejectedAsync(cli, [.. prefix, "show", tampered], ct);

            if (fault is not null)
            {
                foreach (string phase in new[] { "collection-publication", "collection-approval" })
                {
                    foreach (string point in new[]
                                 { "before-evidence", "after-evidence", "before-commit", "after-commit" })
                    {
                        string id = GuidText();
                        string[] command = phase == "collection-publication"
                            ?
                            [
                                .. prefix, "plan", workspaceId, Path.Combine(root, id + ".capnp"), "--operation", id,
                                "--offline"
                            ]
                            :
                            [
                                .. prefix, "approve", destination, "--plan-sha", sha, "--operation", id, "--principal",
                                owner.Value.ToString("D")
                            ];
                        await CrashAsync(fault, phase + "-" + point, command);
                        await RunCommandAsync(cli, command, ct);
                        Require(
                            catalog.FindCollectionReceipt(new Guid(id))?.Principal.HasValue ==
                            (phase == "collection-approval"),
                            "Interrupted collection registry operation did not recover its receipt.");
                    }
                }
            }

            await RunCommandAsync(cli, verify, ct);
            byte[] current = await File.ReadAllBytesAsync(db, ct);
            Require(baseline.SequenceEqual(current) &&
                    await store.FindAsync(target.Id, ct) is not null &&
                    await store.FindAsync(retained.Id, ct) is not null,
                "Planning, publication, approval or verification changed the target store.");
            await store.PinAsync("post-review-hold", target.Id, ct);
            await RunCommandRejectedAsync(cli, verify, ct);
            Require(await store.FindAsync(target.Id, ct) is not null, "Revalidation changed the blob or descriptor.");
            Console.WriteLine(
                "Workspace GC planning, canonical review, receipt replay and obsolete-plan refusal passed.");
            Console.WriteLine(FormattableString.Invariant(
                $"publication_ms={publication.TotalMilliseconds:F2} approval_ms={approval.TotalMilliseconds:F2} verification_ms={verification.TotalMilliseconds:F2} plan_bytes={frame.Length}"));

            RetentionSubject Subject(DocumentDescriptor descriptor) =>
                new(new(domain.Id, Storage.Documents.Workspaces.Graph.ResourceKind.Document,
                    descriptor.Id.Value));

            Task<DocumentDescriptor> PublishAsync(string targetName) => store.PublishAsync(new WorkflowDocument
            {
                SchemaVersion = 2,
                Contexts = { ["tree"] = new() { BuildDirectory = root, Mode = "adopt" } },
                Nodes = [new() { Id = "compile", Kind = "invoke", Context = "tree", Target = targetName }]
            }, ct);

            async Task CrashAsync(string executable, string boundary, string[] arguments)
            {
                string marker = Path.Combine(root, "marker");
                File.Delete(marker);
                ProcessStartInfo start = StartInfo(executable, arguments);
                start.Environment["CMAKEWORKFLOW_TEST_FAULT"] = boundary;
                start.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
                using Process process = Process.Start(start) ??
                                        throw new InvalidOperationException("Could not start collection fault CLI.");
                try
                {
                    await WaitForAsync(() => Task.FromResult(File.Exists(marker) || process.HasExited), ct);
                    if (process.HasExited)
                    {
                        throw new InvalidOperationException(boundary + "\n" +
                                                            await process.StandardError.ReadToEndAsync(ct));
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
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}