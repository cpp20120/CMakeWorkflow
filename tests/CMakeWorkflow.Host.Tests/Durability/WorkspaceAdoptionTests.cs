using System.Diagnostics;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyWorkspaceAdoptionAsync(string cli, string faultCli, string? epoch9)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
        CancellationToken ct = timeout.Token;
        string parent =
            BuildTreeOwnership.CanonicalPath(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath());
        string root = Directory.CreateDirectory(Path.Combine(parent, "cmwf-w-" + Guid.NewGuid().ToString("N")[..12]))
            .FullName;
        try
        {
            foreach (int epoch in epoch9 is null ? new[] { 11, 12, 13 } : [9, 10, 11, 12, 13])
            {
                string prefix = Directory.CreateDirectory(Path.Combine(root, "epoch-" + epoch)).FullName;
                string deployment = Directory.CreateDirectory(Path.Combine(prefix, "deployment")).FullName;
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(deployment,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }

                string catalog = Path.Combine(prefix, "catalog");
                string planPath = Path.Combine(prefix, "adopt.capnp");
                string archive = epoch < 11 ? epoch9! : cli;
                string marker = Path.Combine(prefix, "interrupt");
                string tenant = Guid.NewGuid().ToString("D");
                string owner = Guid.NewGuid().ToString("D");
                string create = Guid.NewGuid().ToString("D");
                string sharedTooling = Path.Combine(prefix, "shared-tooling");
                string sharedState = Path.Combine(sharedTooling, "state");
                if (epoch == 13)
                {
                    _ = Directory.CreateDirectory(sharedState);
                    await File.WriteAllTextAsync(Path.Combine(sharedState, "host-id"), Guid.NewGuid().ToString("N"),
                        ct);
                }

                ProcessStartInfo Info(string program, string[] arguments)
                {
                    ProcessStartInfo start = StartInfo(program, arguments);
                    ConfigureEnvironment(start, prefix, deployment);
                    _ = start.Environment.Remove("CMAKEWORKFLOW_TEST_FAULT");
                    _ = start.Environment.Remove("CMAKEWORKFLOW_TEST_NODE");
                    _ = start.Environment.Remove("CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS");
                    _ = start.Environment.Remove("CMAKEWORKFLOW_INCREMENTAL_DISPATCH");
                    if (epoch == 12)
                    {
                        start.Environment["CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS"] = "1";
                    }

                    if (epoch == 13)
                    {
                        start.Environment["CMAKEWORKFLOW_INCREMENTAL_DISPATCH"] = "1";
                        start.Environment["CMAKEWORKFLOW_TOOL_STORE"] = sharedTooling;
                        start.Environment["CMAKEWORKFLOW_STATE_DIR"] = sharedState;
                    }

                    return start;
                }

                async Task<string> Run(string program, string[] arguments, bool success = true)
                {
                    using Process process = Process.Start(Info(program, arguments)) ??
                                            throw new InvalidOperationException("Could not start Workspace command.");
                    Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
                    Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
                    await process.WaitForExitAsync(ct);
                    string output = await stdout;
                    Require(process.ExitCode == 0 == success,
                        string.Join(' ', arguments) + "\n" + await stderr + output);
                    return output;
                }

                string[] Workspace(params string[] args) => ["workspace", "--catalog", catalog, .. args];
                string[] createArgs =
                    ["create", "historical", "--tenant", tenant, "--owner", owner, "--operation", create];
                _ = await Run(archive, ["workflow", "init-binary", deployment]);
                string build = Path.Combine(deployment, "build");
                string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
                await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
                await File.WriteAllTextAsync(Path.Combine(deployment, "CMakeLists.txt"), """
                    cmake_minimum_required(VERSION 3.26)
                    project(workspace_authority NONE)
                    add_custom_target(effect COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/effect.cmake")
                    """, ct);
                await File.WriteAllTextAsync(Path.Combine(deployment, "effect.cmake"), """
                    file(APPEND "${CMAKE_CURRENT_LIST_DIR}/effects.txt" "once\n")
                    """, ct);
                _ = await Run("cmake", ["-S", deployment, "-B", build, "-G", "Ninja"]);
                WorkflowDocument workflow = new()
                {
                    SchemaVersion = 2,
                    Contexts = { ["tree"] = new() { BuildDirectory = build, Mode = "adopt" } },
                    Nodes = [new() { Id = "effect", Kind = "invoke", Context = "tree", Target = "effect" }]
                };
                byte[] frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(workflow)));
                string source = Path.Combine(deployment, "workflow.capnp");
                await File.WriteAllBytesAsync(source, frame, ct);
                string[] run =
                [
                    "workflow", "run-binary", deployment, source, Sha256(frame), "workspace-fixed-request",
                    Path.Combine(deployment, "run")
                ];
                string operation = (await Run(archive, run)).Trim();
                Require(operation.Length == 32, "Fixture lacks an execution operation ID.");
                if (epoch == 10)
                {
                    string upgrade = Path.Combine(prefix, "upgrade.capnp");
                    _ = await Run(cli, ["workflow", "storage", "plan", deployment, upgrade, "--offline"]);
                    string upgradeSha = Sha256(await File.ReadAllBytesAsync(upgrade, ct));
                    _ = await Run(cli,
                    [
                        "workflow", "storage", "apply", deployment, upgrade, upgradeSha, Path.Combine(prefix, "backup"),
                        "--offline"
                    ]);
                }

                WorkflowStorageFormats before = await WorkflowStorageFormats.InspectAsync(deployment, ct);
                Require(before.OperationLedgerFormat == FormattableString.Invariant($"binary-{epoch}"),
                    "Fixture has the wrong historical epoch.");
                byte[] ledger = await File.ReadAllBytesAsync(before.OperationLedger, ct);
                string documents = Path.Combine(before.DocumentStore, "documents.sqlite");
                byte[] evidence = await File.ReadAllBytesAsync(documents, ct);
                using JsonDocument created = JsonDocument.Parse(await Run(cli, Workspace(createArgs)));
                string id = created.RootElement.GetProperty("workspace").GetProperty("id").GetString()!;

                async Task<string> PlanAsync()
                {
                    using JsonDocument plan = JsonDocument.Parse(await Run(cli, Workspace("adopt", "plan", id,
                        deployment, planPath,
                        "--operation", Guid.NewGuid().ToString("D"), "--offline")));
                    Require(plan.RootElement.GetProperty("ledgerEpoch").GetInt32() == epoch,
                        "Plan misreported the native execution epoch.");
                    if (epoch == 13)
                    {
                        JsonElement roots = plan.RootElement.GetProperty("observedExternalRoots");
                        Require(roots.EnumerateArray().Any(root => root.GetString() == sharedTooling) &&
                                roots.EnumerateArray().Any(root =>
                                    root.GetString() == Path.Combine(sharedState, "host-id")),
                            "Adoption omitted a nested external companion from its inventory.");
                        Require(
                            plan.RootElement.GetProperty("bindings").EnumerateArray().All(binding =>
                                binding.GetProperty("location").GetString() != sharedTooling),
                            "Adoption claimed a user-wide tooling root as dedicated.");
                    }

                    return plan.RootElement.GetProperty("planSha256").GetString()!;
                }

                string approval = await PlanAsync();
                string[] apply = Workspace("adopt", "apply", planPath, "--plan-sha", approval, "--offline");
                _ = await Run(cli,
                    Workspace("adopt", "apply", planPath, "--plan-sha", new string('0', 64), "--offline"),
                    success: false);
                string stale = Path.Combine(deployment, "stale.txt");
                await File.WriteAllTextAsync(stale, "changed after approval", ct);
                _ = await Run(cli, apply, success: false);
                File.Delete(stale);

                int expectedRevision = 2;
                if (epoch == 12)
                {
                    string hostIdentity = Path.Combine(prefix, "host-id");
                    await File.WriteAllTextAsync(hostIdentity, Guid.NewGuid().ToString("N"), ct);
                    _ = await Run(cli, Workspace("storage", "probe", "EnvironmentState", hostIdentity, "--offline"));
                    _ = await Run(cli, Workspace("storage", "register", id, "1", Guid.NewGuid().ToString("D"),
                        Guid.NewGuid().ToString("D"), "EnvironmentState", hostIdentity, "host-id-v1", "Provenance",
                        tenant, owner, "Dedicated", Guid.NewGuid().ToString("D"), "--offline"));
                    _ = await Run(cli, apply, success: false);
                    File.Delete(planPath);
                    approval = await PlanAsync();
                    apply = Workspace("adopt", "apply", planPath, "--plan-sha", approval, "--offline");
                    expectedRevision = 3;
                }

                if (epoch == 11)
                {
                    string foreign = Path.Combine(prefix, "foreign-catalog");
                    _ = await Run(cli, ["workspace", "--catalog", foreign, .. createArgs]);
                    _ = await Run(cli, ["workspace", "--catalog", foreign, .. apply[3..]], success: false);

                    foreach (string boundary in new[]
                             {
                                 "workspace-before-publication", "workspace-after-publication",
                                 "workspace-before-commit", "workspace-after-commit"
                             })
                    {
                        await CrashAtAsync(boundary);
                        using JsonDocument status = JsonDocument.Parse(await Run(cli, Workspace("inspect", id)));
                        Require(status.RootElement.GetProperty("revision").GetInt32() ==
                                (boundary == "workspace-after-commit" ? 2 : 1),
                            "Interrupted adoption exposed a partial revision.");
                    }

                    // Receipt recovery must work even when the approved inventory is subsequently stale.
                    await File.WriteAllTextAsync(stale, "after commit", ct);
                }

                string receipt = await Run(cli, apply);
                Require(receipt == await Run(cli, apply), "Identical approved adoption changed its receipt.");
                using JsonDocument committed = JsonDocument.Parse(receipt);
                Require(
                    committed.RootElement.GetProperty("workspace").GetProperty("revision").GetInt32() ==
                    expectedRevision,
                    "Adoption did not advance exactly one Workspace revision.");
                _ = await Run(cli, Workspace("verify", id));
                _ = await Run(cli, Workspace("storage", "list", id));
                using JsonDocument inspection =
                    JsonDocument.Parse(await Run(cli, Workspace("graph", "inspect", id, "--offline")));
                JsonElement graph = inspection.RootElement.GetProperty("graph");
                Require(graph.GetProperty("consistency").GetString() == "Offline" &&
                        graph.GetProperty("resources").EnumerateArray().Any(item =>
                            item.GetProperty("kind").GetString() == "Operation" &&
                            item.GetProperty("nativeId").GetString() == operation) &&
                        HasReference(graph, "admitted-input", "Resolved"),
                    "The reference graph did not resolve historical execution identity and admitted input: " + graph);
                _ = await Run(cli, Workspace("retention", "migrate", "--offline"));
                using JsonDocument retention =
                    JsonDocument.Parse(await Run(cli, Workspace("retention", "roots", id, "--offline")));
                JsonElement roots = retention.RootElement.GetProperty("roots");
                Require(roots.EnumerateArray().Any(item =>
                        item.GetProperty("root").GetProperty("kind").GetString() == "OperationAdmission" &&
                        item.GetProperty("root").GetProperty("evidence").GetProperty("nativeId").GetString() ==
                        operation &&
                        item.GetProperty("resolution").GetString() == "Resolved"),
                    "Retention inspection lost native admission authority: " + roots);
                if (epoch == 13)
                {
                    Require(roots.EnumerateArray().Any(item =>
                            item.GetProperty("root").GetProperty("target").GetProperty("kind").GetString() ==
                            "DispatchReceipt" &&
                            item.GetProperty("root").GetProperty("protection").GetString() == "Recovery" &&
                            item.GetProperty("resolution").GetString() == "Resolved"),
                        "Epoch 13 lost its native receipt recovery roots: " + retention.RootElement);
                }

                byte[] currentLedger = await File.ReadAllBytesAsync(before.OperationLedger, ct);
                byte[] currentEvidence = await File.ReadAllBytesAsync(documents, ct);
                Require(
                    ledger.AsSpan().SequenceEqual(currentLedger) && evidence.AsSpan().SequenceEqual(currentEvidence),
                    "Adoption changed the execution ledger or document catalog bytes.");
                Require((await Run(cli, run)).Trim() == operation,
                    "Adoption changed the existing execution operation identity.");
                await RequireEffectRecordsAsync(Path.Combine(deployment, "effects.txt"), "After Workspace adoption",
                    ["once"], ct);
                Console.WriteLine(
                    FormattableString.Invariant(
                        $"Workspace adoption preserved epoch {epoch} and exact execution replay."));

                async Task CrashAtAsync(string boundary)
                {
                    File.Delete(marker);
                    ProcessStartInfo start = Info(faultCli, apply);
                    start.Environment["CMAKEWORKFLOW_TEST_FAULT"] = boundary;
                    start.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
                    using Process process = Process.Start(start) ??
                                            throw new InvalidOperationException("Could not start Workspace fault CLI.");
                    try
                    {
                        while (!File.Exists(marker) && !process.HasExited)
                        {
                            await Task.Delay(25, ct);
                        }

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
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}