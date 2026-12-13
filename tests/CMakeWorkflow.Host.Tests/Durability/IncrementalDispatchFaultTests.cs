using CMakeWorkflow.Execution.Persistence;
using System.Security.Cryptography;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Protocol;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Data.Sqlite;
using StreamJsonRpc;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyIncrementalDispatchFaultsAsync(string cli, string faultCli)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(4));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-dispatch-");
        try
        {
            (string Point, string? Node, bool Receipt, bool Effect, bool Terminal)[] faults =
            [
                ("after-binary-admission", null, false, false, false),
                ("incremental-checkpoint-before-commit", null, false, false, false),
                ("incremental-before-dispatch-commit", null, false, false, false),
                ("incremental-after-dispatch-commit", null, true, false, false),
                ("after-checkpoint", "effect", true, false, false),
                ("child-started", null, true, true, false),
                ("after-execution", "effect", true, true, false),
                ("after-terminal-commit", null, true, true, true),
                ("after-native-history-commit", null, true, true, true),
                ("before-operation-report-reply", null, true, true, true)
            ];
            for (int i = 0; i < faults.Length; i++)
            {
                (string point, string? node, bool receipt, bool effect, bool terminal) = faults[i];
                string root = CreateWorkspace(temp.FullName,
                    i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await VerifyDispatchFaultAsync(cli, faultCli, root, point, node, receipt, effect, terminal, ct);
                Console.WriteLine("Epoch 13 fault boundary passed: " + point);
            }

            await VerifyParallelReceiptsAsync(cli, CreateWorkspace(temp.FullName, "parallel"), ct);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyParallelReceiptsAsync(string cli, string root, CancellationToken ct)
    {
        WorkflowDocument definition = new() { SchemaVersion = 2 };
        foreach (string id in new[] { "a", "b", "c", "d" })
        {
            string source = CreateWorkspace(root, id);
            string build = Path.Combine(source, "build");
            string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
            await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
            await File.WriteAllTextAsync(Path.Combine(source, "CMakeLists.txt"), """
                cmake_minimum_required(VERSION 3.26)
                project(dispatch_batch NONE)
                add_custom_target(effect COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/effect.cmake")
                """, ct);
            await File.WriteAllTextAsync(Path.Combine(source, "effect.cmake"), """
                                                                               file(APPEND "${CMAKE_CURRENT_LIST_DIR}/effects" "once\n")
                                                                               """, ct);
            await RunCommandAsync("cmake", ["-S", source, "-B", build, "-G", "Ninja"], ct);
            definition.Contexts.Add(id, new() { BuildDirectory = build, Mode = "adopt" });
            definition.Nodes.Add(new()
            {
                Id = id,
                Context = id,
                Kind = "invoke",
                Target = "effect",
                Resources = id is "a" or "c" ? ["shared"] : [],
                DependsOn = id == "d" ? ["a", "b", "c"] : []
            });
        }

        byte[] frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(definition)));
        string manifest = Path.Combine(root, "workflow.capnp");
        await File.WriteAllBytesAsync(manifest, frame, ct);
        ExecutionStartRequest request = new(BinaryWorkflowSubmission.Domain, "parallel", manifest,
            Convert.ToHexString(SHA256.HashData(frame)), 3, Path.Combine(root, "run"));
        using Peer peer = await Peer.StartAsync(cli, root, ct);
        using JsonRpc connection = HostConnection.Create(await LocalTransport.ConnectAsync(peer.Endpoint, ct));
        IHostRpc host = await ConnectAsync(connection, root, ct);
        string operation = (await host.ExecutionStartAsync(request, ct)).OperationId;
        await WaitForAsync(async () => (await host.OperationGetAsync(new(operation), ct)).State == "succeeded", ct);
        string[][] batches = ReadDispatchBatches(root, operation);
        Require(batches.Length == 3 && batches[0].SequenceEqual(["a", "b"]) &&
                batches[1].SequenceEqual(["c"]) && batches[2].SequenceEqual(["d"]),
            "Authenticated batches did not preserve parallel admission, resource ownership and dependencies.");
        Require((await host.ExecutionStartAsync(request, ct)).OperationId == operation,
            "Parallel operation changed identity on replay.");
        foreach (string id in new[] { "a", "b", "c", "d" })
        {
            Require((await File.ReadAllLinesAsync(Path.Combine(root, id, "effects"), ct)).SequenceEqual(["once"]),
                "Parallel work was executed more than once.");
        }

        Console.WriteLine("Epoch 13 parallel authenticated batches, dependencies and resource conflicts passed.");
    }

    private static string[][] ReadDispatchBatches(string root, string operation)
    {
        using SqliteConnection database = new(new SqliteConnectionStringBuilder
        {
            DataSource = WorkflowLedgerPath.Resolve(root),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        database.Open();
        using SqliteTransaction read = database.BeginTransaction(deferred: true);
        using SqliteCommand queryReceipts = database.CreateCommand();
        queryReceipts.Transaction = read;
        queryReceipts.CommandText =
            "SELECT receipt_sha256 FROM workflow_dispatch_receipts WHERE operation_id=$id ORDER BY generation;";
        _ = queryReceipts.Parameters.AddWithValue("$id", operation);
        List<string> digests = [];
        using (SqliteDataReader rows = queryReceipts.ExecuteReader())
        {
            while (rows.Read())
            {
                digests.Add(rows.GetString(0));
            }
        }

        return
        [
            .. digests.Select(digest => WorkflowDispatchReceipts.Read(database, read, operation, digest)
                .Batch.Nodes.Select(node => node.Id).ToArray())
        ];
    }

    private static async Task VerifyDispatchFaultAsync(string cli, string faultCli, string root, string point,
        string? node, bool hasReceipt, bool hasEffect, bool terminal, CancellationToken ct)
    {
        string build = Path.Combine(root, "build");
        string marker = Path.Combine(root, "reached");
        string effects = Path.Combine(root, "effects");
        string history = Path.Combine(root, "history.sqlite");
        await File.WriteAllTextAsync(Path.Combine(root, "CMakeLists.txt"), """
                                                                           cmake_minimum_required(VERSION 3.26)
                                                                           project(dispatch_fault NONE)
                                                                           add_custom_target(effect COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/effect.cmake")
                                                                           """, ct);
        string childBarrier = point == "child-started"
            ? """
              file(WRITE "${CMAKE_CURRENT_LIST_DIR}/reached" "started")
              execute_process(COMMAND "${CMAKE_COMMAND}" -E sleep 45)
              """
            : "";
        await File.WriteAllTextAsync(Path.Combine(root, "effect.cmake"), """
                                                                         file(APPEND "${CMAKE_CURRENT_LIST_DIR}/effects" "once\n")
                                                                         """ + "\n" + childBarrier, ct);
        string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
        await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
        await RunCommandAsync("cmake", ["-S", root, "-B", build, "-G", "Ninja"], ct);
        WorkflowDocument definition = new()
        {
            SchemaVersion = 2,
            Contexts = { ["tree"] = new() { BuildDirectory = build, Mode = "adopt" } },
            Nodes = [new() { Id = "effect", Kind = "invoke", Context = "tree", Target = "effect" }]
        };
        byte[] frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(definition)));
        string manifest = Path.Combine(root, "workflow.capnp");
        await File.WriteAllBytesAsync(manifest, frame, ct);
        ExecutionStartRequest request = new(BinaryWorkflowSubmission.Domain, "fault-retry", manifest,
            Convert.ToHexString(SHA256.HashData(frame)), 1, Path.Combine(root, "run"))
        {
            HistoryPolicy = new(HistoryPolicyMode.ExplicitDatabase, history)
        };

        string operation;
        using (Peer stopped = await Peer.StartAsync(faultCli, root, ct, marker, point, node))
        using (JsonRpc stream = HostConnection.Create(await LocalTransport.ConnectAsync(stopped.Endpoint, ct)))
        {
            IHostRpc host = await ConnectAsync(stream, root, ct);
            Task<OperationReference> start = host.ExecutionStartAsync(request, ct);
            Task<WorkflowReportSnapshot>? reportReply = null;
            if (point == "before-operation-report-reply")
            {
                string id = (await start).OperationId;
                await WaitForAsync(async () => (await host.OperationGetAsync(new(id), ct)).State == "succeeded", ct);
                reportReply = host.OperationReportAsync(new(id), ct);
            }

            await WaitForAsync(() => Task.FromResult(File.Exists(marker)), ct);
            await stopped.KillAsync(ct);
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(stopped.Endpoint);
            }

            if (point == "after-binary-admission")
            {
                await RequireLostReplyAsync(start);
            }
            else
            {
                _ = await start;
            }

            if (reportReply is not null)
            {
                await RequireLostReplyAsync(reportReply);
            }

            using DurableAcceptanceStore ledger = new(root, readOnly: true);
            Require(ledger.NativeFormatEpoch == 13, "The fault matrix requires epoch 13.");
            operation = ledger.Find(request.ClientRequestId)?.OperationId ??
                        throw new InvalidDataException("Admission was lost.");
            DurableAcceptanceStore.RecoveryInspection stoppedState = ledger.InspectRecovery(operation);
            Require((stoppedState.DispatchReceiptSha256 is not null) == hasReceipt &&
                    (stoppedState.TerminalState is not null) == terminal && File.Exists(effects) == hasEffect,
                "Unexpected durable or external state at " + point);
        }

        using Peer restarted = await Peer.StartAsync(cli, root, ct);
        using JsonRpc first = HostConnection.Create(await LocalTransport.ConnectAsync(restarted.Endpoint, ct));
        using JsonRpc second = HostConnection.Create(await LocalTransport.ConnectAsync(restarted.Endpoint, ct));
        IHostRpc a = await ConnectAsync(first, root, ct);
        IHostRpc b = await ConnectAsync(second, root, ct);
        OperationReference[] replay =
            await Task.WhenAll(a.ExecutionStartAsync(request, ct), b.ExecutionStartAsync(request, ct));
        Require(replay.All(result => result.OperationId == operation),
            "Controller retries changed operation identity.");

        if (terminal || point == "after-binary-admission")
        {
            await WaitForAsync(async () => (await a.OperationGetAsync(new(operation), ct)).State == "succeeded", ct);
            _ = await a.OperationReportAsync(new(operation), ct);
            await WaitForAsync(async () =>
                (await a.HistoryIndexStatusAsync(new(operation), ct)).State == HistoryIndexState.Indexed, ct);
        }
        else
        {
            Require(replay.All(result => result.State == "dispatch_authorized"),
                "Exact retry re-launched an authorized operation.");
            await RejectAsync(() => a.WorkflowResumeExecuteAsync(new(operation, 2, true), ct));
        }

        bool expectedEffect = hasEffect || point == "after-binary-admission";
        Require(File.Exists(effects) == expectedEffect &&
                (!expectedEffect || (await File.ReadAllLinesAsync(effects, ct)).SequenceEqual(["once"])),
            "An exact retry repeated or lost an external effect at " + point);
    }

    private static async Task RequireLostReplyAsync(Task reply)
    {
        try
        {
            await reply;
        }
        catch (ConnectionLostException)
        {
            return;
        }

        throw new InvalidOperationException("The response was delivered before the transport interruption.");
    }
}