using CMakeWorkflow.Execution.Persistence;
using System.Security.Cryptography;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core;
using CMakeWorkflow.Host.Protocol;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;
using StreamJsonRpc;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyLiveNativeProfilerAsync(string cli, string target, string faultCli)
    {
        string backend = OperatingSystem.IsWindows() ? "etw" : OperatingSystem.IsMacOS() ? "instruments"
            : throw new PlatformNotSupportedException("Windows ETW or macOS Instruments is required.");
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(4));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-live-");
        string root = temp.FullName;
        string executable = Path.Combine(root, Path.GetFileName(target));
        try
        {
            File.Copy(target, executable);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            string sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(executable, ct)));
            BinaryWorkflowSubmission.InitializeWorkspace(root);
            WorkflowDocument workflow = new()
            {
                SchemaVersion = 2,
                Nodes = [new()
                {
                    Id = "capture", Kind = "profile_snapshot", SnapshotExecutable = executable,
                    SnapshotSha256 = sha, WorkingDirectory = root,
                    Options = { ["backend"] = backend, ["mode"] = "cpu", ["captureTimeoutSeconds"] = "20" }
                }]
            };
            byte[] frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(workflow)));
            string manifest = Path.Combine(root, "workflow.capnp");
            string run = Path.Combine(root, "run");
            string historyDatabase = Path.Combine(root, "history.sqlite");
            string marker = Path.Combine(root, "before-history");
            await File.WriteAllBytesAsync(manifest, frame, ct);

            string operation;
            string document;
            string blob;
            using (Peer host = await Peer.StartAsync(faultCli, root, ct, marker, "before-native-history-import", node: null))
            using (JsonRpc connection = HostConnection.Create(await LocalTransport.ConnectAsync(host.Endpoint, ct)))
            {
                IHostRpc rpc = await ConnectAsync(connection, root, ct);
                operation = (await rpc.ExecutionStartAsync(new(BinaryWorkflowSubmission.Domain, "live-profile", manifest,
                    Convert.ToHexString(SHA256.HashData(frame)), 2, run)
                {
                    HistoryPolicy = new(HistoryPolicyMode.ExplicitDatabase, historyDatabase)
                }, ct)).OperationId;
                await WaitForAsync(async () => (await rpc.OperationGetAsync(new(operation), ct)).State
                    is "succeeded" or "failed" or "canceled", ct);
                WorkflowReportSnapshot report = await rpc.OperationReportAsync(new(operation), ct);
                Require(report.Report.Nodes.Single().Status == "succeeded",
                    $"Actual {backend} capture failed: {report.Report.Nodes.Single().Error}");
                OperationArtifactList artifacts = await rpc.OperationArtifactListAsync(new(operation), ct);
                document = artifacts.NativeReportDocumentId ?? throw new InvalidDataException("No native report document.");
                blob = artifacts.NativeReportBlobId ?? throw new InvalidDataException("No native report blob.");
                await WaitForAsync(() => Task.FromResult(File.Exists(marker)), ct);
                Require((await rpc.HistoryIndexStatusAsync(new(operation), ct)).State != HistoryIndexState.Indexed,
                    "History indexed before the live capture Host was restarted.");
                await host.KillAsync(ct);
            }

            foreach (string sidecar in Directory.EnumerateFiles(run, "*.json"))
            {
                File.Delete(sidecar);
            }
            DocumentStore documents = DocumentStore.OpenExistingReportStore(WorkflowLedgerPath.Documents(root));
            using DocumentSession session = await documents.OpenAsync(new(document), ct: ct);
            NativeExecutionReport terminal = session.MaterializeExecutionReport();
            WorkflowProfileEvidence? profile = terminal.Report.Nodes.Single().Profile;
            Require(session.Descriptor.Blob.Value == blob && terminal.OperationId == operation &&
                profile is { Mode: "cpu", RawTraceSha256.Length: 64 } && profile.Backend == backend,
                "Native report lost the live capture binding.");
            string trace = Path.Combine(run, profile!.RawTrace);
            if (OperatingSystem.IsWindows())
            {
                Require(Path.GetExtension(trace) == ".etl" && new FileInfo(trace).Length > 0,
                    "WPR did not produce a nonempty ETL.");
            }
            else
            {
                Require(Path.GetExtension(trace) == ".trace" && Directory.Exists(trace) &&
                    Directory.EnumerateFiles(trace, "*", SearchOption.AllDirectories).Any(),
                    "Instruments did not produce a nonempty trace bundle.");
                string toc = Path.Combine(root, "toc.xml");
                await RunCommandAsync("xcrun", ["xctrace", "export", "--input", trace, "--toc", "--output", toc], ct);
                Require(new FileInfo(toc).Length > 0, "Instruments could not export the recorded trace.");
            }

            using Peer restarted = await Peer.StartAsync(cli, root, ct);
            using JsonRpc reconnected = HostConnection.Create(await LocalTransport.ConnectAsync(restarted.Endpoint, ct));
            IHostRpc reader = await ConnectAsync(reconnected, root, ct);
            await WaitForAsync(async () => (await reader.HistoryRetryIndexAsync(new(operation), ct)).State ==
                HistoryIndexState.Indexed, ct);
            if (OperatingSystem.IsWindows())
            {
                using SqliteConnection history = new(new SqliteConnectionStringBuilder
                {
                    DataSource = historyDatabase,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString());
                await history.OpenAsync(ct);
                using SqliteCommand query = history.CreateCommand();
                query.CommandText = """
                    SELECT count(*) FROM measurements
                    WHERE source='execution-report.capnp' AND metric='targetCpuSamples' AND value>0;
                    """;
                Require((long)(await query.ExecuteScalarAsync(ct))! > 0,
                    "No actual target CPU sample was imported from the native ETW report.");
            }
            Console.WriteLine($"Live {backend} capture, native report and History passed.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temp.Delete(recursive: true);
        }
    }
}
