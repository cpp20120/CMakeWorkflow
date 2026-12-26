using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Host.Tests.Transport;

// Runs the actual CLI executable (managed apphost or production NativeAOT), not an in-process HostServer.
internal static class DaemonAcceptanceTests
{
    internal static async Task RunAsync(string executable)
    {
        string cli = Path.GetFullPath(executable);
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(5));
        CancellationToken ct = deadline.Token;
        DirectoryInfo root = Directory.CreateTempSubdirectory("cmw-d-");
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(root.FullName,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            await VerifyBuildsAsync(cli, root.FullName, ct);
            await VerifyRestartAsync(cli, root.FullName, graceful: false, ct);
            if (!OperatingSystem.IsWindows())
            {
                await VerifyRestartAsync(cli, root.FullName, graceful: true, ct);
            }
            else
            {
                Console.WriteLine("P10.D Windows SCM graceful stop requires live same-user service acceptance.");
            }

            Console.WriteLine(
                "PASS P10.D external daemon builds, nested parallelism, queued cancellation, restart and explicit retry");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    // Explicit operator-only use: the fixed service must have been installed under an isolated build identity.
    // Do not invoke this against a valuable or shared Host. Preserve the workspace as durable evidence.
    internal static async Task RunServiceManagerAsync(string executable, string endpoint)
    {
        string cli = Path.GetFullPath(executable);
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(8));
        CancellationToken ct = deadline.Token;
        DirectoryInfo root = Directory.CreateTempSubdirectory("cmw-service-live-");
        Console.WriteLine("Service-manager acceptance evidence: " + root.FullName);
        _ = await RunCheckedAsync(cli, ["host", "service", "status"], ct);
        Fixture active = await CreateProcessAsync(root.FullName, "service-active", ct);
        Fixture waiting = await CreateProcessAsync(root.FullName, "service-waiting", ct);
        try
        {
            string activeId;
            string waitingId;
            int oldPid;
            await using (CMakeWorkflowClient first = await ConnectAsync(null, endpoint, active.Workspace, ct))
            await using (CMakeWorkflowClient second = await ConnectAsync(null, endpoint, waiting.Workspace, ct))
            {
                HostDaemonStatus initial = await first.GetHostStatusAsync(ct);
                oldPid = initial.ProcessId;
                Check(initial.Operations.Count == 0 && initial.Resources is
                { CpuBudget: 4, BuildParallelism: 2, AvailablePermits: 4, QueuedPermits: 0 },
                    "Use an idle isolated service installed with --cpu-budget 4 --build-parallelism 2 --queue-permits 8.");
                WorkflowOperation one = await first.Executions.StartAsync(active.Request, ct);
                activeId = one.OperationId;
                await UntilAsync(() => File.Exists(active.Started), ct);
                WorkflowOperation two = await second.Executions.StartAsync(waiting.Request, ct);
                waitingId = two.OperationId;
                Check((await two.GetSnapshotAsync(ct)).State == "accepted_not_dispatched" && !File.Exists(waiting.Started),
                    "Service-manager acceptance did not retain an undispatched request.");
            }

            using (Process old = Process.GetProcessById(oldPid))
            {
                VerifyServiceExecutable(old, cli);
                _ = await RunCheckedAsync(cli, ["host", "service", "stop", "--yes"], ct);
                await old.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            }

            Check(!File.Exists(active.Finished) && !File.Exists(waiting.Started), "Service stop permitted an unapproved effect.");
            if (!OperatingSystem.IsWindows())
            {
                Check(!Path.Exists(endpoint), "Service stop left the owned Unix endpoint behind.");
            }

            _ = await RunCheckedAsync(cli, ["host", "service", "start", "--yes"], ct);
            await using CMakeWorkflowClient recovered = await ConnectAsync(null, endpoint, active.Workspace, ct);
            await using CMakeWorkflowClient queued = await ConnectAsync(null, endpoint, waiting.Workspace, ct);
            HostDaemonStatus restarted = await queued.GetHostStatusAsync(ct);
            using (Process current = Process.GetProcessById(restarted.ProcessId))
            {
                VerifyServiceExecutable(current, cli);
            }

            Check(restarted.ProcessId != oldPid && restarted.Operations.Count == 0 && restarted.Resources is
            { AvailablePermits: 4, QueuedPermits: 0 }, "Restart automatically replayed work or reused in-memory permits.");
            OperationSnapshot interrupted = await recovered.Operations.FindAsync(active.Request.ClientRequestId, ct);
            OperationSnapshot saved = await queued.Operations.FindAsync(waiting.Request.ClientRequestId, ct);
            Check(interrupted.OperationId == activeId && interrupted.State == "canceled" &&
                  saved.OperationId == waitingId && saved.State == "accepted_not_dispatched" && !File.Exists(waiting.Started),
                "Service manager did not preserve the graceful drain and durable restart contract.");
            await waiting.ReleaseAsync(ct);
            WorkflowOperation retry = await queued.Executions.StartAsync(waiting.Request, ct);
            Check(retry.OperationId == waitingId && (await retry.WaitForCompletionAsync(ct: ct)).State == "succeeded" &&
                  await File.ReadAllTextAsync(waiting.Started, ct) == "started" && File.Exists(waiting.Finished) &&
                  await File.ReadAllTextAsync(active.Started, ct) == "started" && !File.Exists(active.Finished),
                "Explicit same-ID retry after a service restart did not complete exactly once.");
            Console.WriteLine($"PASS P10 live service-manager stop/restart, active {activeId}, waiting {waitingId}, original and restarted PIDs {oldPid}/{restarted.ProcessId}.");
        }
        finally
        {
            // In a failed acceptance, bounded gates can exit. Retain all workspaces/ledger evidence for inspection.
            await active.ReleaseAsync(CancellationToken.None);
            await waiting.ReleaseAsync(CancellationToken.None);
        }
    }

