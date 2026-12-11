using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Client;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Client.History;
using CMakeWorkflow.Contracts.History;
using Microsoft.Data.Sqlite;
using BinaryWorkflowSubmission = CMakeWorkflow.Host.Workflows.BinaryWorkflowSubmission;

namespace CMakeWorkflow.Performance;

internal sealed record HostOperationSample(
    int Number, int Nodes, int ManifestBytes, double PreparationMs, double AdmissionRpcMs, double TerminalObservedMs,
    double ReportRpcMs, double HistoryObservedMs, double HistoryQueryMs, double StatusRpcMs, double EventReadRpcMs, int EventCount,
    double? RunnerMs, double? NodeWindowMs, string OperationId, string ReportRevision);

internal static class HostCampaign
{
    internal static async Task<object> RunAsync(SyntheticDag dag, Options options, string root, CancellationTokenSource deadline)
    {
        CancellationToken ct = deadline.Token;
        string executable = options.Host!;
        string build = Path.Combine(root, "build");
        long time = Stopwatch.GetTimestamp();
        (int cliExit, _, string cliError) = await Measurement.CommandAsync(executable, ["tooling", "catalog"], ct, root);
        if (cliExit != 0)
        {
            throw new InvalidOperationException(cliError);
        }

        double cliMs = Measurement.ElapsedMs(time);

        await File.WriteAllTextAsync(Path.Combine(root, "CMakeLists.txt"),
            "cmake_minimum_required(VERSION 3.26)\nproject(benchmark NONE)\n", ct);
        string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
        await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
        (int configure, _, string configureError) =
            await Measurement.CommandAsync("cmake", ["-S", root, "-B", build], ct, root);
        if (configure != 0)
        {
            throw new InvalidOperationException(configureError);
        }

        time = Stopwatch.GetTimestamp();
        BinaryWorkflowSubmission.InitializeWorkspace(root);
        double initializeMs = Measurement.ElapsedMs(time);
        string database = Path.Combine(root, ".cmakeworkflow", "operations.sqlite", "execution-v2.sqlite");
        string suffix = Guid.NewGuid().ToString("N");
        using BenchmarkHostEndpoint socket = new();
        string endpoint = socket.Endpoint;
        time = Stopwatch.GetTimestamp();
        using Process host = StartHost(executable, root, endpoint);
        double startupMs = 0, initializationRpcMs = 0, cleanupMs = 0, manifestEncodeAndWriteMs = 0;
        double? reconnectMs = null, restartLookupMs = null, duplicateAdmissionMs = null;
        ResourceSample? idle = null, last = null;
        List<ResourceSample> resourceSamples = [];
        List<CMakeWorkflowClient> clients = [];
        List<HostOperationSample> operations = [];
        List<object> churn = [];
        List<object> rpcProbes = [];
        List<HostOperationSample> probeWrites = [];
        double operationsWallMs = 0;
        byte[] frame = [];
        using CancellationTokenSource sampling = new();
        Task sampler = Task.CompletedTask;
        Task<string>? stderr = null;
        Task<string>? stdout = null;
        try
        {
            stderr = host.StandardError.ReadToEndAsync();
            stdout = host.StandardOutput.ReadToEndAsync();
            await WaitForListenerAsync(host, endpoint, ct);
            startupMs = Measurement.ElapsedMs(time);
            await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
            idle = ResourceSample.Read(host, sampleTree: true);
            time = Stopwatch.GetTimestamp();
            for (int i = 0; i < options.Clients; i++)
            {
                clients.Add(await CMakeWorkflowClient.ConnectAsync(new(endpoint, root), ct));
            }

            initializationRpcMs = Measurement.ElapsedMs(time);
            long encodeStart = Stopwatch.GetTimestamp();
            frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(dag.Document(build))));
            await File.WriteAllBytesAsync(Path.Combine(root, "workflow.capnp"), frame, ct);
            manifestEncodeAndWriteMs = Measurement.ElapsedMs(encodeStart);
            sampler = SampleAsync();
            if (options.Cache == "warm")
            {
                _ = await RunOperationAsync(clients[0], -1);
            }

            long operationWindow = Stopwatch.GetTimestamp();
            if (options.Clients == 1)
            {
                for (int i = 0; i < options.Operations; i++)
                {
                    operations.Add(await RunOperationAsync(clients[0], i));
                }
            }
            else
            {
                List<HostOperationSample>[] completed = await Task.WhenAll(clients.Select(RunClientAsync));
                operations.AddRange(completed.SelectMany(samples => samples));
            }

            operationsWallMs = Measurement.ElapsedMs(operationWindow);
            if (options.RpcProbes > 0)
            {
                await ProbeRpcAsync();
            }

