using System.Text.Json;
using System.Diagnostics;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Host.Workflows;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Tests.Execution;

internal static class DockerRecoveryTests
{
    internal static async Task RunAsync(bool live)
    {
        string operation = Guid.NewGuid().ToString("N");
        string name = DockerProcessAdapter.Identity(operation);
        DockerIntent pending = new(operation, "create", "nonce", null, "interrupted", null);
        DockerExecutionSpec spec = new(ContainerCreate)
        {
            Backend = DockerBackend.EngineHttp,
            DaemonId = "expected",
            CleanupOnExit = true
        };
        EngineObject member = new(new string('b', 64), name + "-db-1", null, null,
            "running", name, "db", "2.40", "1", new string('c', 64));
        Check(ComposeOwnership.Matches(member, member.Id, name, false));
        Check(!ComposeOwnership.Matches(member with { Component = "other" }, member.Id, name, false));
        Check(!ComposeOwnership.Matches(member with { ConfigHash = null }, member.Id, name, false));
        Check(!ComposeOwnership.Matches(member with { Name = name + "_foreign" }, member.Id, name, true));
        using JsonDocument volume = JsonDocument.Parse("""
            {"Name":"v","Scope":"local","Driver":"local",
             "Labels":{"org.cmakeworkflow.run":"run","org.cmakeworkflow.intent":"replaced"}}
            """);
        try
        {
            EngineHttp.RequireVolume(volume.RootElement, "v", "run");
            throw new InvalidOperationException("Volume substitution was accepted.");
        }
        catch (InvalidDataException)
        {
        }

        using FakeEngine engine = new();
        string? status = null;
        void Record(string state, string? resource, string? diagnostic) => status = state;
        async Task SweepAsync() => await DockerMaintenance.ApplyAsync(engine, pending, spec, Record, CancellationToken.None);
        await SweepAsync();
        Check(status == "interrupted" && engine.Removals == 0);
        string id = new('a', 64);
        engine.Current = new(id, name, name, "wrong", "running");
        await SweepAsync();
        Check(status == "orphaned" && engine.Removals == 0);
        engine.Current = engine.Current with { Token = "nonce" };
        engine.Disconnect = true;
        try
        {
            await SweepAsync();
            throw new InvalidOperationException("Lost response reported as success.");
        }
        catch (HttpRequestException)
        {
            Check(status != "completed");
        }

        pending = pending with { Resource = id };
        await SweepAsync();
        await SweepAsync();
        Check(status == "completed" && engine.Removals == 1);
        Console.WriteLine("PASS simulated interrupted creation, ownership mismatch and lost delete response");
        if (live && OperatingSystem.IsLinux())
        {
            await LiveAsync();
        }
    }