    private static void VerifyServiceExecutable(Process process, string expected)
    {
        string? actual = process.MainModule?.FileName;
        Check(actual is not null && string.Equals(Path.GetFullPath(actual), expected,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            "Service is not executing the installed bundle: " + actual + " != " + expected);
    }

    private static async Task VerifyBuildsAsync(string cli, string root, CancellationToken ct)
    {
        Fixture a = await CreateBuildAsync(root, "build-a", ct);
        Fixture b = await CreateBuildAsync(root, "build-b", ct);
        Fixture c = await CreateBuildAsync(root, "build-c", ct);
        Fixture canceled = await CreateProcessAsync(root, "build-canceled", ct);
        string endpoint = Endpoint(root);
        using Process host = StartHost(cli, endpoint);
        try
        {
            await using CMakeWorkflowClient first = await ConnectAsync(host, endpoint, a.Workspace, ct);
            await using CMakeWorkflowClient second = await ConnectAsync(host, endpoint, b.Workspace, ct);
            await using CMakeWorkflowClient third = await ConnectAsync(host, endpoint, c.Workspace, ct);
            await using CMakeWorkflowClient fourth = await ConnectAsync(host, endpoint, canceled.Workspace, ct);
            WorkflowOperation one = await first.Executions.StartAsync(a.Request, ct);
            WorkflowOperation two = await second.Executions.StartAsync(b.Request, ct);
            // Both native build targets compile and execute a real C++ binary, then wait at independent gates.
            await UntilAsync(() => File.Exists(a.Started) && File.Exists(b.Started), ct);
            WorkflowOperation three = await third.Executions.StartAsync(c.Request, ct);
            WorkflowOperation duplicate = await third.Executions.StartAsync(c.Request, ct);
            WorkflowOperation canceledWaiter = await fourth.Executions.StartAsync(canceled.Request, ct);
            Check(three.OperationId == duplicate.OperationId, "duplicate waiting request changed identity");
            HostDaemonStatus busy = await first.GetHostStatusAsync(ct);
            Check(busy.ProcessId == host.Id && busy.Resources is
            { CpuBudget: 4, BuildParallelism: 2, AvailablePermits: 0, QueuedPermits: 6 } &&
                  busy.Operations.Count == 4 &&
                  busy.Operations.Count(x => x.State == "executing" && x.RequestedPermits == 2) == 2 &&
                  busy.Operations.Any(x =>
                      x.OperationId == three.OperationId && x.State == "waiting" && x.RequestedPermits == 2) &&
                  busy.Operations.Any(x =>
                      x.OperationId == canceledWaiter.OperationId && x.State == "waiting" && x.RequestedPermits == 4),
                "expected two real builds and two weighted waiters on the external Host");
            Check(!File.Exists(c.Started) && !Directory.Exists(c.Request.ResultsDirectory),
                "queued build entered the runner");
            string json = await RunCheckedAsync(cli,
                ["host", "status", "--endpoint", endpoint, "--workspace", a.Workspace, "--json"], ct);
            using (JsonDocument snapshot = JsonDocument.Parse(json))
            {
                Check(snapshot.RootElement.GetProperty("processId").GetInt32() == host.Id &&
                      snapshot.RootElement.GetProperty("resources").GetProperty("queuedPermits").GetInt64() == 6,
                    "external CLI did not observe the same Host budget");
            }

            _ = await canceledWaiter.RequestCancellationAsync(0, ct);
            await UntilAsync(async () =>
            {
                HostDaemonStatus status = await first.GetHostStatusAsync(ct);
                return status.Resources is { QueuedPermits: 2 } &&
                       status.Operations.All(x => x.OperationId != canceledWaiter.OperationId);
            }, ct);
            Check(
                (await canceledWaiter.GetSnapshotAsync(ct)).State == "cancel_requested" &&
                !File.Exists(canceled.Started),
                "queued cancellation entered the process runner or lost durable intent");

            await a.ReleaseAsync(ct);
            await UntilAsync(() => File.Exists(c.Started), ct);
            Check(!File.Exists(b.Finished), "third build required both previous workflows to finish");
            await b.ReleaseAsync(ct);
            await c.ReleaseAsync(ct);
            foreach (WorkflowOperation operation in new[] { one, two, three })
            {
                Check((await operation.WaitForCompletionAsync(ct: ct)).State == "succeeded",
                    "native build did not finalize successfully");
                OperationReportSnapshot report = await operation.GetReportAsync(ct);
                string?[] args =
                [
                    .. report.Report.GetProperty("nodes")[0].GetProperty("arguments").EnumerateArray()
                        .Select(x => x.GetString())
                ];
                int index = Array.IndexOf(args, "--parallel");
                Check(index >= 0 && index + 1 < args.Length && args[index + 1] == "2",
                    "verified CMake command lost nested parallelism limit");
            }

            foreach (Fixture fixture in new[] { a, b, c })
            {
                string started = await File.ReadAllTextAsync(fixture.Started, ct);
                Check(started == "started",
                    $"Build {fixture.Workspace} has unexpected start marker: {JsonSerializer.Serialize(started)}");
                Check(File.Exists(fixture.Finished), $"Build {fixture.Workspace} did not write its finish marker.");
            }

            await UntilAsync(async () =>
            {
                HostDaemonStatus status = await first.GetHostStatusAsync(ct);
                return status.Operations.Count == 0 && status.Resources is { AvailablePermits: 4, QueuedPermits: 0 };
            }, ct);
            Check(!File.Exists(canceled.Started), "canceled queued effect ran after release");
            Console.WriteLine(
                "PASS P10.D simultaneous C++/Ninja builds, verified --parallel and external CLI snapshot");
        }
        finally
        {
            await StopHardAsync(host);
            // Permit a bounded test gate to exit if an OS leaves a descendant after a hard kill.
            await a.ReleaseAsync(CancellationToken.None);
            await b.ReleaseAsync(CancellationToken.None);
            await c.ReleaseAsync(CancellationToken.None);
        }
    }

    private static async Task VerifyRestartAsync(string cli, string root, bool graceful, CancellationToken ct)
    {
        string prefix = graceful ? "signal" : "crash";
        Fixture active = await CreateProcessAsync(root, prefix + "-active", ct);
        Fixture waiting = await CreateProcessAsync(root, prefix + "-waiting", ct);
        string endpoint = Endpoint(root);
        string runningId;
        string waitingId;
        using (Process host = StartHost(cli, endpoint))
        {
            try
            {
                await using (CMakeWorkflowClient first = await ConnectAsync(host, endpoint, active.Workspace, ct))
                await using (CMakeWorkflowClient second = await ConnectAsync(host, endpoint, waiting.Workspace, ct))
                {
                    WorkflowOperation one = await first.Executions.StartAsync(active.Request, ct);
                    runningId = one.OperationId;
                    await UntilAsync(() => File.Exists(active.Started), ct);
                    WorkflowOperation two = await second.Executions.StartAsync(waiting.Request, ct);
                    waitingId = two.OperationId;
                    HostDaemonStatus status = await first.GetHostStatusAsync(ct);
                    Check(status.Resources is { AvailablePermits: 0, QueuedPermits: 4 } &&
                          status.Operations.Any(x => x.OperationId == waitingId && x.State == "waiting"),
                        "restart fixture not queued");
                    Check((await two.GetSnapshotAsync(ct)).State == "accepted_not_dispatched",
                        "queue was prematurely authorized");
                }

                if (graceful)
                {
                    _ = await RunCheckedAsync("/bin/kill",
                        ["-TERM", host.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)], ct);
                    await host.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
                    Check(host.ExitCode == 0 && !File.Exists(endpoint),
                        "SIGTERM did not drain Host and remove its owned endpoint");
                }
                else
                {
                    await StopHardAsync(host);
                }
            }
            finally
            {
                await StopHardAsync(host);
                // A hard-killed process tree is not a quiescence receipt. Any surviving fixture has a bounded gate and can exit.
                await active.ReleaseAsync(CancellationToken.None);
            }
        }

        Check(!File.Exists(waiting.Started), "queued effect ran during shutdown");
        // Never unlink an old potentially occupied socket. After a crash use a fresh endpoint; retain the old ledger.
        string nextEndpoint = graceful ? endpoint : Endpoint(root);
        using Process restarted = StartHost(cli, nextEndpoint);
        try
        {
            await using CMakeWorkflowClient first = await ConnectAsync(restarted, nextEndpoint, active.Workspace, ct);
            await using CMakeWorkflowClient second = await ConnectAsync(restarted, nextEndpoint, waiting.Workspace, ct);
            HostDaemonStatus idle = await second.GetHostStatusAsync(ct);
            Check(
                idle.ProcessId == restarted.Id && idle.Operations.Count == 0 && idle.Resources is
                { AvailablePermits: 4, QueuedPermits: 0 },
                "new Host automatically replayed or inherited in-memory reservations");
            OperationSnapshot interrupted = await first.Operations.FindAsync(active.Request.ClientRequestId, ct);
            Check(
                interrupted.OperationId == runningId && (graceful
                    ? interrupted.State == "canceled"
                    : interrupted.State is "dispatch_authorized" or "cancel_requested" or "failed" or "canceled"),
                "interrupted active operation lost its durable identity or gained unsupported replay permission");
            if (graceful)
            {
                Check(!File.Exists(active.Finished), "SIGTERM permitted the active effect to complete after shutdown");
            }

            OperationSnapshot saved = await second.Operations.FindAsync(waiting.Request.ClientRequestId, ct);
            Check(
                saved.OperationId == waitingId && saved.State == "accepted_not_dispatched" &&
                !File.Exists(waiting.Started),
                "queued acceptance was not retained without dispatch");
            await waiting.ReleaseAsync(ct);
            WorkflowOperation retry = await second.Executions.StartAsync(waiting.Request, ct);
            Check(retry.OperationId == waitingId && (await retry.WaitForCompletionAsync(ct: ct)).State == "succeeded" &&
                  await File.ReadAllTextAsync(waiting.Started, ct) == "started" && File.Exists(waiting.Finished),
                "exact retry after restart did not complete once");
            await UntilAsync(async () =>
            {
                HostDaemonStatus status = await second.GetHostStatusAsync(ct);
                return status.Operations.Count == 0 && status.Resources is { AvailablePermits: 4, QueuedPermits: 0 };
            }, ct);
            Check(await File.ReadAllTextAsync(active.Started, ct) == "started",
                "interrupted operation was automatically repeated");
            Console.WriteLine("PASS P10.D " + prefix +
                              " restart, retained acceptance, no automatic dispatch and exact retry");
        }
        finally
        {
            await StopHardAsync(restarted);
        }
    }

