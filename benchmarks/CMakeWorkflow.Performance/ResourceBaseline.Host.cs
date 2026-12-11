using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.Client;
using CMakeWorkflow.Developer;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Performance;

internal static partial class ResourceBaseline
{
    private static async Task HostAsync(IReadOnlyList<(string Name, string Path)> variants, string output, CancellationToken ct)
    {
        List<object> observations = [];
        List<object> rpc = [];
        foreach ((string runtime, string cli) in variants)
        {
            await CollectHostAsync(runtime, cli);
        }

        async Task CollectHostAsync(string runtime, string cli)
        {
            using BenchmarkHostEndpoint socket = new();
            string endpoint = socket.Endpoint;
            string root = Directory.CreateDirectory(Path.Combine(output, "scratch", runtime)).FullName;
            string catalog = Path.Combine(root, "catalog");
            string artifacts = Directory.CreateDirectory(Path.Combine(root, "admin-artifacts")).FullName;
            Guid owner = Guid.NewGuid();
            Guid tenant = Guid.NewGuid();
            await RegisterAsync(0);
            string workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
            BinaryWorkflowSubmission.InitializeWorkspace(workspace);
            await PrepareFixtureAsync(Path.Combine(workspace, "fixture"), cli, ct);
            string build = Path.Combine(workspace, "fixture", "build");
            string manifest = Path.Combine(workspace, "large-workflow.json");
            await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(
                SyntheticDag.Generate(Options.Parse(["--nodes", "256"]).Workload).Document(build),
                WorkflowJson.Default.WorkflowDocument), ct);
            ProcessStartInfo start = Measurement.StartInfo(cli, ["host", "serve", "--endpoint", endpoint], root);
            start.Environment["CMAKEWORKFLOW_HOST_WORKSPACE_ADMIN_CATALOG"] = catalog;
            start.Environment["CMAKEWORKFLOW_HOST_WORKSPACE_ADMIN_ARTIFACT_ROOT"] = artifacts;
            long launched = Stopwatch.GetTimestamp();
            using Process host = Process.Start(start) ?? throw new IOException("Unable to start the Host.");
            Task<string> error = host.StandardError.ReadToEndAsync(CancellationToken.None);
            Task<string> stdout = host.StandardOutput.ReadToEndAsync(CancellationToken.None);
            List<CMakeWorkflowClient> clients = [];
            try
            {
                await HostCampaign.WaitForListenerAsync(host, endpoint, ct);
                observations.Add(new { runtime, state = "endpoint-ready", milliseconds = Measurement.ElapsedMs(launched) });
                await WindowAsync("zero-clients", 20);
                foreach (int count in new[] { 1, 4, 8, 16 })
                {
                    while (clients.Count < count)
                    {
                        long connected = Stopwatch.GetTimestamp();
                        clients.Add(await CMakeWorkflowClient.ConnectAsync(new(endpoint, workspace), ct));
                        observations.Add(new
                        {
                            runtime,
                            state = "workspace-connection",
                            count = clients.Count,
                            milliseconds = Measurement.ElapsedMs(connected)
                        });
                    }

                    await WindowAsync("idle-initialized-clients", 5, count);
                    await ExerciseAsync("operations-list", count, 50, async client => { _ = await client.Operations.ListAsync(ct: ct); });
                    await ExerciseAsync("plan-256", count, 8, async client => { _ = await client.Workflows.PlanAsync(manifest, ct); });
                }

                foreach (int count in new[] { 1, 10, 100 })
                {
                    int from = count switch { 1 => 1, 10 => 1, _ => 10 };
                    for (int i = from; i < count; i++)
                    {
                        await RegisterAsync(i);
                    }

                    if ((await clients[0].Workspaces.ListAsync(ct)).Workspaces.Length != count)
                    {
                        throw new InvalidDataException("Host catalog returned an unexpected registered workspace count.");
                    }
                    CommandSample catalogList = await MeasureCommandAsync(cli, ["workspace", "--catalog", catalog, "list"], root, ct);
                    observations.Add(new
                    {
                        runtime,
                        state = "registered-workspaces",
                        count,
                        catalogList,
                        bytes = Directory.EnumerateFiles(catalog, "*", SearchOption.AllDirectories).Sum(name => new FileInfo(name).Length)
                    });
                    await WindowAsync("idle-with-registered-workspaces", 5, count);
                }

                foreach (CMakeWorkflowClient client in clients)
                {
                    await client.DisposeAsync();
                }
                clients.Clear();
                await WindowAsync("disconnected-after-rpc", 20);
                for (int round = 0; round < Repeats; round++)
                {
                    CommandSample sample = await MeasureCommandAsync(cli,
                        ["host", "status", "--endpoint", endpoint, "--workspace", workspace, "--json"], root, ct);
                    observations.Add(new { runtime, state = "cli-existing-host", round, sample });
                }
            }
            finally
            {
                foreach (CMakeWorkflowClient client in clients)
                {
                    await client.DisposeAsync();
                }
                await Measurement.StopAsync(host);
                await File.WriteAllTextAsync(Path.Combine(root, "host.log"), (await error) + (await stdout), CancellationToken.None);
                await Campaign.WriteJsonAsync(Path.Combine(output, "host.json"), observations, CancellationToken.None);
                await Campaign.WriteJsonAsync(Path.Combine(output, "rpc.json"), rpc, CancellationToken.None);
            }

            for (int round = 0; round < Repeats; round++)
            {
                observations.Add(await StdioAsync(runtime, cli, root, round, ct));
            }
            await Campaign.WriteJsonAsync(Path.Combine(output, "host.json"), observations, ct);

            async Task WindowAsync(string state, int seconds, int? count = null)
            {
                long timer = Stopwatch.GetTimestamp();
                List<object> snapshots = [];
                for (int i = 0; i <= seconds; i++)
                {
                    if (i > 0)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    }
                    snapshots.Add(ReadHostPoint(host, timer));
                }
                observations.Add(new { runtime, state, count, seconds, snapshots });
            }

