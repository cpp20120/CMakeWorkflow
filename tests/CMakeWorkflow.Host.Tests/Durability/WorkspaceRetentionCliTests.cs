using System.Diagnostics;
using System.Text.Json;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyRetentionAuthorityAsync(string cli, string fault)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = timeout.Token;
        // macOS exposes /var and /tmp through symlinks; Workspace storage requires a physical path.
        DirectoryInfo temp = OperatingSystem.IsMacOS()
            ? Directory.CreateDirectory(Path.Combine("/private/tmp", "cmwf-rn-" + Guid.NewGuid().ToString("N")[..12]))
            : Directory.CreateTempSubdirectory("cmwf-retention-native-");
        try
        {
            string root = BuildTreeOwnership.CanonicalPath(temp.FullName);
            WorkspaceCatalog catalog = new(Path.Combine(root, "catalog"));
            TenantId tenant = new(Guid.NewGuid());
            PrincipalId owner = new(Guid.NewGuid());
            string principal = owner.Value.ToString("D");
            WorkspaceId first = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "pin workspace", ct))
                .Descriptor.Id;
            WorkspaceId second = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "lease workspace", ct))
                .Descriptor.Id;
            string firstId = first.Value.ToString("D");
            string secondId = second.Value.ToString("D");
            string storage = Path.Combine(root, "documents");
            DocumentStore store = await DocumentStore.OpenProductionStoreAsync(storage, ct);
            DocumentDescriptor target = await store.PublishAsync(new WorkflowDocument
            {
                SchemaVersion = 2,
                Contexts = { ["tree"] = new() { BuildDirectory = root, Mode = "adopt" } },
                Nodes = [new() { Id = "compile", Kind = "invoke", Context = "tree", Target = "compile" }]
            }, ct);
            WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, storage,
                "document-catalog-2",
                WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Shared,
                "native retention sharing");
            _ = await catalog.RegisterAsync(Guid.NewGuid(), first, new(1), new(Guid.NewGuid()), domain, ct);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), second, new(1), new(Guid.NewGuid()), domain, ct);
            string[] resource = [domain.Id.Value.ToString("D"), "Document", target.Id.Value];
            string[] prefix = ["workspace", "--catalog", catalog.DirectoryPath, "retention"];

            await RunCommandAsync(cli, [.. prefix, "migrate", "--offline"], ct);
            string policy = GuidText();
            string spec = Path.Combine(root, "policy.json");
            string plan = Path.Combine(root, "policy.capnp");
            await File.WriteAllTextAsync(spec,
                                     /*lang=json,strict*/
                                     """{"reason":"native fixture","rules":[{"family":"OperationEvidence","mode":"Indefinite"}]}""", ct);
            using JsonDocument planned = JsonDocument.Parse(await RunCommandExpectAsync(cli, [
                .. prefix, "policy", "plan", firstId, policy,
                spec, plan, "--workspace-revision", "2", "--revision", "0", "--operation", GuidText()
            ], expectSuccess: true, ct));
            string[] apply =
            [
                .. prefix, "policy", "apply", plan, "--plan-sha", planned.RootElement.GetProperty("sha256").GetString()!
            ];
            string approval = await RunCommandExpectAsync(cli, apply, expectSuccess: true, ct);
            Require(approval == await RunCommandExpectAsync(cli, apply, expectSuccess: true, ct),
                "Native policy replay changed its receipt.");
            await RunCommandAsync(cli, [
                .. prefix, "policy", "activate", firstId, policy, "1", "--expect-active", "0",
                "--workspace-revision", "2", "--operation", GuidText()
            ], ct);

            string retained = GuidText();
            string lease = GuidText();
            await RunCommandAsync(cli, AddPin(retained, GuidText()), ct);
            await RunCommandAsync(cli, [
                .. prefix, "lease", "acquire", secondId, .. resource, "--lease", lease, "--ttl", "00:00:00.001",
                "--owner", principal, "--workspace-revision", "2", "--operation", GuidText(), "--reason", "native lease"
            ], ct);
            await RunCommandAsync(cli, [
                .. prefix, "pin", "release", firstId, retained, "--owner", principal, "--revision", "1",
                "--workspace-revision", "2", "--operation", GuidText()
            ], ct);
            _ = await store.CollectAsync(ct);
            Require(await store.FindAsync(target.Id, ct) is not null,
                "Releasing one Workspace pin or elapsed TTL let a collector drop the shared target.");
            using JsonDocument evaluated = JsonDocument.Parse(await RunCommandExpectAsync(cli, [
                .. prefix, "evaluate", secondId,
                "--resource", .. resource, "--offline", "--workspace", firstId
            ], expectSuccess: true, ct));
            JsonElement evaluation = evaluated.RootElement.GetProperty("evaluation");
            Require(evaluation.GetProperty("generation").ValueKind == JsonValueKind.String &&
                    evaluation.GetProperty("reachability").GetProperty("explanation").GetProperty("classification")
                        .GetString() == "Retained" &&
                    evaluation.GetProperty("leases").EnumerateArray().Any(static item =>
                        item.GetProperty("expiration").GetString() == "Elapsed") &&
                    !evaluation.GetProperty("reachability").GetProperty("complete").GetBoolean(),
                "Shared native lease and authority gaps were not composed in the coordinated evaluation.");

            foreach (string boundary in new[]
                     {
                         "retention-before-intent", "retention-before-authority-commit", "retention-after-intent",
                         "retention-before-enforcement", "retention-after-enforcement", "retention-before-finalization",
                         "retention-after-receipt",
                         "retention-after-finalization"
                     })
            {
                string pin = GuidText();
                string operation = GuidText();
                string[] add = AddPin(pin, operation);
                await CrashAsync(boundary, add);
                if (boundary is "retention-before-intent" or "retention-before-authority-commit")
                {
                    await RunCommandRejectedAsync(cli, [.. prefix, "mutation", "inspect", firstId, operation], ct);
                    await RunCommandAsync(cli, add, ct);
                }
                else
                {
                    string reconcile = await RunCommandExpectAsync(cli, [.. prefix, "reconcile", firstId, operation],
                        expectSuccess: true, ct);
                    Require(reconcile == await RunCommandExpectAsync(cli, add, expectSuccess: true, ct),
                        "Interrupted native hold did not replay its receipt.");
                }
            }

            string renewal = GuidText();
            string[] renew =
            [
                .. prefix, "lease", "renew", secondId, lease, "--ttl", "00:03:00", "--owner", principal, "--revision",
                "1",
                "--workspace-revision", "2", "--operation", renewal
            ];
            await CrashAsync("retention-after-enforcement", renew);
            await RunCommandAsync(cli, [.. prefix, "reconcile", secondId, renewal], ct);
            string release = GuidText();
            string[] releaseLease =
            [
                .. prefix, "lease", "release", secondId, lease, "--owner", principal, "--revision", "2",
                "--workspace-revision", "2", "--operation", release
            ];
            await CrashAsync("retention-after-enforcement", releaseLease);
            await RunCommandAsync(cli, [.. prefix, "reconcile", secondId, release], ct);
            _ = await store.CollectAsync(ct);
            Require(await store.FindAsync(target.Id, ct) is not null,
                "Release reconciliation revoked independent Workspace protection.");
            Console.WriteLine(
                "Native Workspace retention policies, shared holds, expired leases, interruption and reconciliation passed.");

            string[] AddPin(string pin, string operation) =>
            [
                .. prefix, "pin", "add", firstId, .. resource, "--pin", pin, "--owner", principal,
                "--workspace-revision", "2", "--operation", operation, "--reason", "native pin"
            ];

            async Task CrashAsync(string boundary, string[] arguments)
            {
                string marker = Path.Combine(root, "marker");
                File.Delete(marker);
                ProcessStartInfo start = StartInfo(fault, arguments);
                start.Environment["CMAKEWORKFLOW_TEST_FAULT"] = boundary;
                start.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
                using Process process = Process.Start(start) ??
                                        throw new InvalidOperationException("Could not start retention fault CLI.");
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

    private static string GuidText() => Guid.NewGuid().ToString("D");
}