    private static string Endpoint(string root) => OperatingSystem.IsWindows()
        ? @"\\.\pipe\cmakeworkflow-" + Guid.NewGuid().ToString("N")
        : Path.Combine(root, Guid.NewGuid().ToString("N")[..8] + ".sock");

    private static Process StartHost(string cli, string endpoint)
    {
        ProcessStartInfo start = new(cli) { UseShellExecute = false };
        foreach (string arg in new[] { "host", "serve", "--endpoint", endpoint })
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["CMAKEWORKFLOW_HOST_CPU_BUDGET"] = "4";
        start.Environment["CMAKEWORKFLOW_HOST_BUILD_PARALLELISM"] = "2";
        start.Environment["CMAKEWORKFLOW_HOST_QUEUE_PERMITS"] = "8";
        start.Environment["CMAKEWORKFLOW_HOST_LOG_LEVEL"] = "Information";
        return Process.Start(start) ?? throw new InvalidOperationException("Unable to start external Host.");
    }

    private static async Task StopHardAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // Natural exit raced with cleanup.
        }

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task<CMakeWorkflowClient> ConnectAsync(Process? process, string endpoint, string workspace,
        CancellationToken ct)
    {
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            startup.Token.ThrowIfCancellationRequested();
            if (process is { HasExited: true })
            {
                throw new InvalidOperationException($"External Host exited before RPC readiness: {process.ExitCode}.");
            }

            using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                return await CMakeWorkflowClient.ConnectAsync(new(endpoint, workspace), attempt.Token);
            }
            catch (Exception error) when (!startup.IsCancellationRequested &&
                                          error is IOException or SocketException or TimeoutException
                                              or OperationCanceledException)
            {
                await Task.Delay(50, startup.Token);
            }
        }
    }

    private static async Task<Fixture> CreateBuildAsync(string root, string name, CancellationToken ct)
    {
        string workspace = Path.Combine(root, name);
        string source = Path.Combine(workspace, "source");
        string build = Path.Combine(workspace, "build");
        _ = Directory.CreateDirectory(source);
        await WriteGateAsync(source, ct);
        await File.WriteAllTextAsync(Path.Combine(source, "main.cpp"), "int main() { return 0; }\n", ct);
        await File.WriteAllTextAsync(Path.Combine(source, "CMakeLists.txt"), """
                                                                             cmake_minimum_required(VERSION 3.26)
                                                                             project(daemon_probe LANGUAGES CXX)
                                                                             add_executable(probe main.cpp)
                                                                             add_custom_target(effect COMMAND "$<TARGET_FILE:probe>"
                                                                                 COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/gate.cmake"
                                                                                 DEPENDS probe VERBATIM)
                                                                             """, ct);
        string query = Path.Combine(build, ".cmake", "api", "v1", "query");
        _ = Directory.CreateDirectory(query);
        await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
        _ = await RunCheckedAsync("cmake", ["-S", source, "-B", build, "-G", "Ninja", "-DCMAKE_BUILD_TYPE=Debug"], ct);
        JsonNode doc = JsonNode.Parse("""
                                      {"schemaVersion":1,"contexts":{"w":{"buildDirectory":"placeholder","mode":"adopt"}},
                                       "nodes":[{"id":"effect","kind":"invoke","context":"w","target":"effect","timeoutSeconds":150}]}
                                      """)!;
        doc["contexts"]!["w"]!["buildDirectory"] = build;
        return await WriteFixtureAsync(workspace, source, name, "cmake", Encoding.UTF8.GetBytes(doc.ToJsonString()),
            ct);
    }

    private static async Task<Fixture> CreateProcessAsync(string root, string name, CancellationToken ct)
    {
        string workspace = Path.Combine(root, name);
        _ = Directory.CreateDirectory(workspace);
        await WriteGateAsync(workspace, ct);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            domain = "process",
            nodes = new[]
            {
                new
                {
                    id = "effect", executable = "cmake",
                    arguments = new[] { "-P", Path.Combine(workspace, "gate.cmake") },
                    dependencies = Array.Empty<string>(), timeoutSeconds = 150
                }
            }
        });
        return await WriteFixtureAsync(workspace, workspace, name, "process", manifest, ct);
    }

    private static async Task WriteGateAsync(string directory, CancellationToken ct) =>
        await File.WriteAllTextAsync(Path.Combine(directory, "gate.cmake"), """
                                                                            # Exact marker without platform-dependent text-mode line endings.
                                                                            file(APPEND "${CMAKE_CURRENT_LIST_DIR}/started" "started")
                                                                            foreach(attempt RANGE 0 1199)
                                                                                if(EXISTS "${CMAKE_CURRENT_LIST_DIR}/release")
                                                                                    file(WRITE "${CMAKE_CURRENT_LIST_DIR}/finished" "finished")
                                                                                    return()
                                                                                endif()
                                                                                execute_process(COMMAND "${CMAKE_COMMAND}" -E sleep 0.1)
                                                                            endforeach()
                                                                            message(FATAL_ERROR "P10.D gate timed out")
                                                                            """, ct);

    private static async Task<Fixture> WriteFixtureAsync(string workspace, string gate, string name, string domain,
        byte[] manifest, CancellationToken ct)
    {
        string path = Path.Combine(workspace, "workflow.json");
        await File.WriteAllBytesAsync(path, manifest, ct);
        return new(workspace, gate,
            new(domain, name, path, Convert.ToHexString(SHA256.HashData(manifest)), 1,
                Path.Combine(workspace, "results")));
    }

    private static async Task<string> RunCheckedAsync(string executable, string[] arguments, CancellationToken ct)
    {
        ProcessStartInfo start = new(executable)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in arguments)
        {
            start.ArgumentList.Add(arg);
        }

        using Process process =
            Process.Start(start) ?? throw new InvalidOperationException("Cannot launch " + executable);
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            string output = await stdout;
            string error = await stderr;
            Check(process.ExitCode == 0, $"{executable} exited {process.ExitCode}: {output}\n{error}");
            return output;
        }
        finally
        {
            await StopHardAsync(process);
        }
    }

    private static async Task UntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        while (!predicate())
        {
            await Task.Delay(30, ct);
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> predicate, CancellationToken ct)
    {
        while (!await predicate())
        {
            await Task.Delay(30, ct);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed record Fixture(string Workspace, string Gate, ExecutionStartOptions Request)
    {
        internal string Started => Path.Combine(Gate, "started");
        internal string Finished => Path.Combine(Gate, "finished");

        internal Task ReleaseAsync(CancellationToken ct) =>
            File.WriteAllTextAsync(Path.Combine(Gate, "release"), "", ct);
    }
}