            Task RegisterAsync(int index) => VerifyAsync(cli,
                ["workspace", "--catalog", catalog, "create", FormattableString.Invariant($"workspace-{index}"),
                    "--tenant", tenant.ToString(), "--owner", owner.ToString(), "--operation", Guid.NewGuid().ToString()], root, ct);

            async Task ExerciseAsync(string operation, int count, int iterations, Func<CMakeWorkflowClient, Task> call)
            {
                await Task.WhenAll(clients.Select(call));
                long timer = Stopwatch.GetTimestamp();
                double[][] elapsed = await Task.WhenAll(clients.Select(async client =>
                {
                    double[] durations = new double[iterations];
                    for (int i = 0; i < iterations; i++)
                    {
                        long begin = Stopwatch.GetTimestamp();
                        await call(client);
                        durations[i] = Measurement.ElapsedMs(begin);
                    }
                    return durations;
                }));
                double wall = Measurement.ElapsedMs(timer);
                double[] samples = [.. elapsed.SelectMany(client => client).Order()];
                rpc.Add(new
                {
                    runtime,
                    operation,
                    count,
                    wall,
                    requests = samples.Length,
                    samples,
                    throughput = samples.Length * 1000 / wall,
                    p50 = Percentile(samples, .50),
                    p95 = Percentile(samples, .95),
                    p99 = Percentile(samples, .99),
                    maximum = samples[^1]
                });
                await Campaign.WriteJsonAsync(Path.Combine(output, "rpc.json"), rpc, ct);
            }
        }

        string embeddedRoot = Directory.CreateDirectory(Path.Combine(output, "scratch", "embedded")).FullName;
        using Process self = Process.GetCurrentProcess();
        for (int round = -Warmup; round < Repeats; round++)
        {
            long started = Stopwatch.GetTimestamp();
            ManagedSample before = ManagedSample.Read();
            object processBefore = ReadHostPoint(self, started);
            await using LocalDeveloperHost embedded = await LocalDeveloperHost.OpenAsync(embeddedRoot, ct);
            double startupMs = Measurement.ElapsedMs(started);
            _ = await embedded.Client.Operations.ListAsync(ct: ct);
            if (round >= 0)
            {
                observations.Add(new
                {
                    runtime = "embedded-framework-dependent",
                    state = "embedded-initialized",
                    round,
                    startupMs,
                    processBefore,
                    processAfter = ReadHostPoint(self, started),
                    before,
                    after = ManagedSample.Read()
                });
            }
        }
        await Campaign.WriteJsonAsync(Path.Combine(output, "host.json"), observations, ct);
    }

    private static object ReadHostPoint(Process process, long started)
    {
        string path = "/proc/" + process.Id.ToString(CultureInfo.InvariantCulture) + "/smaps_rollup";
        Dictionary<string, long> memory = OperatingSystem.IsLinux() ? ResourceSample.ReadCounters(path) : [];
        long? Kibi(string name) => memory.TryGetValue(name, out long value) ? value * 1024 : null;
        return new
        {
            milliseconds = Measurement.ElapsedMs(started),
            resource = ResourceSample.Read(process, sampleTree: true),
            pssBytes = Kibi("Pss"),
            privateCleanBytes = Kibi("Private_Clean"),
            privateDirtyBytes = Kibi("Private_Dirty")
        };
    }

    private static async Task<object> StdioAsync(string runtime, string cli, string root, int round, CancellationToken ct)
    {
        ProcessStartInfo start = Measurement.StartInfo(cli, ["host", "serve", "--stdio"], root);
        start.RedirectStandardInput = true;
        long timer = Stopwatch.GetTimestamp();
        using Process process = Process.Start(start) ?? throw new IOException("Unable to start stdio Host.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await Task.Delay(250, ct);
            object idle = ReadHostPoint(process, timer);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            return new
            {
                runtime,
                state = "stdio-without-session",
                round,
                idle,
                elapsedMsIncluding250msWindow = Measurement.ElapsedMs(timer),
                status = process.ExitCode,
                stdoutBytes = (await stdout).Length,
                stderrBytes = (await stderr).Length
            };
        }
        finally
        {
            await Measurement.StopAsync(process);
        }
    }

    private static double Percentile(double[] sorted, double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
}