    private static async Task LiveAsync()
    {
        const string endpoint = "unix:///var/run/docker.sock";
        using EngineHttp engine = new(endpoint);
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        EngineCapabilities caps = await engine.ConnectAsync(null, deadline.Token);
        try
        {
            _ = await engine.ConnectAsync("different-daemon", deadline.Token);
            throw new InvalidOperationException("Wrong daemon was admitted.");
        }
        catch (InvalidDataException)
        {
        }

        DockerExecutionSpec create = new(NetworkCreate)
        {
            Backend = DockerBackend.EngineHttp,
            Endpoint = endpoint,
            DaemonId = caps.ID,
            CleanupOnExit = true
        };
        DockerExecutionSpec startContainer = create with { Kind = ContainerStart, CleanupOnExit = false };
        DockerExecutionSpec volume = startContainer with { Kind = VolumeCreate };
        DockerWorkflowDefinition graph = new([
            new("volume") { Docker = volume },
            new("verify-volume") { Docker = volume with { Kind = VolumeInspect }, Dependencies = ["volume"] },
            new("delete-volume")
            {
                Docker = volume with { Kind = VolumeRemove, AuthorizeRemoval = true },
                Dependencies = ["verify-volume"]
            },
            new("image") { Docker = create with { Kind = ImageInspect, CleanupOnExit = false, Image = "busybox:1.37" }, Dependencies = ["delete-volume"] },
            new("create") { Docker = create, Dependencies = ["image"] },
            new("inspect")
            {
                Docker = create with { Kind = NetworkInspect, CleanupOnExit = false },
                Dependencies = ["create"]
            },
            new("container")
            {
                Docker = create with { Kind = ContainerCreate, Image = "busybox:1.37" },
                Arguments = ["sleep", "120"],
                Dependencies = ["inspect"]
            },
            new("start") { Docker = startContainer, Dependencies = ["container"] },
            new("stop") { Docker = startContainer with { Kind = ContainerStop }, Dependencies = ["start"] }
        ]);
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-engine-");
        try
        {
            string root = temp.FullName;
            string manifest = Path.Combine(root, "workflow.json");
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(graph, DockerWorkflowJson.Default.DockerWorkflowDefinition);
            await File.WriteAllBytesAsync(manifest, bytes, deadline.Token);
            BinaryWorkflowSubmission.InitializeWorkspace(root);
            DurableImmutableRequest request = ProcessWorkflowDomain.Admission(new("process", "http-test", manifest,
                ProcessWorkflowRecovery.Hash(bytes), 1, Path.Combine(root, "results")));
            string operation;
            using (DurableAcceptanceStore store = new(root, false, ProcessCheckpointEvidenceCodec.Instance))
            {
                operation = store.AcceptImmutable(request).OperationId;
            }

            int code = await DurableProcessWorkflowExecutor.ExecuteAcceptedAsync(root, operation, request, 1, deadline.Token);
            WorkspaceReadPaths paths = new(root);
            Check(!await DockerMaintenance.RecoverAsync(paths, deadline.Token));
            OperationOverview view = await OperationOverviewReader.ReadAsync(paths, operation, deadline.Token);
            Check(code == 0 && view.DockerCleanup is { Length: 2 } cleanup &&
                  cleanup.All(item => item is { State: "completed", ResourceId: not null }));
            Check(await engine.InspectAsync(true, DockerProcessAdapter.Identity(operation), deadline.Token) is null);
            await CrashAsync(root, engine, caps, deadline.Token);
            await ComposeFailureAsync(root, engine, caps, deadline.Token);
            Console.WriteLine("PASS live HTTP daemon pinning, native execution, network cleanup and restart sweep");
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static async Task ComposeFailureAsync(string root, EngineHttp engine, EngineCapabilities caps,
        CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "compose.yaml"), """
            services:
              target:
                image: busybox:1.37
                command: ["sleep", "180"]
            """, cancellationToken);
        DockerExecutionSpec up = new(ComposeUp)
        {
            Compose = new(),
            DaemonId = caps.ID,
            Endpoint = "unix:///var/run/docker.sock",
            CleanupOnExit = true
        };
        DockerExecutionSpec exec = up with { Kind = ComposeExec, CleanupOnExit = false, Service = "target" };
        foreach (bool cancel in new[] { false, true })
        {
            string key = cancel ? "cancel-compose" : "fail-compose";
            DockerWorkflowDefinition graph = new([
                new("up") { Docker = up, TimeoutSeconds = 30 },
                new("exec")
                {
                    Docker = exec,
                    Arguments = cancel ? ["sleep", "90"] : ["false"],
                    Dependencies = ["up"]
                }
            ]);
            string manifest = Path.Combine(root, key + ".json");
            string output = Path.Combine(root, key);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(graph, DockerWorkflowJson.Default.DockerWorkflowDefinition);
            await File.WriteAllBytesAsync(manifest, bytes, cancellationToken);
            DurableImmutableRequest request = ProcessWorkflowDomain.Admission(new("process", key, manifest,
                ProcessWorkflowRecovery.Hash(bytes), 1, output));
            string operation;
            using (DurableAcceptanceStore store = new(root, false, ProcessCheckpointEvidenceCodec.Instance))
            {
                operation = store.AcceptImmutable(request).OperationId;
            }

            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<int> run = DurableProcessWorkflowExecutor.ExecuteAcceptedAsync(root, operation, request, 1, stop.Token);
            if (cancel)
            {
                while (!run.IsCompleted && !File.Exists(Path.Combine(output, "process_0001.stdout.log")))
                {
                    await Task.Delay(100, cancellationToken);
                }

                await stop.CancelAsync();
            }

            int code = await run;
            using DurableAcceptanceStore reopened = new(root, readOnly: true);
            DockerIntent item = reopened.DockerIntents(operation, false).Single();
            Check(code == (cancel ? 130 : 1) && item.State == "completed");
            string project = ComposeOwnership.Project(item);
            Check((await engine.ProjectIdsAsync(project, false, cancellationToken)).Length == 0);
            Check((await engine.ProjectIdsAsync(project, true, cancellationToken)).Length == 0);
        }

        Console.WriteLine("PASS managed Compose cleanup on failure and cancellation");
    }