            if (options.Reconnect || options.Restart)
            {
                string request = RequestId(0);
                HostOperationSample original = operations.First(sample => sample.Number == 0);
                time = Stopwatch.GetTimestamp();
                await using CMakeWorkflowClient reconnected = await CMakeWorkflowClient.ConnectAsync(new(endpoint, root), ct);
                OperationSnapshot found = await reconnected.Operations.FindAsync(request, ct);
                if (found.OperationId != original.OperationId || found.State != "succeeded")
                {
                    throw new InvalidDataException("Reconnection did not locate the original terminal operation.");
                }

                reconnectMs = Measurement.ElapsedMs(time);
                string manifest = Path.Combine(root, "workflow.capnp");
                byte[] bytes = await File.ReadAllBytesAsync(manifest, ct);
                time = Stopwatch.GetTimestamp();
                WorkflowOperation already = await reconnected.Executions.StartAsync(
                    ExecutionOptions(0, manifest, Convert.ToHexString(SHA256.HashData(bytes))), ct);
                if (already.OperationId != original.OperationId)
                {
                    throw new InvalidDataException("Identical admission committed a second operation.");
                }

                duplicateAdmissionMs = Measurement.ElapsedMs(time);
            }

            if (options.Churn)
            {
                string manifest = Path.Combine(root, "workflow.capnp");
                string digest = Convert.ToHexString(SHA256.HashData(frame));
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    long cycle = Stopwatch.GetTimestamp();
                    await using CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectAsync(new(endpoint, root), ct);
                    double connectMs = Measurement.ElapsedMs(cycle);
                    WorkflowOperation completed = client.Operations.GetHandle(operations[0].OperationId);
                    _ = await client.History.GetOperationRunsAsync(completed.OperationId, ct);
                    OperationArtifactList artifacts = await completed.ListArtifactsAsync(ct);
                    OperationArtifactInfo entry = artifacts.Artifacts.First(item => item.Size > 0);
                    const int bytesPerProbe = 256;
                    _ = await completed.ReadArtifactChunkAsync(entry, 0, (int)Math.Min(entry.Size, bytesPerProbe), ct);
                    WorkflowOperation cancel = await client.Executions.StartAsync(ExecutionOptions(options.Operations + attempt,
                        manifest, digest), ct);
                    using CancellationTokenSource cycleDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cycleDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                    CancellationToken cycleToken = cycleDeadline.Token;
                    while ((await cancel.ReadEventsAsync(0, ct: cycleToken)).Events.Count == 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(10), cycleToken);
                    }

