using CMakeWorkflow.Execution.Persistence;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Host.Protocol;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.History.Storage;
using Microsoft.Data.Sqlite;
using StreamJsonRpc;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyDeploymentLifecycleAsync(string cli, string faultCli, string? historical,
        string? filesystemRoot, int sourceEpoch = 9, string? epoch11 = null, string? epoch12 = null,
        string? earlierEpoch13 = null)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(4));
        CancellationToken ct = timeout.Token;
        string parent =
            BuildTreeOwnership.CanonicalPath(filesystemRoot ??
                                             (OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath()));
        // The archived Host requires a Unix socket path of at most 100 UTF-8 bytes.
        string root = Directory.CreateDirectory(Path.Combine(parent, "cmwf-d-" + Guid.NewGuid().ToString("N")[..16]))
            .FullName;
        try
        {
            string workspace = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(workspace,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            string backup = Path.Combine(root, "backup");
            string marker = Path.Combine(root, "fault.marker");
            string original = historical ?? cli;
            string frame = Path.Combine(workspace, "workflow.capnp");
            string results = Path.Combine(workspace, "run");
            string effects = Path.Combine(workspace, "effects.txt");
            string sha = "";
            string? externalHistory = null;

            string[] Request(string id = "deployment-fixed-request", string? output = null) =>
                ["workflow", "run-binary", workspace, frame, sha, id, output ?? results];

            async Task<string> Command(string program, string[] args, bool success = true, string? failure = null,
                string? externalCache = null)
            {
                ProcessStartInfo start = StartInfo(program, args);
                ConfigureEnvironment(start, root, workspace);
                _ = start.Environment.Remove("CMAKEWORKFLOW_TEST_FAULT");
                if (historical is not null)
                {
                    _ = start.Environment.Remove("CMAKEWORKFLOW_INCREMENTAL_DISPATCH");
                    _ = start.Environment.Remove("CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS");
                    if (program == historical && sourceEpoch == 12)
                    {
                        start.Environment["CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS"] = "1";
                    }
                }

                if (externalCache is not null)
                {
                    start.Environment["CMAKEWORKFLOW_ARTIFACT_CAS"] = externalCache;
                }

                if (externalHistory is not null)
                {
                    start.Environment["CMAKEWORKFLOW_HISTORY_DB"] = externalHistory;
                }

                if (failure is not null)
                {
                    start.Environment["CMAKEWORKFLOW_TEST_FAILURE"] = failure;
                }

                using Process command =
                    Process.Start(start) ?? throw new InvalidOperationException("Missing CLI process.");
                Task<string> stdout = command.StandardOutput.ReadToEndAsync(ct);
                Task<string> stderr = command.StandardError.ReadToEndAsync(ct);
                await command.WaitForExitAsync(ct);
                Require(command.ExitCode == 0 == success, string.Join(' ', args) + "\n" + await stderr + await stdout);
                return await stdout;
            }

            _ = await Command(original, ["workflow", "init-binary", workspace]);
            string build = Path.Combine(workspace, "build");
            string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
            await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
            await File.WriteAllTextAsync(Path.Combine(workspace, "CMakeLists.txt"), """
                cmake_minimum_required(VERSION 3.26)
                project(deployment_lifecycle NONE)
                add_custom_target(effect COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/effect.cmake")
                """, ct);
            await File.WriteAllTextAsync(Path.Combine(workspace, "effect.cmake"), """
                file(APPEND "${CMAKE_CURRENT_LIST_DIR}/effects.txt" "once\n")
                """, ct);
            _ = await Command("cmake", ["-S", workspace, "-B", build, "-G", "Ninja"]);
            WorkflowDocument workflow = new()
            {
                SchemaVersion = 2,
                Contexts = { ["tree"] = new() { BuildDirectory = build, Mode = "adopt" } },
                Nodes = [new() { Id = "effect", Kind = "invoke", Context = "tree", Target = "effect" }]
            };
            byte[] bytes = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(workflow)));
            await File.WriteAllBytesAsync(frame, bytes, ct);
            sha = Sha256(bytes);
            string operation = (await Command(original, Request())).Trim();
            Require(operation.Length == 32, "Deployment executable did not produce an operation ID.");
            await RequireEffectRecordsAsync(effects, "Before backup", ["once"], ct);
            byte[] originalEffects = await File.ReadAllBytesAsync(effects, ct);

            async Task RequirePreservedEffectsAsync(string phase, byte[] expectedBytes, string[] expectedRecords)
            {
                await RequireEffectRecordsAsync(effects, phase, expectedRecords, ct);
                byte[] actualBytes = await File.ReadAllBytesAsync(effects, ct);
                Require(actualBytes.AsSpan().SequenceEqual(expectedBytes),
                    $"{phase}: {effects} bytes changed. Expected {Convert.ToHexString(expectedBytes)}, got {Convert.ToHexString(actualBytes)}.");
            }

            async Task RequireReplayIdentityAsync(string phase)
            {
                string replay = (await Command(cli, Request())).Trim();
                Require(replay == operation, $"{phase}: expected operation {operation}, got {replay}.");
            }

            if ((await WorkflowStorageFormats.InspectAsync(workspace, ct)).OperationLedgerFormat == "binary-13")
            {
                string unsupportedPlan = Path.Combine(root, "unsupported-upgrade.capnp");
                _ = await Command(cli, ["workflow", "storage", "plan", workspace, unsupportedPlan, "--offline"],
                    success: false);
                Require(!File.Exists(unsupportedPlan), "Unsupported upgrade published a deployment plan.");
            }

            string cache = Path.Combine(workspace, "actions");
            _ = await Command(cli, ["cas", cache, "init-indexed"]);
            string fixture = Path.Combine(workspace, "fixture");
            await File.WriteAllTextAsync(fixture, "before", ct);
            string action = Convert.ToHexStringLower(SHA256.HashData("deployment-test-action"u8));
            CasActions actions = new(new(cache));
            await actions.PublishAsync(action, fixture, Sha256(await File.ReadAllBytesAsync(fixture, ct)), ct);
            string[] backupArgs = ["workflow", "storage", "backup", workspace, backup, "--offline"];
            string externalCache = Directory.CreateDirectory(Path.Combine(root, "external-cas")).FullName;
            _ = await Command(cli, backupArgs, success: false, externalCache: externalCache);
            Require(!Directory.Exists(backup), "Backup silently omitted an independently configured storage root.");

            async Task CrashAtAsync(string[] command, string point, Func<Task> whilePaused,
                string? external = null, string? rootIndex = null)
            {
                File.Delete(marker);
                ProcessStartInfo pause = StartInfo(faultCli, command);
                ConfigureEnvironment(pause, root, workspace);
                pause.Environment["CMAKEWORKFLOW_TEST_FAULT"] = point;
                pause.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
                if (external is not null)
                {
                    pause.Environment["CMAKEWORKFLOW_ARTIFACT_CAS"] = external;
                }

                if (externalHistory is not null)
                {
                    pause.Environment["CMAKEWORKFLOW_HISTORY_DB"] = externalHistory;
                }

                if (rootIndex is not null)
                {
                    pause.Environment["CMAKEWORKFLOW_TEST_NODE"] = rootIndex;
                }

                using Process process = Process.Start(pause) ??
                                        throw new InvalidOperationException("Could not start fault CLI.");
                try
                {
                    while (!File.Exists(marker) && !process.HasExited)
                    {
                        await Task.Delay(30, ct);
                    }

                    if (process.HasExited)
                    {
                        throw new InvalidOperationException(await process.StandardError.ReadToEndAsync(ct));
                    }

                    await whilePaused();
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

            await CrashAtAsync(backupArgs, "deployment-backup-before-publish", async () =>
            {
                Require(!Directory.Exists(backup), "The interrupted backup was published before commitment.");
                _ = await Command(cli, backupArgs, success: false);
                _ = await Command(cli, ["workflow", "init-binary", workspace], success: false);
                _ = await Command(cli,
                    ["cas", Path.Combine(workspace, ".cmakeworkflow", "execution-documents"), "gc", "--apply"],
                    success: false);
            });

            // Production binary must ignore fault controls. The same injected I/O
            // error on the separately built fault CLI must leave no published backup.
            _ = await Command(faultCli, backupArgs, success: false, failure: "deployment-backup-before-publish");
            Require(!Directory.Exists(backup), "An I/O failure exposed a backup.");
            await RequirePreservedEffectsAsync("Before publishing backup", originalEffects, ["once"]);
            _ = await Command(cli, backupArgs, failure: "deployment-backup-before-publish");
            string approval = Sha256(await File.ReadAllBytesAsync(Path.Combine(backup, "deployment.capnp"), ct));
            _ = await Command(cli, ["workflow", "storage", "verify", backup, approval]);
            _ = await Command(cli, ["workflow", "storage", "verify", backup, new string('0', 64)], success: false);
            string backupFixture = Path.Combine(backup, "workspace", "fixture");
            await File.WriteAllTextAsync(backupFixture, "broken", ct);
            _ = await Command(cli, ["workflow", "storage", "verify", backup, approval], success: false);
            await File.WriteAllTextAsync(backupFixture, "before", ct);

            if (historical is not null && sourceEpoch == 9)
            {
                string processFile = Path.Combine(workspace, "historical-process.json");
                string processEffects = Path.Combine(workspace, "historical-process-effects");
                ProcessWorkflowManifest processManifest = new(1, "process",
                [
                    new("effect", "dotnet",
                    [
                        typeof(BinaryWorkflowWireTests).Assembly.Location, "--process-recovery-child", processEffects,
                        "once", "fast"
                    ])
                ]);
                byte[] processBytes = JsonSerializer.SerializeToUtf8Bytes(processManifest,
                    ProcessWorkflowJson.Default.ProcessWorkflowManifest);
                await File.WriteAllBytesAsync(processFile, processBytes, ct);
                ExecutionStartRequest processRequest = new("process", "original-process", processFile,
                    Sha256(processBytes), 1, Path.Combine(workspace, "historical-process-results"));
                string originalProcess = await RunDeploymentProcessAsync(historical, workspace, processRequest, ct);
                File.Delete(processFile);
                string plan = Path.Combine(root, "upgrade.capnp");
                string preUpgrade = Path.Combine(root, "before-upgrade");
                _ = await Command(cli, ["cas", externalCache, "init-indexed"]);
                _ = await Command(cli,
                    ["workflow", "storage", "plan", workspace, plan, "--offline", "--include-external"],
                    externalCache: externalCache);
                string approvedPlan = Sha256(await File.ReadAllBytesAsync(plan, ct));
                string[] apply =
                    ["workflow", "storage", "apply", workspace, plan, approvedPlan, preUpgrade, "--offline"];
                string stale = Path.Combine(externalCache, "inventory-changed");
                await File.WriteAllTextAsync(stale, "changed", ct);
                _ = await Command(cli, apply, success: false, externalCache: externalCache);
                File.Delete(stale);
                _ = await Command(faultCli, apply, success: false, failure: "deployment-upgrade-before-commit",
                    externalCache: externalCache);
                Require((await WorkflowStorageFormats.InspectAsync(workspace, ct)).OperationLedgerFormat == "binary-9",
                    "A failure before commit changed the epoch.");
                await CrashAtAsync(apply, "deployment-upgrade-before-commit", static () => Task.CompletedTask,
                    externalCache);
                _ = await Command(faultCli, apply, success: false, failure: "deployment-upgrade-after-commit",
                    externalCache: externalCache);
                using (DeploymentStorageLease.Open(externalCache, exclusive: false))
                {
                    _ = await Command(cli, apply, success: false, externalCache: externalCache);
                }

                _ = await Command(cli, apply, externalCache: externalCache);
                _ = await Command(historical, Request(), success: false);
                await RequireReplayIdentityAsync("Epoch 10 replay");
                await RequirePreservedEffectsAsync("After epoch 10 replay", originalEffects, ["once"]);
                _ = await Command(cli, ["workflow", "binary-export-json", workspace, operation]);
                _ = await Command(cli,
                    ["cas", Path.Combine(workspace, ".cmakeworkflow", "execution-documents"), "gc", "--apply"]);
                string nextPlan = Path.Combine(root, "upgrade-json-admission.capnp");
                _ = await Command(cli, ["workflow", "storage", "plan", workspace, nextPlan, "--offline"]);
                string nextApproval = Sha256(await File.ReadAllBytesAsync(nextPlan, ct));
                string[] nextApply =
                [
                    "workflow", "storage", "apply", workspace, nextPlan, nextApproval,
                    Path.Combine(root, "before-epoch11"), "--offline"
                ];
                _ = await Command(faultCli, nextApply, success: false, failure: "deployment-upgrade-before-commit");
                Require((await WorkflowStorageFormats.InspectAsync(workspace, ct)).OperationLedgerFormat == "binary-10",
                    "Uncommitted JSON admission upgrade changed the epoch.");
                _ = await Command(faultCli, nextApply, success: false, failure: "deployment-upgrade-after-commit");
                _ = await Command(cli, nextApply);
                Require((await WorkflowStorageFormats.InspectAsync(workspace, ct)).OperationLedgerFormat == "binary-11",
                    "The committed upgrade did not retain epoch 11.");
                await RequireReplayIdentityAsync("Epoch 11 replay");
                await RequirePreservedEffectsAsync("After epoch 11 replay", originalEffects, ["once"]);
                string replayedProcess = await RunDeploymentProcessAsync(cli, workspace, processRequest, ct);
                Require(replayedProcess == originalProcess,
                    $"Epoch 11 process replay: expected operation {originalProcess}, got {replayedProcess}.");
                await RequireEffectRecordsAsync(processEffects, "After epoch 11 process replay", ["once"], ct);
                backup = Path.Combine(root, "after-upgrade");
                _ = await Command(cli, ["workflow", "storage", "backup", workspace, backup, "--offline"]);
                approval = Sha256(await File.ReadAllBytesAsync(Path.Combine(backup, "deployment.capnp"), ct));
            }

            if (epoch11 is not null && epoch12 is not null)
            {
                string historyFrame = Path.Combine(workspace, "history.capnp");
                workflow.Nodes = [new() { Id = "inspect", Kind = "inspect", Context = "tree" }];
                byte[] historyBytes = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(workflow)));
                await File.WriteAllBytesAsync(historyFrame, historyBytes, ct);
                ExecutionStartRequest historyRequest = new(BinaryWorkflowSubmission.Domain, "indexed-before-upgrade",
                    historyFrame, Sha256(historyBytes), 1, Path.Combine(workspace, "history-run"))
                {
                    HistoryPolicy = new(HistoryPolicyMode.ExplicitDatabase, Path.Combine(workspace, "history.sqlite"))
                };
                string indexed =
                    await RunDeploymentHistoryAsync(sourceEpoch == 9 ? cli : original, workspace, historyRequest, ct);
                string originalCheckpoint;
                NativeReportReference originalReport;
                using (DurableAcceptanceStore ledger = new(workspace, readOnly: true))
                {
                    Require(ledger.NativeFormatEpoch == Math.Max(11, sourceEpoch),
                        "Archived fixture used an unexpected epoch.");
                    originalCheckpoint = ledger.ReadNativeCheckpoint(operation).Digest;
                    originalReport = ledger.ReadNativeReportReference(operation) ??
                                     throw new InvalidDataException("Missing terminal report.");
                }

                string reportBlob = Path.Combine(WorkflowLedgerPath.Documents(workspace), "blobs",
                    originalReport.Blob.Value);
                string displacedBlob = Path.Combine(root, "terminal-blob");
                File.Move(reportBlob, displacedBlob);
                try
                {
                    _ = await Command(cli,
                        ["workflow", "storage", "plan", workspace, Path.Combine(root, "invalid.capnp"), "--offline"],
                        success: false);
                }
                finally
                {
                    File.Move(displacedBlob, reportBlob);
                }

                for (int target = Math.Max(12, sourceEpoch + 1); target <= 13; target++)
                {
                    string plan = Path.Combine(root, $"epoch-{target}.capnp");
                    string preUpgrade = Path.Combine(root, $"before-{target}");
                    _ = await Command(cli, ["workflow", "storage", "plan", workspace, plan, "--offline"]);
                    string digest = Sha256(await File.ReadAllBytesAsync(plan, ct));
                    string[] apply = ["workflow", "storage", "apply", workspace, plan, digest, preUpgrade, "--offline"];
                    await CrashAtAsync(apply, "deployment-upgrade-before-commit",
                        async () => { _ = await Command(cli, apply, success: false); });
                    await CrashAtAsync(apply, "deployment-upgrade-after-commit", static () => Task.CompletedTask);
                    _ = await Command(cli, apply);
                    _ = await Command(cli, apply);
                    Directory.Move(workspace, Path.Combine(root, $"retired-epoch{target}"));
                    _ = await Command(cli, [
                        "workflow", "storage", "restore", workspace, preUpgrade, digest, "--offline",
                        "--confirm-no-later-effects"
                    ]);
                    Require((await WorkflowStorageFormats.InspectAsync(workspace, ct)).OperationLedgerFormat ==
                            FormattableString.Invariant($"binary-{target - 1}"),
                        "Pre-upgrade backup did not restore the source epoch.");
                    await RequirePreservedEffectsAsync($"After restoring the epoch {target - 1} backup",
                        originalEffects, ["once"]);
                    _ = await Command(cli, apply);
                    using (SqliteConnection database = new(new SqliteConnectionStringBuilder
                    {
                        DataSource = WorkflowLedgerPath.Resolve(workspace),
                        Pooling = false
                    }.ToString()))
                    {
                        await database.OpenAsync(ct);
                        using SqliteCommand corrupt = database.CreateCommand();
                        corrupt.CommandText =
                            "UPDATE deployment_incremental_upgrades SET approval=$approval WHERE target_epoch=$target;";
                        _ = corrupt.Parameters.AddWithValue("$target", target);
                        _ = corrupt.Parameters.AddWithValue("$approval", new string('f', 64));
                        _ = await corrupt.ExecuteNonQueryAsync(ct);
                        try
                        {
                            _ = await Command(cli, apply, success: false);
                        }
                        finally
                        {
                            corrupt.Parameters["$approval"].Value = digest;
                            _ = await corrupt.ExecuteNonQueryAsync(CancellationToken.None);
                        }

                        corrupt.Parameters.Clear();
                        corrupt.CommandText = "PRAGMA user_version=65535;";
                        _ = await corrupt.ExecuteNonQueryAsync(ct);
                        try
                        {
                            _ = await Command(cli, Request(), success: false);
                        }
                        finally
                        {
                            corrupt.CommandText = "PRAGMA user_version=13;";
                            if (target == 12)
                            {
                                corrupt.CommandText = "PRAGMA user_version=12;";
                            }

                            _ = await corrupt.ExecuteNonQueryAsync(CancellationToken.None);
                        }
                    }

                    string ledgerPath = WorkflowLedgerPath.Resolve(workspace);
                    string beforeArchivedWriters = Sha256(await File.ReadAllBytesAsync(ledgerPath, ct));
                    _ = await Command(epoch11, Request(), success: false);
                    _ = await Command(epoch12, Request(), success: false);
                    if (target == 13 && earlierEpoch13 is not null)
                    {
                        _ = await Command(earlierEpoch13, Request(), success: false);
                    }

                    Require(Sha256(await File.ReadAllBytesAsync(ledgerPath, ct)) == beforeArchivedWriters,
                        "A fenced archival writer modified the migrated ledger.");

                    using (DurableAcceptanceStore ledger = new(workspace, readOnly: true))
                    {
                        Require(ledger.NativeFormatEpoch == target &&
                                ledger.ReadDeploymentUpgradeApproval(target) == digest &&
                                ledger.ReadNativeCheckpoint(operation).Digest == originalCheckpoint &&
                                ledger.ReadNativeReportReference(operation) == originalReport &&
                                ledger.InspectRecovery(operation).DispatchReceiptSha256 is null &&
                                ledger.GetHistoryIndexStatus(indexed).State == HistoryIndexState.Indexed,
                            "Upgrade changed retained evidence or fabricated a receipt.");
                    }

                    await RequireReplayIdentityAsync($"Epoch {target} replay");
                    await RequirePreservedEffectsAsync($"After epoch {target} replay", originalEffects, ["once"]);
                    if (target == 12)
                    {
                        string newer = await RunDeploymentHistoryAsync(cli, workspace, historyRequest with
                        {
                            ClientRequestId = "indexed-in-epoch12",
                            ResultsDirectory = Path.Combine(workspace, "history-run-12")
                        }, ct);
                        using DurableAcceptanceStore current = new(workspace, readOnly: true);
                        Require(current.GetFinalization(newer)?.State == "succeeded" &&
                                current.ReadNativeCheckpoint(newer).State.Report.Nodes
                                    .All(node => node.Status == "succeeded") &&
                                current.GetDispatchCheckpoint(newer) is not null,
                            "A new epoch-12 workflow did not retain its checkpoint and canonical dispatch evidence.");
                    }
                }

                backup = Path.Combine(root, "after-epoch13");
                _ = await Command(cli, ["workflow", "storage", "backup", workspace, backup, "--offline"]);
                approval = Sha256(await File.ReadAllBytesAsync(Path.Combine(backup, "deployment.capnp"), ct));
            }

            string[] restore =
            [
                "workflow", "storage", "restore", workspace, backup, approval, "--offline",
                "--confirm-no-later-effects"
            ];
            await File.WriteAllTextAsync(fixture, "diverged", ct);
            _ = await Command(cli, restore, success: false);
            Directory.Move(workspace, Path.Combine(root, "retired"));
            _ = await Command(faultCli, restore, success: false, failure: "deployment-restore-before-publish");
            Require(!Directory.Exists(workspace), "An incomplete restore made the workspace available.");
            _ = await Command(faultCli, restore, success: false, failure: "deployment-restore-after-publish");
            _ = await Command(cli, restore);
            await RequirePreservedEffectsAsync("After restore, before replay", originalEffects, ["once"]);
            Require(await File.ReadAllTextAsync(fixture, ct) == "before",
                "Restore did not publish the verified payload.");
            string fetched = Path.Combine(root, "restored-cache-result");
            Require(
                await actions.TryRestoreAsync(action, fetched, ct) &&
                await File.ReadAllTextAsync(fetched, ct) == "before",
                "Restored Action Cache did not return its original payload.");
            await RequireReplayIdentityAsync("Restore replay");
            await RequirePreservedEffectsAsync("After restore replay", originalEffects, ["once"]);
            _ = await Command(cli, ["workflow", "binary-export-json", workspace, operation]);
            string next = (await Command(cli, Request("deployment-next-request", Path.Combine(workspace, "next-run"))))
                .Trim();
            Require(next.Length == 32 && next != operation,
                $"After restore: expected a new operation ID distinct from {operation}, got {next}.");
            await RequireEffectRecordsAsync(effects, "After the distinct request", ["once", "once"], ct);
            if (epoch11 is not null)
            {
                using DurableAcceptanceStore ledger = new(workspace, readOnly: true);
                Require(ledger.InspectRecovery(next).DispatchReceiptSha256 is { Length: 64 },
                    "The migrated ledger did not use authenticated dispatch for a new operation.");
            }

            externalHistory = Path.Combine(root, "history.sqlite");
            using (HistoryStore history = new(externalHistory))
            {
            }

            _ = await Command(cli, ["cas", externalCache, "init-indexed"]);
            CasActions externalActions = new(new(externalCache));
            string blob = Sha256(await File.ReadAllBytesAsync(fixture, ct));
            await externalActions.PublishAsync(action, fixture, blob, ct);
            string multiBackup = Path.Combine(root, "multi-backup");
            string[] multiBackupArgs =
                ["workflow", "storage", "backup", workspace, multiBackup, "--offline", "--include-external"];
            await RequireEffectRecordsAsync(effects, "Before multi-store backup", ["once", "once"], ct);
            byte[] multiStoreEffects = await File.ReadAllBytesAsync(effects, ct);
            await CrashAtAsync(multiBackupArgs, "deployment-backup-after-storage-stage", async () =>
            {
                Require(!Directory.Exists(multiBackup), "Interrupted multi-store backup became visible.");
                _ = await Command(cli, ["cas", externalCache, "gc", "--apply"], success: false);
            }, externalCache, "0");
            string externalBlob = Path.Combine(externalCache, "blobs", blob);
            await File.WriteAllTextAsync(externalBlob, "bad", ct);
            _ = await Command(cli, multiBackupArgs, success: false, externalCache: externalCache);
            await File.WriteAllTextAsync(externalBlob, "before", ct);
            _ = await Command(cli, multiBackupArgs, externalCache: externalCache);
            string multiApproval =
                Sha256(await File.ReadAllBytesAsync(Path.Combine(multiBackup, "deployment.capnp"), ct));
            _ = await Command(cli, ["workflow", "storage", "verify", multiBackup, multiApproval]);
            string[] multiRestore =
            [
                "workflow", "storage", "restore", workspace, multiBackup, multiApproval, "--offline",
                "--confirm-no-later-effects"
            ];
            Directory.Move(workspace, Path.Combine(root, "retired-multi"));
            Directory.Move(externalCache, Path.Combine(root, "retired-cache"));
            File.Move(externalHistory, Path.Combine(root, "retired-history.sqlite"));
            await CrashAtAsync(multiRestore, "deployment-restore-after-storage-publish", () =>
            {
                Require(
                    Directory.Exists(externalCache) && !File.Exists(externalHistory) && !Directory.Exists(workspace),
                    "Unexpected publication order during a multi-store restore.");
                return Task.CompletedTask;
            }, externalCache, "0");
            _ = await Command(cli, ["cas", externalCache, "gc", "--apply"], success: false);
            await CrashAtAsync(multiRestore, "deployment-restore-before-activate", async () =>
            {
                Require(Directory.Exists(workspace) && File.Exists(externalHistory),
                    "Restore did not stage every root before activation.");
                _ = await Command(cli, ["workflow", "init-binary", workspace], success: false);
            }, externalCache);
            _ = await Command(cli, ["workflow", "init-binary", workspace], success: false);
            _ = await Command(faultCli, multiRestore, success: false, failure: "deployment-restore-after-publish",
                externalCache: externalCache);
            _ = await Command(cli, multiRestore, externalCache: externalCache);
            await RequirePreservedEffectsAsync("After multi-store restore, before replay", multiStoreEffects,
                ["once", "once"]);
            string externalResult = Path.Combine(root, "restored-independent-result");
            Require(await externalActions.TryRestoreAsync(action, externalResult, ct) &&
                    await File.ReadAllTextAsync(externalResult, ct) == "before",
                "External cache payload changed after restore.");
            await RequireReplayIdentityAsync("Multi-store restore replay");
            await RequirePreservedEffectsAsync("After multi-store restore replay", multiStoreEffects, ["once", "once"]);
            string[] release = ["cas", externalCache, "drop-action", action];
            await CrashAtAsync(release, "deployment-action-after-release", () =>
            {
                Require(File.Exists(externalBlob), "Release deleted a payload before collection.");
                return Task.CompletedTask;
            }, externalCache);
            _ = await Command(cli, release);
            _ = await Command(cli, ["cas", externalCache, "gc", "--apply"]);
            Require(!File.Exists(externalBlob), "An explicitly released external action remained rooted.");
            Console.WriteLine("Offline isolated and multi-store deployment lifecycle acceptance passed.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void ConfigureEnvironment(ProcessStartInfo process, string root, string workspace)
    {
        process.Environment["CMAKEWORKFLOW_HISTORY_DB"] = Path.Combine(workspace, "history.sqlite");
        process.Environment["CMAKEWORKFLOW_TOOL_STORE"] = Path.Combine(workspace, "tooling");
        process.Environment["CMAKEWORKFLOW_STATE_DIR"] = Path.Combine(workspace, "state");
        process.Environment["CMAKEWORKFLOW_EXPERIMENT_STORE"] = Path.Combine(workspace, "controller");
        process.Environment["CMAKEWORKFLOW_ARTIFACT_CAS"] = Path.Combine(workspace, "actions");
        process.Environment["XDG_DATA_HOME"] = root;
    }

    private static async Task RequireEffectRecordsAsync(string path, string phase, string[] expected,
        CancellationToken ct)
    {
        Require(File.Exists(path), $"{phase}: effect log is missing at {path}.");
        string[] actual = await File.ReadAllLinesAsync(path, ct);
        Require(actual.SequenceEqual(expected),
            $"{phase}: expected {expected.Length} effect records [{string.Join(", ", expected)}], " +
            $"got {actual.Length} [{string.Join(", ", actual)}] in {path}.");
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task<string> RunDeploymentHistoryAsync(string cli, string workspace,
        ExecutionStartRequest request, CancellationToken ct)
    {
        using Peer peer = await Peer.StartAsync(cli, workspace, ct);
        using JsonRpc connection = HostConnection.Create(await LocalTransport.ConnectAsync(peer.Endpoint, ct));
        IHostRpc host = await ConnectAsync(connection, workspace, ct);
        string operation = (await host.ExecutionStartAsync(request, ct)).OperationId;
        await WaitForAsync(async () =>
        {
            HistoryIndexStatus status = await host.HistoryIndexStatusAsync(new(operation), ct);
            Require(status.State != HistoryIndexState.Failed,
                "Historical History import failed: " + status.DiagnosticCode);
            return status.State == HistoryIndexState.Indexed;
        }, ct);
        Require((await host.OperationArtifactListAsync(new(operation), ct)).NativeReportBlobId is { Length: 64 },
            "The historical writer did not publish artifact provenance.");
        await peer.KillAsync(ct);
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(peer.Endpoint);
        }

        return operation;
    }

    private static async Task<string> RunDeploymentProcessAsync(string cli, string workspace,
        ExecutionStartRequest request, CancellationToken ct)
    {
        using Peer peer = await Peer.StartAsync(cli, workspace, ct);
        using JsonRpc rpc = HostConnection.Create(await LocalTransport.ConnectAsync(peer.Endpoint, ct));
        IHostRpc host = await ConnectAsync(rpc, workspace, ct);
        OperationReference accepted = await host.ExecutionStartAsync(request, ct);
        await WaitForAsync(async () => (await host.OperationGetAsync(new(accepted.OperationId), ct)).State
            is "succeeded" or "failed" or "canceled", ct);
        OperationReference finished = await host.OperationGetAsync(new(accepted.OperationId), ct);
        Require(finished.State == "succeeded", "Retained historical process did not succeed.");
        await peer.KillAsync(ct);
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(peer.Endpoint);
        }

        return finished.OperationId;
    }
}