    private static async Task CrashAsync(string root, EngineHttp engine, EngineCapabilities caps,
        CancellationToken cancellationToken)
    {
        string socket = Path.Combine(root, "test.sock");
        _ = File.CreateSymbolicLink(socket, "/var/run/docker.sock");
        DockerExecutionSpec create = new(ContainerCreate)
        {
            Backend = DockerBackend.EngineHttp,
            Endpoint = "unix://" + socket,
            DaemonId = caps.ID,
            Image = "busybox:1.37",
            CleanupOnExit = true
        };
        DockerExecutionSpec start = create with { Kind = ContainerStart, Image = null, CleanupOnExit = false };
        DockerWorkflowDefinition graph = new([
            new("create") { Docker = create, Arguments = ["sleep", "120"] },
            new("start") { Docker = start, Dependencies = ["create"] },
            new("wait") { Docker = start with { Kind = ContainerWait }, Dependencies = ["start"] }
        ]);
        string manifest = Path.Combine(root, "crash.json");
        string output = Path.Combine(root, "crash");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(graph, DockerWorkflowJson.Default.DockerWorkflowDefinition);
        await File.WriteAllBytesAsync(manifest, bytes, cancellationToken);
        DurableImmutableRequest request = ProcessWorkflowDomain.Admission(new("process", "http-crash", manifest,
            ProcessWorkflowRecovery.Hash(bytes), 1, output));
        string id;
        using (DurableAcceptanceStore store = new(root, false, ProcessCheckpointEvidenceCodec.Instance))
        {
            id = store.AcceptImmutable(request).OperationId;
        }

        string name = DockerProcessAdapter.Identity(id);
        ProcessStartInfo info = new("dotnet")
        {
            UseShellExecute = false,
            ArgumentList =
            {
                typeof(DockerRecoveryTests).Assembly.Location, "--process-recovery-worker", root, id, "start",
                manifest, output
            }
        };
        using Process child = Process.Start(info) ?? throw new InvalidOperationException("Cannot start recovery worker.");
        try
        {
            while (await engine.InspectAsync(false, name, cancellationToken) is not { State: "running" })
            {
                Check(!child.HasExited);
                await Task.Delay(100, cancellationToken);
            }

            await RestartAsync(root);
            Check(await engine.InspectAsync(false, name, cancellationToken) is { State: "running" });
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            await child.WaitForExitAsync(CancellationToken.None);
        }

        File.Delete(socket);
        using DurableExecutionCoordinator host = new(null, cancellationToken, cleanupInterval: TimeSpan.FromMilliseconds(250));
        host.ScheduleHistoryRecovery(root);
        await host.DrainAsync();
        using (DurableAcceptanceStore offline = new(root, readOnly: true))
        {
            Check(offline.DockerIntents(id, true) is [{ State: "unknown" }]);
        }

        _ = File.CreateSymbolicLink(socket, "/var/run/docker.sock");
        // No second session or explicit recovery request after reconnect.
        while (true)
        {
            await Task.Delay(100, cancellationToken);
            using DurableAcceptanceStore probe = new(root, readOnly: true);
            if (probe.DockerIntents(id, true).Count == 0)
            {
                break;
            }
        }

        await host.DrainAsync();
        await RestartAsync(root);
        using DurableAcceptanceStore reopened = new(root, readOnly: true);
        Check(reopened.DockerIntents(id, false) is [{ State: "completed" }]);
        Check(await engine.InspectAsync(false, name, cancellationToken) is null);
        Check(reopened.GetFinalization(id) is null);
        Console.WriteLine("PASS executor crash, lease exclusion, socket outage, automatic reconnect and repeated recovery");
    }

    private static async Task RestartAsync(string root)
    {
        using DurableExecutionCoordinator coordinator = new(CancellationToken.None);
        coordinator.ScheduleHistoryRecovery(root);
        await coordinator.DrainAsync();
    }

    private static void Check(bool success)
    {
        if (!success)
        {
            throw new InvalidOperationException("Docker recovery qualification failed.");
        }
    }

    private sealed class FakeEngine : IDockerEngineBackend
    {
        internal EngineObject? Current { get; set; }
        internal int Removals { get; private set; }
        internal bool Disconnect { get; set; }

        public Task<EngineCapabilities> ConnectAsync(string? expectedDaemon, CancellationToken cancellationToken) =>
            Task.FromResult(new EngineCapabilities("expected", "1.47"));

        public Task<EngineObject?> InspectAsync(bool network, string id, CancellationToken cancellationToken) =>
            Task.FromResult(Current);

        public Task RemoveAsync(bool network, string id, CancellationToken cancellationToken)
        {
            Check(id == Current?.Id);
            Removals++;
            Current = null;
            return Disconnect ? Task.FromException(new HttpRequestException()) : Task.CompletedTask;
        }

        public Task<string> CreateAsync(DockerExecutionSpec spec, string name, string token, string[] arguments,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string> InspectImageAsync(string image, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StopAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task StartAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WaitAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose()
        {
        }
    }
}