                    long cancellation = Stopwatch.GetTimestamp();
                    CancellationReceipt receipt = await cancel.RequestCancellationAsync(0, cycleToken);
                    double cancelMs = Measurement.ElapsedMs(cancellation);
                    OperationSnapshot terminal = await cancel.WaitForCompletionAsync(TimeSpan.FromMilliseconds(10), cycleToken);
                    churn.Add(new
                    {
                        attempt,
                        connectMs,
                        cancelMs,
                        receipt.Requested,
                        terminal.State,
                        elapsedMs = Measurement.ElapsedMs(cycle)
                    });
                }
            }

            last = ResourceSample.Read(host, sampleTree: true);
            await sampling.CancelAsync();
            await sampler;
            long cleanupStart = Stopwatch.GetTimestamp();
            await CloseClientsAsync();
            await Measurement.StopAsync(host);
            _ = await Task.WhenAll(stderr, stdout);
            cleanupMs = Measurement.ElapsedMs(cleanupStart);

            if (options.Restart)
            {
                using BenchmarkHostEndpoint restartedSocket = new();
                string restartedEndpoint = restartedSocket.Endpoint;
                time = Stopwatch.GetTimestamp();
                using Process restarted = StartHost(executable, root, restartedEndpoint);
                Task<string> restartError = restarted.StandardError.ReadToEndAsync();
                Task<string> restartOutput = restarted.StandardOutput.ReadToEndAsync();
                try
                {
                    await WaitForListenerAsync(restarted, restartedEndpoint, ct);
                    await using CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectAsync(new(restartedEndpoint, root), ct);
                    OperationSnapshot prior = await client.Operations.FindAsync(RequestId(0), ct);
                    OperationReportSnapshot report = await client.Operations.GetHandle(prior.OperationId).GetReportAsync(ct);
                    if (prior.OperationId != operations[0].OperationId || report.Revision != operations[0].ReportRevision)
                    {
                        throw new InvalidDataException("Restart did not preserve terminal evidence.");
                    }

                    restartLookupMs = Measurement.ElapsedMs(time);
                }
                finally
                {
                    await Measurement.StopAsync(restarted);
                    _ = await Task.WhenAll(restartError, restartOutput);
                }
            }
        }
        finally
        {
            await sampling.CancelAsync();
            try
            {
                try { await sampler; }
                finally { await CloseClientsAsync(); }
            }
            finally
            {
                await Measurement.StopAsync(host);
                if (stderr is not null)
                {
                    string log = await stderr;
                    if (!string.IsNullOrWhiteSpace(log))
                    {
                        await File.WriteAllTextAsync(Path.Combine(options.Output, "host-" + suffix[..8] + ".stderr.log"), log);
                    }
                }

                if (stdout is not null)
                {
                    _ = await stdout;
                }
            }
        }

        using SqliteConnection ledger = new(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await ledger.OpenAsync(ct);
        using SqliteCommand pragma = ledger.CreateCommand();
        pragma.CommandText = "PRAGMA user_version";
        long userVersion = (long)(await pragma.ExecuteScalarAsync(ct) ?? throw new InvalidDataException("Ledger user_version is missing."));
        pragma.CommandText = "PRAGMA journal_mode";
        string? ledgerJournalMode = (string?)await pragma.ExecuteScalarAsync(ct);
        return new
        {
            cliMs,
            startupMs,
            initializeMs,
            initializationRpcMs,
            cleanupMs,
            reconnectMs,
            restartLookupMs,
            duplicateAdmissionMs,
            userVersion,
            ledgerJournalMode,
            idle,
            last,
            sampleIntervalMs = 50,
            resourceSamples,
            peakObservedHostRssBytes = resourceSamples.Max(sample => sample.ResidentBytes),
            peakObservedTreeRssBytes = resourceSamples.Max(sample => sample.VisibleTreeResidentBytes),
            peakObservedDescendants = resourceSamples.Max(sample => sample.VisibleDescendants),
            ledgerBytes = FileSize(database),
            walBytesAfterShutdown = FileSize(database + "-wal"),
            executionDocumentBytesAfterShutdown = DirectorySize(Path.Combine(root, ".cmakeworkflow", "execution-documents")),
            historyBytes = FileSize(Path.Combine(root, "history.sqlite")),
            rootBytes = DirectorySize(root),
            operations,
            operationsWallMs,
            operationsPerSecond = operations.Count * 1000.0 / operationsWallMs,
            latency = new
            {
                admission = LatencySummary.From(operations.Select(sample => sample.AdmissionRpcMs)),
                terminalObservedIncludingAdmission = LatencySummary.From(operations.Select(sample => sample.TerminalObservedMs)),
                report = LatencySummary.From(operations.Select(sample => sample.ReportRpcMs)),
                historyWait = LatencySummary.From(operations.Select(sample => sample.HistoryObservedMs)),
                historyQuery = LatencySummary.From(operations.Select(sample => sample.HistoryQueryMs)),
                status = LatencySummary.From(operations.Select(sample => sample.StatusRpcMs)),
                events = LatencySummary.From(operations.Select(sample => sample.EventReadRpcMs))
            },
            rpcProbes,
            probeWrites,
            churn
        };

        async Task SampleAsync()
        {
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(50));
            do
            {
                ResourceSample sample = ResourceSample.Read(host, sampleTree: true);
                resourceSamples.Add(sample);
                if (options.RssLimitMb > 0 && (sample.VisibleTreeResidentBytes ?? sample.ResidentBytes) >
                    options.RssLimitMb * 1_048_576L)
                {
                    await deadline.CancelAsync();
                    return;
                }

                try
                {
                    if (!await timer.WaitForNextTickAsync(sampling.Token))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (sampling.IsCancellationRequested) { return; }
            }
            while (true);
        }

        async Task ProbeRpcAsync()
        {
            string anchor = operations[0].OperationId;
            while ((await clients[0].GetHostStatusAsync(ct)).Operations.Count != 0)
            {
                await Task.Delay(10, ct);
            }
            int writerCompleted = 0;
            int stopWriter = 0;
            await ProbeWaveAsync("idle", "status", async client =>
                { _ = await client.Operations.GetHandle(anchor).GetSnapshotAsync(ct); }, null);
            await ProbeWaveAsync("idle", "report", async client =>
                { _ = await client.Operations.GetHandle(anchor).GetReportAsync(ct); }, null);
            await ProbeWaveAsync("idle", "history", async client =>
                { _ = await client.History.GetOperationRunsAsync(anchor, ct); }, null);

            await using CMakeWorkflowClient writer = await CMakeWorkflowClient.ConnectAsync(new(endpoint, root), ct);
            Task writes = WriteOperationsAsync();
            try
            {
                await ProbeWaveAsync("concurrent-writer", "status", async client =>
                    { _ = await client.Operations.GetHandle(anchor).GetSnapshotAsync(ct); }, writes);
                await ProbeWaveAsync("concurrent-writer", "report", async client =>
                    { _ = await client.Operations.GetHandle(anchor).GetReportAsync(ct); }, writes);
                await ProbeWaveAsync("concurrent-writer", "history", async client =>
                    { _ = await client.History.GetOperationRunsAsync(anchor, ct); }, writes);
            }
            finally
            {
                Volatile.Write(ref stopWriter, 1);
                await writes;
            }

            async Task WriteOperationsAsync()
            {
                // One additional client, bounded by the existing operation budget. Finish an
                // admitted operation before stopping; never abort the writer by dropping the RPC.
                for (int i = 0; i < options.Operations && Volatile.Read(ref stopWriter) == 0; i++)
                {
                    probeWrites.Add(await RunOperationAsync(writer, options.Operations + i));
                    _ = Interlocked.Increment(ref writerCompleted);
                }
            }

            async Task ProbeWaveAsync(string phase, string operation, Func<CMakeWorkflowClient, Task> call, Task? writerTask)
            {
                int completedBefore = Volatile.Read(ref writerCompleted);
                bool writerActiveAtStart = writerTask is { IsCompleted: false };
                ResourceSample before = ResourceSample.Read(host, sampleTree: true);
                long started = Stopwatch.GetTimestamp();
                double[][] elapsed = await Task.WhenAll(clients.Select(async client =>
                {
                    double[] durations = new double[options.RpcProbes];
                    for (int i = 0; i < durations.Length; i++)
                    {
                        long begin = Stopwatch.GetTimestamp();
                        await call(client);
                        durations[i] = Measurement.ElapsedMs(begin);
                    }
                    return durations;
                }));
                double wallMs = Measurement.ElapsedMs(started);
                ResourceSample after = ResourceSample.Read(host, sampleTree: true);
                double[] samples = [.. elapsed.SelectMany(client => client)];
                rpcProbes.Add(new
                {
                    phase,
                    operation,
                    readers = clients.Count,
                    writerClients = writerTask is null ? 0 : 1,
                    writerActiveAtStart,
                    writerActiveAtEnd = writerTask is { IsCompleted: false },
                    completedWriterOperations = Volatile.Read(ref writerCompleted) - completedBefore,
                    wallMs,
                    requestsPerSecond = samples.Length * 1000.0 / wallMs,
                    latency = LatencySummary.From(samples),
                    samples,
                    before,
                    after
                });
            }
        }

        async Task CloseClientsAsync()
        {
            while (clients.Count > 0)
            {
                CMakeWorkflowClient client = clients[^1];
                clients.RemoveAt(clients.Count - 1);
                await client.DisposeAsync();
            }
        }

        async Task<List<HostOperationSample>> RunClientAsync(CMakeWorkflowClient client, int clientIndex)
        {
            List<HostOperationSample> samples = [];
            for (int i = clientIndex; i < options.Operations; i += options.Clients)
            {
                samples.Add(await RunOperationAsync(client, i));
            }

            return samples;
        }

        async Task<HostOperationSample> RunOperationAsync(CMakeWorkflowClient client, int index)
        {
            long start = Stopwatch.GetTimestamp();
            string file = Path.Combine(root, "workflow.capnp");

            string digest = Convert.ToHexString(SHA256.HashData(frame));
            double preparation = Measurement.ElapsedMs(start);
            start = Stopwatch.GetTimestamp();
            WorkflowOperation operation = await client.Executions.StartAsync(ExecutionOptions(index, file, digest), ct);
            double admission = Measurement.ElapsedMs(start);
            int expected = dag.Selection.Length == 0 ? dag.Spec.Nodes : Engine.Plan(dag, dag.Document(build));
            return await ObserveAsync(operation, client.History, index, expected, frame.Length, preparation, admission, start, ct);
        }

        ExecutionStartOptions ExecutionOptions(int index, string file, string digest) =>
            new(BinaryWorkflowSubmission.Domain, RequestId(index), file, digest, dag.Spec.Jobs,
                Path.Combine(root, FormattableString.Invariant($"run-{index}")))
            {
                Only = dag.Selection.Length == 0 ? null : [.. dag.Selection.Select(node => dag.Ids[node])],
                HistoryPolicy = new(HistoryPolicyMode.ExplicitDatabase, Path.Combine(root, "history.sqlite"))
            };
    }

    internal static async Task<HostOperationSample> ObserveAsync(WorkflowOperation operation, HistoryService historyService, int index,
        int expected, int manifestBytes, double preparation, double admission, long start, CancellationToken ct)
    {
        try
        {
            OperationSnapshot terminal = await operation.WaitForCompletionAsync(TimeSpan.FromMilliseconds(10), ct);
            double terminalMs = Measurement.ElapsedMs(start);
            if (terminal.State != "succeeded")
            {
                OperationReportSnapshot failed = await operation.GetReportAsync(ct);
                throw new InvalidDataException(failed.Report.GetRawText());
            }

            start = Stopwatch.GetTimestamp();
            OperationReportSnapshot result = await operation.GetReportAsync(ct);
            double report = Measurement.ElapsedMs(start);
            JsonElement[] nodes = [.. result.Report.GetProperty("nodes").EnumerateArray()];
            if (nodes.Length != expected || nodes.Any(node => node.GetProperty("status").GetString() != "succeeded"))
            {
                throw new InvalidDataException("Terminal evidence does not match the expected completed node count.");
            }

            start = Stopwatch.GetTimestamp();
            HistoryIndexStatus history = await operation.WaitForHistoryAsync(TimeSpan.FromMilliseconds(10), ct);
            double historyMs = Measurement.ElapsedMs(start);
            if (history.State != HistoryIndexState.Indexed)
            {
                throw new InvalidDataException($"History did not index terminal evidence: {history.DiagnosticCode ?? history.State.ToString()}");
            }

            start = Stopwatch.GetTimestamp();
            OperationHistoryRuns indexed = await historyService.GetOperationRunsAsync(operation.OperationId, ct);
            double historyQueryMs = Measurement.ElapsedMs(start);
            if (indexed.Runs.Count == 0)
            {
                throw new InvalidDataException("History index omitted the completed operation.");
            }

            start = Stopwatch.GetTimestamp();
            _ = await operation.GetSnapshotAsync(ct);
            double rpc = Measurement.ElapsedMs(start);
            start = Stopwatch.GetTimestamp();
            int eventCount = 0;
            long cursor = 0;
            EventPage page;
            do
            {
                page = await operation.ReadEventsAsync(cursor, ct: ct);
                eventCount += page.Events.Count;
                if (page.HasMore && page.NextSequence <= cursor)
                {
                    throw new InvalidDataException("Event cursor did not advance.");
                }

                cursor = page.NextSequence;
            }
            while (page.HasMore);

            double eventRpc = Measurement.ElapsedMs(start);
            return new(index, nodes.Length, manifestBytes, preparation, admission, terminalMs, report, historyMs, historyQueryMs,
                rpc, eventRpc, eventCount, Span(Timestamp(result.Report, "startedAt"), Timestamp(result.Report, "finishedAt")),
                Span(nodes.Min(node => Timestamp(node, "startedAt")),
                    nodes.Max(node => Timestamp(node, "finishedAt"))), operation.OperationId, result.Revision);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(5));
            _ = await operation.RequestCancellationAsync(0, cleanup.Token);
            _ = await operation.WaitForCompletionAsync(ct: cleanup.Token);
            throw;
        }
    }

    private static string RequestId(int index) => FormattableString.Invariant($"benchmark-{index}");
    private static Process StartHost(string executable, string root, string endpoint) =>
        Process.Start(Measurement.StartInfo(executable, ["host", "serve", "--endpoint", endpoint], root)) ??
            throw new IOException("Unable to launch Host.");

    internal static async Task WaitForListenerAsync(Process host, string endpoint, CancellationToken ct)
    {
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            startup.Token.ThrowIfCancellationRequested();
            if (host.HasExited)
            {
                throw new InvalidDataException($"Host exited before transport readiness: {host.ExitCode}.");
            }

            using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(250));
            try
            {
                await using Stream probe = await CMakeWorkflow.Host.Transport.LocalTransport.ConnectAsync(endpoint, attempt.Token);
                return;
            }
            catch (Exception error) when (!startup.IsCancellationRequested &&
                                          error is IOException or System.Net.Sockets.SocketException or OperationCanceledException)
            {
                await Task.Delay(1, startup.Token);
            }
        }
    }

    private static DateTimeOffset? Timestamp(JsonElement item, string key) =>
        item.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out DateTimeOffset timestamp) ? timestamp : null;

    private static double? Span(DateTimeOffset? start, DateTimeOffset? end) =>
        end >= start ? (end - start)?.TotalMilliseconds : null;

    private static long FileSize(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static long DirectorySize(string path) => !Directory.Exists(path) ? 0 :
        Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(FileSize);
}
