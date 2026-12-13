using CMakeWorkflow.Execution.Persistence;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core;
using CMakeWorkflow.Host.Profiling;
using CMakeWorkflow.Host.Protocol;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;
using StreamJsonRpc;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyLiveNativeProfilerAsync(string cli, string target, string faultCli,
        bool requireTraceProcessing = false, string? schedulerReport = null)
    {
        string backend = OperatingSystem.IsWindows() ? "etw"
            : OperatingSystem.IsMacOS() ? "instruments"
            : throw new PlatformNotSupportedException("Windows ETW or macOS Instruments is required.");
        bool scheduler = schedulerReport is not null;
        if (scheduler && !OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Live ETW scheduling acceptance requires Windows.");
        }

        string mode = scheduler ? "scheduler" : "cpu";
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(scheduler ? 12 : 4));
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
                Nodes =
                [
                    new()
                    {
                        Id = "capture", Kind = "profile_snapshot", SnapshotExecutable = executable,
                        SnapshotSha256 = sha, WorkingDirectory = root,
                        Arguments = scheduler ? ["--scheduler"] : [],
                        Options = { ["backend"] = backend, ["mode"] = mode, ["captureTimeoutSeconds"] = "20" }
                    }
                ]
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
            using (Peer host = await Peer.StartAsync(faultCli, root, ct, marker, "before-native-history-import",
                       node: null,
                       traceProcessingScheduler: scheduler))
            using (JsonRpc connection = HostConnection.Create(await LocalTransport.ConnectAsync(host.Endpoint, ct)))
            {
                IHostRpc rpc = await ConnectAsync(connection, root, ct);
                operation = (await rpc.ExecutionStartAsync(new(BinaryWorkflowSubmission.Domain, "live-profile",
                    manifest,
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
                document = artifacts.NativeReportDocumentId ??
                           throw new InvalidDataException("No native report document.");
                blob = artifacts.NativeReportBlobId ?? throw new InvalidDataException("No native report blob.");
                await WaitForAsync(() => Task.FromResult(File.Exists(marker)), ct);
                Require((await rpc.HistoryIndexStatusAsync(new(operation), ct)).State != HistoryIndexState.Indexed,
                    "History indexed before the live capture Host was restarted.");
                await host.KillAsync(ct);
            }

            DocumentStore documents = DocumentStore.OpenExistingReportStore(WorkflowLedgerPath.Documents(root));
            using DocumentSession session = await documents.OpenAsync(new(document), ct: ct);
            NativeExecutionReport terminal = session.MaterializeExecutionReport();
            WorkflowProfileEvidence? profile = terminal.Report.Nodes.Single().Profile;
            Require(session.Descriptor.Blob.Value == blob && terminal.OperationId == operation &&
                    profile is { RawTraceSha256.Length: 64 } && profile.Mode == mode && profile.Backend == backend,
                "Native report lost the live capture binding.");
            string trace = Path.Combine(run, profile!.RawTrace);
            if (schedulerReport is not null)
            {
                string results = Directory.EnumerateFiles(run, profile.CaptureId + ".results.json",
                    SearchOption.AllDirectories).Single();
                await EtwSchedulerComparison.CompareAsync(cli, Path.GetDirectoryName(results)!, profile.CaptureId,
                    profile.RawTraceSha256, schedulerReport, ct);
            }

            if (OperatingSystem.IsWindows())
            {
                Require(Path.GetExtension(trace) == ".etl" && new FileInfo(trace).Length > 0,
                    "WPR did not produce a nonempty ETL.");
                if (requireTraceProcessing)
                {
                    WorkflowProfileMeasurement? cpu =
                        profile.Analysis?.Measurements.SingleOrDefault(measurement =>
                            measurement.Name == "targetCpuSamples");
                    Require(cpu is { Value: > 0, Unit: "samples" } &&
                            cpu.Method.StartsWith("Microsoft TraceProcessing", StringComparison.Ordinal),
                        "A real WPR ETL must yield target CPU samples in the managed TraceProcessing worker.");
                }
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

            using Peer restarted = await Peer.StartAsync(cli, root, ct, traceProcessingScheduler: scheduler);
            using JsonRpc reconnected =
                HostConnection.Create(await LocalTransport.ConnectAsync(restarted.Endpoint, ct));
            IHostRpc reader = await ConnectAsync(reconnected, root, ct);
            if (requireTraceProcessing)
            {
                string results = Directory.EnumerateFiles(run, profile.CaptureId + ".results.json",
                    SearchOption.AllDirectories).Single();
                string captureDirectory = Path.GetDirectoryName(results)!;
                ProfileAnalysis analyzed = await reader.ProfileAnalyzeAsync(new(captureDirectory), ct);
                string normalized = Path.Combine(captureDirectory, "traces", "normalized",
                    profile.CaptureId + ".etw.json");
                using JsonDocument summary = JsonDocument.Parse(await File.ReadAllTextAsync(normalized, ct));
                Require(File.Exists(analyzed.AnalysisFile) &&
                        summary.RootElement.GetProperty("workerCapability").GetString() ==
                        (scheduler ? "traceprocessing-scheduler-v1" : "traceprocessing-cpu-v1") &&
                        summary.RootElement.GetProperty("targetCpuSamples").GetInt32() > 0 &&
                        summary.RootElement.GetProperty("rawTraceSha256").GetString() == profile.RawTraceSha256,
                    "The NativeAOT Host did not reanalyze the same ETL through TraceProcessing.");
            }

            foreach (string sidecar in Directory.EnumerateFiles(run, "*.json"))
            {
                File.Delete(sidecar);
            }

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
                if (scheduler)
                {
                    query.CommandText = """
                                        SELECT count(DISTINCT metric) FROM measurements
                                        WHERE source='execution-report.capnp' AND method LIKE 'Microsoft TraceProcessing ETW correlated%'
                                            AND metric IN ('targetContextSwitchesIn', 'scheduledRunningMilliseconds',
                                                           'targetReadyEvents', 'readyLatencySamples') AND value>0;
                                        """;
                    Require((long)(await query.ExecuteScalarAsync(ct))! == 4,
                        "Native History did not import the managed scheduling measurements.");
                }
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