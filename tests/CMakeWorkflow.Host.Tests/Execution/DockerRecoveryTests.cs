using System.Text.Json;
using System.Diagnostics;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Execution.Persistence;
using Microsoft.Data.Sqlite;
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

        await StreamContractsAsync();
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
        if (OperatingSystem.IsLinux())
        {
            await HotJournalRecoveryAsync();
            if (live)
            {
                await LiveAsync();
            }
        }
    }

    internal static async Task CrashLedgerWorkerAsync(string database, string marker)
    {
        using SqliteConnection connection = CreateFixtureConnection(database, SqliteOpenMode.ReadWrite);
        await connection.OpenAsync(CancellationToken.None);
        using SqliteCommand command = connection.CreateCommand();
        // Force a dirty page spill while the durable rollback journal is live.
        command.CommandText = """
                              PRAGMA synchronous=FULL;
                              PRAGMA cache_size=1;
                              BEGIN IMMEDIATE;
                              UPDATE crash_fixture SET value=randomblob(1048576);
                              """;
        _ = await command.ExecuteNonQueryAsync(CancellationToken.None);
        await File.WriteAllTextAsync(marker + ".tmp", "ready");
        File.Move(marker + ".tmp", marker);
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }

    private static async Task HotJournalRecoveryAsync()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cmwf-hot-ledger-");
        try
        {
            string root = directory.FullName;
            string identity;
            using (DurableAcceptanceStore ledger = new(root))
            {
                identity = ledger.WorkspaceId;
            }

            string database = WorkflowLedgerPath.Resolve(root);
            using (SqliteConnection connection = CreateFixtureConnection(database, SqliteOpenMode.ReadWrite))
            using (SqliteCommand command = connection.CreateCommand())
            {
                await connection.OpenAsync(CancellationToken.None);
                command.CommandText = """
                                      CREATE TABLE crash_fixture(value BLOB NOT NULL);
                                      INSERT INTO crash_fixture VALUES(zeroblob(1048576));
                                      """;
                _ = await command.ExecuteNonQueryAsync(CancellationToken.None);
            }

            string marker = Path.Combine(root, "dirty");
            ProcessStartInfo info = new("dotnet")
            {
                UseShellExecute = false,
                ArgumentList =
                {
                    typeof(DockerRecoveryTests).Assembly.Location, "--docker-ledger-crash-worker", database, marker
                }
            };
            using Process child = Process.Start(info) ?? throw new InvalidOperationException("Cannot start ledger fixture.");
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
            try
            {
                while (!File.Exists(marker))
                {
                    Check(!child.HasExited);
                    await Task.Delay(50, deadline.Token);
                }

                Check(File.Exists(database + "-journal"));
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                }

                await child.WaitForExitAsync(CancellationToken.None);
            }

            try
            {
                using DurableAcceptanceStore reader = new(root, readOnly: true);
                throw new InvalidOperationException("Hot journal did not require rollback.");
            }
            catch (SqliteException error) when (error.SqliteExtendedErrorCode == 776)
            {
                // SQL read-only mode cannot physically recover an interrupted writer.
            }

            DurableAcceptanceStore.RecoverInterruptedJournal(root);
            Check(!File.Exists(database + "-journal"));
            using (DurableAcceptanceStore recovered = new(root, readOnly: true))
            {
                Check(recovered.WorkspaceId == identity);
            }

            using (SqliteConnection connection = CreateFixtureConnection(database, SqliteOpenMode.ReadOnly))
            using (SqliteCommand command = connection.CreateCommand())
            {
                await connection.OpenAsync(CancellationToken.None);
                command.CommandText = "SELECT value=zeroblob(1048576) FROM crash_fixture;";
                Check(await command.ExecuteScalarAsync(CancellationToken.None) is 1L);
            }

            DurableAcceptanceStore.RecoverInterruptedJournal(root);
            Console.WriteLine("PASS hot SQLite rollback before read-only Host inspection");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static SqliteConnection CreateFixtureConnection(string path, SqliteOpenMode mode) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());

    private static async Task StreamContractsAsync()
    {
        RegistryBinding auth = new("endpoint", "daemon", "registry.example", "YWJj");
        Check(EngineHttp.MatchesRegistry(auth, "registry.example/demo", "endpoint", "daemon"));
        Check(!EngineHttp.MatchesRegistry(auth, "registry.example.invalid/demo", "endpoint", "daemon"));
        Check(!EngineHttp.MatchesRegistry(auth, "registry.example/demo", "endpoint", "other"));
        Check(!EngineHttp.MatchesRegistry(auth, "registry.example/demo", "other", "daemon"));
        try
        {
            EngineHttp.ValidateProgress("""{"error":"private test value"}""");
            throw new InvalidOperationException("Accepted a Docker stream error.");
        }
        catch (InvalidDataException error)
        {
            Check(!error.Message.Contains("private", StringComparison.Ordinal));
        }

        using MemoryStream stdout = new();
        using MemoryStream stderr = new();
        byte[] frames = [1, 0, 0, 0, 0, 0, 0, 1, 65, 2, 0, 0, 0, 0, 0, 0, 1, 66];
        await EngineHttp.DemultiplexAsync(frames, stdout, stderr, CancellationToken.None);
        Check(stdout.ToArray() is [65] && stderr.ToArray() is [66]);
        try
        {
            await EngineHttp.DemultiplexAsync(frames.AsMemory(0, 8), stdout, stderr, CancellationToken.None);
            throw new InvalidOperationException("Accepted a truncated Docker frame.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static async Task LiveAsync()
    {
        const string endpoint = "unix:///var/run/docker.sock";
        using EngineHttp engine = new(endpoint);
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(
            Environment.GetEnvironmentVariable("CMWF_TEST_DOCKER_RESTART") == "1" ? 8 : 4));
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
            new("pull") { Docker = startContainer with { Kind = ImagePull, Image = "busybox:1.37" } },
            new("build")
            {
                Docker = startContainer with
                {
                    Kind = ImageBuild, Directory = "staged", Image = "cmwf-test-" + Guid.NewGuid().ToString("N") + ":fixture"
                },
                Dependencies = ["pull"]
            },
            new("volume") { Docker = volume, Dependencies = ["build"] },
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
            new("exec")
            {
                Docker = startContainer with { Kind = ContainerExec },
                Arguments = ["echo", "two words; literal"],
                Dependencies = ["start"]
            },
            new("stop") { Docker = startContainer with { Kind = ContainerStop }, Dependencies = ["exec"] },
            new("logs") { Docker = startContainer with { Kind = ContainerLogs }, Dependencies = ["stop"] },
            new("verify") { Docker = startContainer with { Kind = ContainerInspect }, Dependencies = ["logs"] },
            new("remove")
            {
                Docker = startContainer with { Kind = ContainerRemove, AuthorizeRemoval = true },
                Dependencies = ["verify"]
            },
            new("remove-network")
            {
                Docker = startContainer with { Kind = NetworkRemove, AuthorizeRemoval = true },
                Dependencies = ["remove"]
            }
        ]);
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-engine-");
        try
        {
            string root = temp.FullName;
            string context = Directory.CreateDirectory(Path.Combine(root, "staged")).FullName;
            await File.WriteAllTextAsync(Path.Combine(context, "Dockerfile"), "FROM scratch\nCOPY input /input\n",
                deadline.Token);
            await File.WriteAllTextAsync(Path.Combine(context, "input"), "fixture", deadline.Token);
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
            if (code != 0)
            {
                string report = await File.ReadAllTextAsync(Path.Combine(root, "results", "run.json"), deadline.Token);
                throw new InvalidOperationException("HTTP graph failed: " + report);
            }

            Check(Directory.EnumerateFiles(Path.Combine(root, "results"), "process_*.stdout.log")
                .Any(file => File.ReadAllText(file).Trim() == "two words; literal"));
            Check(view.DockerCleanup is { Length: 2 } cleanup &&
                  cleanup.All(item => item is { State: "completed", ResourceId: not null }));
            Check(await engine.InspectAsync(true, DockerProcessAdapter.Identity(operation), deadline.Token) is null);
            await CrashAsync(root, engine, caps, false, deadline.Token);
            if (Environment.GetEnvironmentVariable("CMWF_TEST_DOCKER_RESTART") == "1")
            {
                // Only on a dedicated GitHub-hosted CI VM, never on a developer/production daemon.
                Check(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
                      Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted");
                await CrashAsync(root, engine, caps, true, deadline.Token);
            }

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
        await LifecycleAsync(root, engine, up, cancellationToken);
        if (Environment.GetEnvironmentVariable("CMWF_COMPOSE_WORKER") is not null)
        {
            await LifecycleAsync(root, engine, up with { Backend = DockerBackend.ComposeWorker }, cancellationToken);
        }

        DockerExecutionSpec exec = up with { Kind = ComposeExec, CleanupOnExit = false, Service = "target" };
        foreach (string key in new[] { "fail-compose", "cancel-compose", "partial-compose" })
        {
            bool cancel = key == "cancel-compose";
            bool partial = key == "partial-compose";
            if (partial)
            {
                await File.AppendAllTextAsync(Path.Combine(root, "compose.yaml"), """

                      broken:
                        image: busybox:1.37
                        depends_on: [target]
                        command: ["/missing-cmwf-executable"]
                    """, cancellationToken);
            }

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
            Check(code == (cancel ? 130 : 1) && item.State == (partial ? "interrupted" : "completed"));
            if (partial)
            {
                Check(item.Diagnostic == "compose_up_unconfirmed" && item.Resource is null);
                Check(await DockerMaintenance.RecoverAsync(new(root), cancellationToken));
                Check(reopened.DockerIntents(operation, true).Single().State == "interrupted");
            }

            string project = ComposeOwnership.Project(item);
            Check((await engine.ProjectIdsAsync(project, false, cancellationToken)).Length == 0);
            Check((await engine.ProjectIdsAsync(project, true, cancellationToken)).Length == 0);
        }

        Console.WriteLine("PASS managed Compose cleanup on failure, cancellation and partial startup");
    }

    private static async Task LifecycleAsync(string root, EngineHttp engine, DockerExecutionSpec up,
        CancellationToken cancellationToken)
    {
        string prefix = up.Backend.ToString();
        DockerExecutionSpec operation = up with { CleanupOnExit = false };
        DockerExecutionSpec config = operation with { Kind = ComposeConfig, Endpoint = null, DaemonId = null };
        DockerWorkflowDefinition graph = new([
            new("version") { Docker = config with { Kind = ComposeVersion, Compose = null } },
            new("config") { Docker = config, Dependencies = ["version"] },
            new("pull") { Docker = operation with { Kind = ComposePull }, Dependencies = ["config"] },
            new("up") { Docker = up, Dependencies = ["pull"] },
            new("ready") { Docker = operation with { Kind = ComposeReady }, Dependencies = ["up"] },
            new("ps") { Docker = operation with { Kind = ComposePs }, Dependencies = ["ready"] },
            new("exec")
            {
                Docker = operation with { Kind = ComposeExec, Service = "target" },
                Arguments = ["echo", "worker argv; literal"],
                Dependencies = ["ps"]
            },
            new("restart") { Docker = operation with { Kind = ComposeRestart }, Dependencies = ["exec"] },
            new("stop") { Docker = operation with { Kind = ComposeStop }, Dependencies = ["restart"] },
            new("start") { Docker = operation with { Kind = ComposeStart }, Dependencies = ["stop"] },
            new("logs") { Docker = operation with { Kind = ComposeLogs }, Dependencies = ["start"] },
            new("down")
            {
                Docker = operation with { Kind = ComposeDown, AuthorizeRemoval = true },
                Dependencies = ["logs"]
            }
        ]);
        string manifest = Path.Combine(root, prefix + "-worker.json");
        string output = Path.Combine(root, prefix + "-worker-result");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(graph, DockerWorkflowJson.Default.DockerWorkflowDefinition);
        await File.WriteAllBytesAsync(manifest, bytes, cancellationToken);
        DurableImmutableRequest request = ProcessWorkflowDomain.Admission(new("process", prefix + "-worker-test", manifest,
            ProcessWorkflowRecovery.Hash(bytes), 1, output));
        string id;
        using (DurableAcceptanceStore store = new(root, false, ProcessCheckpointEvidenceCodec.Instance))
        {
            id = store.AcceptImmutable(request).OperationId;
        }

        int code = await DurableProcessWorkflowExecutor.ExecuteAcceptedAsync(root, id, request, 1, cancellationToken);
        if (code != 0)
        {
            throw new InvalidOperationException(await File.ReadAllTextAsync(Path.Combine(output, "run.json"), cancellationToken));
        }

        using DurableAcceptanceStore reopened = new(root, readOnly: true);
        DockerIntent intent = reopened.DockerIntents(id, false).Single();
        Check(intent.State == "completed");
        string project = ComposeOwnership.Project(intent);
        Check((await engine.ProjectIdsAsync(project, false, cancellationToken)).Length == 0);
        Check((await engine.ProjectIdsAsync(project, true, cancellationToken)).Length == 0);
        Check(Directory.EnumerateFiles(output, "process_*.stdout.log")
            .Any(file => File.ReadAllText(file).Trim() == "worker argv; literal"));
        await File.WriteAllTextAsync(Path.Combine(root, "job.yaml"), """
            services:
              probe:
                image: busybox:1.37
                command: ["false"]
            """, cancellationToken);
        DockerWorkflowDefinition job = new([
            new("job")
            {
                Docker = up with { Kind = ComposeJob, Service = "probe", Compose = new() { Files = ["job.yaml"] } },
                TimeoutSeconds = 30
            }
        ]);
        string jobFile = Path.Combine(root, prefix + "-job.json");
        byte[] jobBytes = JsonSerializer.SerializeToUtf8Bytes(job, DockerWorkflowJson.Default.DockerWorkflowDefinition);
        await File.WriteAllBytesAsync(jobFile, jobBytes, cancellationToken);
        DurableImmutableRequest jobRequest = ProcessWorkflowDomain.Admission(new("process", prefix + "-worker-job", jobFile,
            ProcessWorkflowRecovery.Hash(jobBytes), 1, Path.Combine(root, prefix + "-job-output")));
        string jobId;
        using (DurableAcceptanceStore store = new(root, false, ProcessCheckpointEvidenceCodec.Instance))
        {
            jobId = store.AcceptImmutable(jobRequest).OperationId;
        }

        Check(await DurableProcessWorkflowExecutor.ExecuteAcceptedAsync(root, jobId, jobRequest, 1, cancellationToken) == 1);
        DockerIntent jobIntent = reopened.DockerIntents(jobId, false).Single();
        Check(jobIntent.State == "completed");
        string jobProject = ComposeOwnership.Project(jobIntent);
        Check((await engine.ProjectIdsAsync(jobProject, false, cancellationToken)).Length == 0);
        Check((await engine.ProjectIdsAsync(jobProject, true, cancellationToken)).Length == 0);
        Console.WriteLine($"PASS {prefix}, pinned daemon, pull, logs, down and failed job cleanup");
    }

    private static async Task CrashAsync(string root, EngineHttp engine, EngineCapabilities caps,
        bool restartDaemon, CancellationToken cancellationToken)
    {
        string scenario = restartDaemon ? "daemon-restart" : "crash";
        string socket = Path.Combine(root, scenario + ".sock");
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
        string manifest = Path.Combine(root, scenario + ".json");
        string output = Path.Combine(root, scenario);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(graph, DockerWorkflowJson.Default.DockerWorkflowDefinition);
        await File.WriteAllBytesAsync(manifest, bytes, cancellationToken);
        DurableImmutableRequest request = ProcessWorkflowDomain.Admission(new("process", "http-" + scenario, manifest,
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

        using DurableExecutionCoordinator host = new(null, cancellationToken, cleanupInterval: TimeSpan.FromMilliseconds(250));
        try
        {
            if (restartDaemon)
            {
                await DockerServiceAsync("stop", cancellationToken);
            }
            else
            {
                File.Delete(socket);
            }

            host.ScheduleHistoryRecovery(root);
            await host.DrainAsync();
            using DurableAcceptanceStore offline = new(root, readOnly: true);
            Check(offline.DockerIntents(id, true) is [{ State: "unknown" }]);
        }
        finally
        {
            if (restartDaemon)
            {
                // Independent bounded start even on failed assertions or test cancellation.
                using CancellationTokenSource recovery = new(TimeSpan.FromMinutes(1));
                await DockerServiceAsync("start", recovery.Token);
            }
            else if (new FileInfo(socket).LinkTarget is null)
            {
                _ = File.CreateSymbolicLink(socket, "/var/run/docker.sock");
            }
        }

        if (restartDaemon)
        {
            Check((await engine.ConnectAsync(caps.ID, cancellationToken)).ID == caps.ID);
        }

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
        Console.WriteLine(restartDaemon
            ? "PASS real Docker daemon restart, pinned identity and repeated recovery"
            : "PASS executor crash, lease exclusion, socket outage, automatic reconnect and repeated recovery");
    }

    private static async Task DockerServiceAsync(string action, CancellationToken cancellationToken)
    {
        Check(action is "start" or "stop");
        ProcessStartInfo info = new("sudo")
        {
            UseShellExecute = false,
            ArgumentList = { "--non-interactive", "systemctl", action, "docker.service", "docker.socket" }
        };
        using Process child = Process.Start(info) ?? throw new InvalidOperationException("Cannot control isolated Docker service.");
        try
        {
            await child.WaitForExitAsync(cancellationToken);
            Check(child.ExitCode == 0);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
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
