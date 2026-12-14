using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Client;
using CMakeWorkflow.Contracts.Workspaces;
using System.Diagnostics;
using System.Text.Json;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyWorkspaceLifecycleAsync(string cli, string? faultCli, bool measure = false)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
        CancellationToken ct = timeout.Token;
        DirectoryInfo temp = OperatingSystem.IsMacOS()
            ? Directory.CreateDirectory(Path.Combine("/private/tmp", "cmwf-wl-" + Guid.NewGuid().ToString("N")[..12]))
            : Directory.CreateTempSubdirectory("cmwf-workspace-lifecycle-");
        try
        {
            string root = BuildTreeOwnership.CanonicalPath(temp.FullName);
            WorkspaceCatalog catalog = new(Path.Combine(root, "catalog"));
            TenantId tenant = new(Guid.NewGuid());
            PrincipalId owner = new(Guid.NewGuid());
            WorkspaceDescriptor workspace =
                (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "archived workspace", ct)).Descriptor;
            WorkspaceDescriptor unrelated =
                (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "unrelated", ct)).Descriptor;
            string[] storage = [Path.Combine(root, "documents-0"), Path.Combine(root, "documents-1")];
            List<DocumentDescriptor> documents = [];
            foreach (string path in storage)
            {
                DocumentStore store = await DocumentStore.OpenProductionStoreAsync(path, ct);
                DocumentDescriptor doc = await store.PublishAsync(new WorkflowDocument
                {
                    SchemaVersion = 2,
                    Contexts = { ["tree"] = new() { BuildDirectory = root, Mode = "adopt" } },
                    Nodes =
                    [
                        new() { Id = "compile", Kind = "invoke", Context = "tree", Target = Path.GetFileName(path) }
                    ]
                }, ct);
                await store.PinAsync("native-archive-retention", doc.Id, ct);
                documents.Add(doc);
                WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, path,
                    "document-catalog-2",
                    WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Dedicated, null);
                workspace = (await catalog.RegisterAsync(Guid.NewGuid(), workspace.Id, workspace.Revision,
                    new(Guid.NewGuid()), domain, ct)).Descriptor;
            }

            const int measurementBlobs = 2_000;
            if (measure)
            {
                for (int i = 0; i < measurementBlobs; i++)
                {
                    byte[] blob = new byte[128];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(blob, i);
                    string name = Sha256(blob);
                    await File.WriteAllBytesAsync(Path.Combine(storage[i % storage.Length], "blobs", name), blob, ct);
                }
            }

            catalog.UpgradeRetention(ct);
            catalog.UpgradeCollection(ct);
            catalog.UpgradeCollectionExecution(ct);
            string[] prefix = ["workspace", "--catalog", catalog.DirectoryPath];
            await RunCommandAsync(cli, [.. prefix, "lifecycle", "migrate", "--offline"], ct);
            string workspaceId = workspace.Id.Value.ToString("D");
            string archive = Path.Combine(root, "archive");
            string archivePlan = Path.Combine(root, "archive.capnp");
            string archiveOperation = GuidText();
            await RunCommandRejectedAsync(cli, [
                .. prefix, "archive", "plan", workspaceId, Path.Combine(storage[0], "nested"),
                archivePlan, "--operation", archiveOperation, "--offline"
            ], ct);
            string sha = await PlanAsync([
                .. prefix, "archive", "plan", workspaceId, archive, archivePlan, "--operation", archiveOperation,
                "--offline"
            ]);
            string[] publish = Apply("archive", archivePlan, sha, archiveOperation);
            long start = Stopwatch.GetTimestamp();
            if (faultCli is not null)
            {
                foreach (string boundary in new[]
                         {
                             "after-intent", "after-stage", "after-copy", "before-archive-publish",
                             "after-archive-publish",
                             "before-receipt", "after-receipt"
                         })
                {
                    await CrashAsync(faultCli, "workspace-lifecycle-" + boundary, publish);
                }
            }

            string archiveReceipt = await RunCommandExpectAsync(cli, publish, expectSuccess: true, ct);
            TimeSpan publication = Stopwatch.GetElapsedTime(start);
            Require(archiveReceipt == await RunCommandExpectAsync(cli, publish, expectSuccess: true, ct),
                "Archive publication did not replay its receipt.");
            await RunCommandAsync(cli, [.. prefix, "archive", "verify", archive, "--archive-sha", sha], ct);

            string retirePlan = Path.Combine(root, "retire.capnp");
            string retireOperation = GuidText();
            string retireSha = await PlanAsync([
                .. prefix, "retirement", "plan", archive, retirePlan, "--archive-sha", sha,
                "--operation", retireOperation, "--offline"
            ]);
            string[] retire = Apply("retirement", retirePlan, retireSha, retireOperation);
            if (faultCli is not null)
            {
                await CrashAsync(faultCli, "workspace-lifecycle-before-receipt", retire);
            }

            await RunCommandAsync(cli, retire, ct);
            WorkspaceLifecycleStatus retired = catalog.InspectLifecycle(workspace.Id);
            Require(
                retired.State == WorkspaceLifecycleState.Retired &&
                retired.Workspace.Revision.Value == workspace.Revision.Value + 1,
                "Retirement lost the original descriptor or monotonic revision.");
            for (int i = 0; i < storage.Length; i++)
            {
                DocumentStore store = await DocumentStore.OpenProductionStoreAsync(storage[i], ct);
                Require(await store.FindAsync(documents[i].Id, ct) == documents[i],
                    "Retirement changed the original native descriptor.");
                Directory.Move(storage[i], storage[i] + "-saved");
            }

            string restorePlan = Path.Combine(root, "restore.capnp");
            string restoreOperation = GuidText();
            string restoreSha = await PlanAsync([
                .. prefix, "restore", "plan", archive, restorePlan, "--archive-sha", sha,
                "--operation", restoreOperation, "--offline"
            ]);
            string[] restore = Apply("restore", restorePlan, restoreSha, restoreOperation);
            _ = Directory.CreateDirectory(storage[0]);
            string unexpected = Path.Combine(storage[0], "later-work.txt");
            await File.WriteAllTextAsync(unexpected, "later work", ct);
            await RunCommandRejectedAsync(cli, restore, ct);
            Require(await File.ReadAllTextAsync(unexpected, ct) == "later work",
                "Divergent destination content was modified.");
            File.Delete(unexpected);
            Directory.Delete(storage[0]);

            start = Stopwatch.GetTimestamp();
            if (faultCli is not null)
            {
                await CrashAsync(faultCli, "workspace-lifecycle-after-intent", restore);
                await CrashAsync(faultCli, "workspace-lifecycle-after-restore-checkpoints", restore);
                await CrashAsync(faultCli, "workspace-lifecycle-after-root-publish", restore);
                Require(
                    storage.Count(Directory.Exists) == 1 && catalog.InspectLifecycle(workspace.Id).PendingOperation ==
                    new Guid(restoreOperation),
                    "A partial restore was reported as published Workspace authority.");
                string[] resume = [.. prefix, "restore", "resume", restoreOperation, "--offline"];
                await CrashAsync(faultCli, "workspace-lifecycle-after-restore-verification", resume);
                await CrashAsync(faultCli, "workspace-lifecycle-before-receipt", resume);
                await CrashAsync(faultCli, "workspace-lifecycle-after-receipt", resume);
                await RunCommandAsync(cli, resume, ct);
            }

            string restoredReceipt = await RunCommandExpectAsync(cli, restore, expectSuccess: true, ct);
            TimeSpan restoration = Stopwatch.GetElapsedTime(start);
            WorkspaceLifecycleStatus restored = catalog.InspectLifecycle(workspace.Id);
            Require(restored.Workspace == (workspace with { Revision = new(workspace.Revision.Value + 2) }) &&
                    restored.State == WorkspaceLifecycleState.Active && catalog.Inspect(unrelated.Id) == unrelated,
                "Restore changed the original or unrelated Workspace authority.");
            for (int i = 0; i < storage.Length; i++)
            {
                DocumentStore store = await DocumentStore.OpenProductionStoreAsync(storage[i], ct);
                Require(await store.FindAsync(documents[i].Id, ct) == documents[i],
                    "Restore changed native document identity.");
            }

            await catalog.VerifyAsync(workspace.Id, ct);
            _ = await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "later unrelated", ct);
            Require(restoredReceipt == await RunCommandExpectAsync(cli, restore, expectSuccess: true, ct),
                "Exact restore replay changed its receipt.");
            long archiveBytes = Directory.EnumerateFiles(archive, "*", SearchOption.AllDirectories)
                .Sum(static file => new FileInfo(file).Length);
            string payload = Directory.EnumerateFiles(Path.Combine(archive, "root-0", "blobs")).First();
            await File.WriteAllTextAsync(payload, "changed", ct);
            await RunCommandRejectedAsync(cli, [.. prefix, "archive", "verify", archive, "--archive-sha", sha], ct);
            if (!measure)
            {
                await VerifyAdoptedLifecycleAsync(cli, catalog, tenant, owner, root, ct);
                await VerifyWorkspaceLifecycleRpcAsync(cli, catalog, restored.Workspace, root, ct);
            }

            Console.WriteLine(FormattableString.Invariant(
                $"Workspace lifecycle passed. extra_blobs={(measure ? measurementBlobs : 0)} archive_bytes={archiveBytes} two_store_archive_ms={publication.TotalMilliseconds:F2} two_store_restore_ms={restoration.TotalMilliseconds:F2}"));

            async Task<string> PlanAsync(string[] arguments)
            {
                using JsonDocument result =
                    JsonDocument.Parse(await RunCommandExpectAsync(cli, arguments, expectSuccess: true, ct));
                return result.RootElement.GetProperty("sha256").GetString()!;
            }

            string[] Apply(string kind, string file, string digest, string operation) =>
                [.. prefix, kind, "apply", file, "--plan-sha", digest, "--operation", operation, "--offline"];

            async Task CrashAsync(string executable, string boundary, string[] arguments)
            {
                string marker = Path.Combine(root, "lifecycle-marker");
                File.Delete(marker);
                ProcessStartInfo info = StartInfo(executable, arguments);
                info.Environment["CMAKEWORKFLOW_TEST_FAULT"] = boundary;
                info.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
                using Process process = Process.Start(info) ??
                                        throw new InvalidOperationException("Could not start lifecycle fault fixture.");
                try
                {
                    await WaitForAsync(() => Task.FromResult(File.Exists(marker) || process.HasExited), ct);
                    if (process.HasExited)
                    {
                        throw new InvalidOperationException(boundary + "\n" +
                                                            await process.StandardError.ReadToEndAsync(ct) +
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
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyWorkspaceLifecycleRpcAsync(string cli, WorkspaceCatalog catalog,
        WorkspaceDescriptor workspace, string root, CancellationToken ct)
    {
        const string catalogVariable = "CMAKEWORKFLOW_HOST_WORKSPACE_ADMIN_CATALOG";
        const string artifactVariable = "CMAKEWORKFLOW_HOST_WORKSPACE_ADMIN_ARTIFACT_ROOT";
        string? previousCatalog = Environment.GetEnvironmentVariable(catalogVariable);
        string? previousArtifact = Environment.GetEnvironmentVariable(artifactVariable);
        string artifacts = Directory.CreateDirectory(Path.Combine(root, "rpc-artifacts")).FullName;
        try
        {
            Environment.SetEnvironmentVariable(catalogVariable, null);
            Environment.SetEnvironmentVariable(artifactVariable, null);
            await using (CMakeWorkflowClient ordinary = await CMakeWorkflowClient.LaunchAsync(new(cli, root), ct))
            {
                Require(!ordinary.Host.Capabilities.Contains("workspace/lifecycle/apply"),
                    "Ordinary Host advertised admin authority.");
            }

            Environment.SetEnvironmentVariable(catalogVariable, catalog.DirectoryPath);
            Environment.SetEnvironmentVariable(artifactVariable, artifacts);
            await using CMakeWorkflowClient client = await CMakeWorkflowClient.LaunchAsync(new(cli, root), ct);
            Require((await client.Workspaces.ListAsync(ct)).Workspaces.Any(item => item.Id == workspace.Id.Value),
                "Configured Workspace list did not expose the original catalog.");
            WorkspaceStateView state = await client.Workspaces.InspectAsync(new(workspace.Id.Value), ct);
            Require(state.Workspace.Revision == workspace.Revision.Value && state.Storage.Length == 2,
                "RPC inspection changed native identity or bindings.");
            WorkspaceCapabilityView capabilities =
                await client.Workspaces.CapabilitiesAsync(new(workspace.Id.Value), ct);
            Require(capabilities.Domains.All(static item => item.CollectionSupported),
                "RPC capabilities lost native collection support.");

            Guid operation = Guid.NewGuid();
            WorkspaceArchivePlanRequest request = new(workspace.Id.Value, "archive", "archive.capnp", operation, true);
            await RefusedAsync(async () =>
            {
                _ = await client.Workspaces.PlanArchiveAsync(request with { OfflineConfirmed = false }, ct);
            });
            await RefusedAsync(async () =>
            {
                _ = await client.Workspaces.PlanArchiveAsync(request with { ArchiveName = "../outside" }, ct);
            });
            WorkspaceLifecyclePlanView plan = await client.Workspaces.PlanArchiveAsync(request, ct);
            WorkspaceLifecycleApplyRequest apply = new(WorkspaceLifecycleAction.Archive, plan.PlanName, plan.Sha256,
                operation, true);
            await RefusedAsync(async () =>
            {
                _ = await client.Workspaces.ApplyAsync(apply with { PlanSha256 = new string('0', 64) }, ct);
            });
            WorkspaceLifecycleReceiptView receipt = await client.Workspaces.ApplyAsync(apply, ct);
            Require(receipt == await client.Workspaces.ApplyAsync(apply, ct) &&
                    receipt == await client.Workspaces.ReceiptAsync(new(operation), ct) &&
                    receipt.ReceiptSha256 == catalog.InspectLifecycleReceipt(operation).ReceiptSha256,
                "RPC mutation did not replay the native receipt.");
            WorkspaceArchiveVerificationView verified =
                await client.Workspaces.VerifyArchiveAsync(new(plan.ArchiveName, plan.Sha256), ct);
            Require(verified.Workspace == workspace.Id.Value && verified.Roots == 2,
                "RPC archive verification changed scope.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(catalogVariable, previousCatalog);
            Environment.SetEnvironmentVariable(artifactVariable, previousArtifact);
        }

        static async Task RefusedAsync(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (StreamJsonRpc.RemoteInvocationException)
            {
                return;
            }

            throw new InvalidOperationException("Workspace RPC accepted an invalid administrative request.");
        }
    }

    private static async Task VerifyAdoptedLifecycleAsync(string cli, WorkspaceCatalog catalog, TenantId tenant,
        PrincipalId owner,
        string root, CancellationToken ct)
    {
        string deployment = Directory.CreateDirectory(Path.Combine(root, "deployment")).FullName;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(deployment, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        string externalState = Directory.CreateDirectory(Path.Combine(root, "external-state")).FullName;
        string hostIdentity = Path.Combine(externalState, "host-id");
        string nativeIdentity = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(hostIdentity, nativeIdentity, ct);
        _ = await RunAsync(["workflow", "init-binary", deployment]);
        WorkspaceDescriptor current =
            (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "adopted lifecycle", ct)).Descriptor;
        string workspace = current.Id.Value.ToString("D");
        string adoption = Path.Combine(root, "adopted.capnp");
        using (JsonDocument plan = JsonDocument.Parse(await RunAsync(Workspace("adopt", "plan", workspace, deployment,
                   adoption,
                   "--operation", GuidText(), "--offline"))))
        {
            _ = await RunAsync(Workspace("adopt", "apply", adoption, "--plan-sha",
                plan.RootElement.GetProperty("planSha256").GetString()!, "--offline"));
        }

        string companion = Path.Combine(root, "companion");
        _ = await DocumentStore.OpenProductionStoreAsync(companion, ct);
        WorkspaceStorageDomain extra = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, companion,
            "document-catalog-2",
            WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Dedicated, null);
        _ = await catalog.RegisterAsync(Guid.NewGuid(), current.Id, catalog.Inspect(current.Id).Revision,
            new(Guid.NewGuid()), extra, ct);
        WorkspaceStorageDomain state = new(new(Guid.NewGuid()), WorkspaceStorageKind.EnvironmentState, hostIdentity,
            "host-id-v1",
            WorkspaceStorageCapabilities.Provenance, tenant, owner, WorkspaceStorageMode.Dedicated, null);
        _ = await catalog.RegisterAsync(Guid.NewGuid(), current.Id, catalog.Inspect(current.Id).Revision,
            new(Guid.NewGuid()), state, ct);
        WorkflowStorageFormats original = await WorkflowStorageFormats.InspectAsync(deployment, ct);
        byte[] ledger = await File.ReadAllBytesAsync(original.OperationLedger, ct);

        string archive = Path.Combine(root, "deployment-archive");
        string archivePlan = Path.Combine(root, "deployment-archive.capnp");
        string archiveOperation = GuidText();
        string sha = await PublishPlanAsync(Workspace("archive", "plan", workspace, archive, archivePlan, "--operation",
            archiveOperation, "--offline"));
        _ = await RunAsync(Workspace("archive", "apply", archivePlan, "--plan-sha", sha, "--operation",
            archiveOperation, "--offline"));
        string retirement = Path.Combine(root, "deployment-retire.capnp");
        string retirementOperation = GuidText();
        string retireSha = await PublishPlanAsync(Workspace("retirement", "plan", archive, retirement, "--archive-sha",
            sha,
            "--operation", retirementOperation, "--offline"));
        _ = await RunAsync(Workspace("retirement", "apply", retirement, "--plan-sha", retireSha, "--operation",
            retirementOperation, "--offline"));
        try
        {
            using FileStream held = WorkspaceDeploymentLease.Open(deployment, exclusive: false);
            throw new UnreachableException("Retired deployment admitted a native Host lease.");
        }
        catch (InvalidOperationException)
        {
        }

        Directory.Move(deployment, deployment + "-saved");
        Directory.Move(companion, companion + "-saved");
        File.Move(hostIdentity, hostIdentity + "-saved");
        string restore = Path.Combine(root, "deployment-restore.capnp");
        string restoreOperation = GuidText();
        string restoreSha = await PublishPlanAsync(Workspace("restore", "plan", archive, restore, "--archive-sha", sha,
            "--operation", restoreOperation, "--offline"));
        _ = await RunAsync(Workspace("restore", "apply", restore, "--plan-sha", restoreSha, "--operation",
            restoreOperation, "--offline"));
        byte[] restored = await File.ReadAllBytesAsync(original.OperationLedger, ct);
        Require(ledger.SequenceEqual(restored) && Directory.Exists(companion),
            "Adopted restore changed the ledger or omitted the companion.");
        Require(await File.ReadAllTextAsync(hostIdentity, ct) == nativeIdentity,
            "Adopted restore changed its external Host identity.");
        using FileStream available = WorkspaceDeploymentLease.Open(deployment, exclusive: false);

        string[] Workspace(params string[] args) => ["workspace", "--catalog", catalog.DirectoryPath, .. args];

        async Task<string> PublishPlanAsync(string[] args)
        {
            using JsonDocument document = JsonDocument.Parse(await RunAsync(args));
            return document.RootElement.GetProperty("sha256").GetString()!;
        }

        async Task<string> RunAsync(string[] args)
        {
            ProcessStartInfo info = StartInfo(cli, args);
            ConfigureEnvironment(info, root, deployment);
            info.Environment["CMAKEWORKFLOW_STATE_DIR"] = externalState;
            using Process process = Process.Start(info) ??
                                    throw new InvalidOperationException("Could not start adopted lifecycle command.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            string output = await stdout;
            Require(process.ExitCode == 0, string.Join(' ', args) + "\n" + await stderr + output);
            return output;
        }
    }
}