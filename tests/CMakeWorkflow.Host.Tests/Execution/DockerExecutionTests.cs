using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.ProcessEvidence;
using WorkerWire = Capnp.Generated.ComposeWorker;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Tests.Execution;

internal static class DockerExecutionTests
{
    internal static async Task RunAsync(bool live)
    {
        string hash = new('a', 64);
        DockerWorkflowStep up = new("up") { Docker = new(ComposeUp) { Compose = new() } };
        DockerWorkflowStep test = new("test")
        {
            Node = new(".", hash, NodeOperationKind.EntryPoint)
            {
                Entry = "entry.mjs",
                Inputs = [new("package.json", hash), new("entry.mjs", hash)]
            },
            Dependencies = ["up"]
        };
        DockerWorkflowStep down = new("down")
        {
            Docker = new(ComposeDown) { Compose = new(), AuthorizeRemoval = true },
            Dependencies = ["test"]
        };
        ProcessWorkflowManifest mixed = Plan(up, test, down);
        byte[] frame = NativeProcessInput.Encode(mixed, hash);
        ProcessWorkflowManifest restored = NativeProcessInput.Decode(frame, hash);
        Check(restored.Nodes[2].Docker is { Kind: ComposeDown, AuthorizeRemoval: true });
        VerifyBinaryAdmission(mixed, hash, frame);
        VerifyWorkerWire();
        VerifyPinnedCompose();
        if (OperatingSystem.IsLinux())
        {
            VerifyRemoteCompose();
        }
        Check(DockerProcessAdapter.Identity("one") != DockerProcessAdapter.Identity("two"));
        Reject(down with { Dependencies = [] });
        Reject(up, down with { Dependencies = ["up"], Docker = down.Docker with { AuthorizeRemoval = false } });
        Reject(up, down with { Dependencies = ["up"], Docker = down.Docker with { Context = "other" } });
        Reject(up with { Docker = up.Docker with { Directory = "../unsafe" } });
        Reject(new DockerWorkflowStep("pull") { Docker = new(ImagePull) { Image = "--help" } });
        await using MemoryStream graph = new();
        ComposeAdapter.WriteGraph("""{"services":{"api":{"environment":{"KEY":"private"},"depends_on":{"db":{"condition":"service_healthy"}}}}}"""u8.ToArray(), graph);
        Check(Encoding.UTF8.GetString(graph.ToArray()) == """{"api":{"db":"service_healthy"}}""");
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        await using DockerCapture capture = new();
        try
        {
            await capture.WriteAsync(new byte[1], canceled.Token);
            throw new InvalidOperationException("Cancellation ignored.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
        }

        await capture.WriteAsync("23\n"u8.ToArray());
        ProcessNodeReport result = new() { Id = "wait", Status = "succeeded" };
        capture.Publish(Stream.Null, new(ContainerWait), result, "test");
        Check(result.Status == "failed");
        Reject(new DockerWorkflowStep("list") { Docker = new(ListOwnedNetworks) });
        Reject(new DockerWorkflowStep("foreign")
        {
            Docker = new(ContainerCreate) { Image = "busybox", InspectOperationId = new string('a', 32) }
        });
        await VerifyIdentityAsync();
        await InterruptedAsync(mixed, hash);
        Console.WriteLine("PASS Docker contracts, ownership, mixed graph, evidence and native round trip");
        if (live)
        {
            await LiveAsync();
        }
    }

    private static void VerifyRemoteCompose()
    {
        ReadOnlySpan<byte> model = """
            {"name":"demo","services":{"db":{"volumes":[{"type":"bind","source":"/local/data","target":"/db"},{"type":"volume","source":"cache","target":"/cache"}]}}}
            """u8;
        using JsonDocument mapped = JsonDocument.Parse(ComposeRemote.Map(model, "demo", "/local", "/remote"));
        JsonElement volumes = mapped.RootElement.GetProperty("services").GetProperty("db").GetProperty("volumes");
        Check(volumes[0].GetProperty("source").GetString() == "/remote/data");
        Check(!volumes[0].GetProperty("bind").GetProperty("create_host_path").GetBoolean());
        Check(volumes[1].GetProperty("source").GetString() == "cache");
        foreach ((string name, string directory, string? remote) in new (string, string, string?)[]
                 {
                     ("other", "/local", "/remote"), ("demo", "/local", null),
                     ("demo", "/local2", "/remote"), ("demo", "/local", "relative")
                 })
        {
            try
            {
                _ = ComposeRemote.Map(model, name, directory, remote);
                throw new InvalidOperationException("Unsafe remote project was accepted.");
            }
            catch (InvalidDataException)
            {
            }
        }
    }

    private static void VerifyPinnedCompose()
    {
        DockerExecutionSpec spec = new(ComposeBuild)
        {
            Compose = new(),
            DaemonId = "expected",
            Endpoint = "unix:///var/run/docker.sock"
        };
        DockerWorkflowStep up = new("up") { Docker = spec with { Kind = ComposeUp, CleanupOnExit = true } };
        DockerWorkflowStep down = new("down")
        {
            Docker = spec with { Kind = ComposeDown, AuthorizeRemoval = true },
            Dependencies = ["up"]
        };
        _ = Plan(up, down);
        DockerWorkflowStep remote = new("remote")
        {
            Docker = spec with { Kind = ComposePull, Endpoint = "https://engine.test:2376" }
        };
        _ = Plan(remote);
        Reject(remote with { Docker = remote.Docker with { DaemonId = null } });
        Reject(remote with { Docker = remote.Docker with { Endpoint = "https://engine.test" } });
        Reject(remote with { Docker = remote.Docker with { Endpoint = "https://user@engine.test:2376" } });
        Reject(remote with { Docker = remote.Docker with { Endpoint = "http://engine.test:2375" } });
        Reject(remote with { Docker = remote.Docker with { Endpoint = "https://engine.test:2376/path" } });
        _ = Plan(new DockerWorkflowStep("build") { Docker = spec },
            new DockerWorkflowStep("pull") { Docker = spec with { Kind = ComposePull } });
        Reject(up, down with { Docker = down.Docker with { DaemonId = "another" } });
        Reject(up, down with { Docker = down.Docker with { AuthorizeRemoval = false } });
        Reject(up, down with { Docker = down.Docker with { Backend = DockerBackend.ComposeWorker } });
        DockerWorkflowStep job = new("job")
        {
            Docker = spec with { Kind = ComposeJob, CleanupOnExit = true, Service = "probe" }
        };
        _ = Plan(job);
        Reject(job with { Docker = job.Docker with { CleanupOnExit = false } });
        Reject(job with { Docker = job.Docker with { Endpoint = null } });
        Reject(up, job);
    }

    private static void VerifyBinaryAdmission(ProcessWorkflowManifest mixed, string hash, byte[] frame)
    {
        Wire.ProcessInput.Reader wire = Wire.ProcessInput.ReadRoot(FrameCodec.Read(frame));
        Check(wire.Version == 2 && wire.Nodes[0].HasDocker && !wire.Nodes[0].HasDockerSpec &&
              wire.Nodes[2].Docker.AuthorizeRemoval);
        Check(frame.AsSpan().IndexOf("\"kind\""u8) < 0);
        byte[] source = NativeProcessInput.EncodeDockerSubmission(mixed);
        Check(ProcessWorkflowDomain.ParsePlan(source).Nodes[2].Docker is { Kind: ComposeDown, AuthorizeRemoval: true });
        Check(source.AsSpan().SequenceEqual(NativeProcessInput.EncodeDockerSubmission(ProcessWorkflowDomain.ParsePlan(source))));
        RejectFrame(source, hash); // A source is not an authoritative admission.
        RejectFrame(frame, new string('b', 64));
        RejectFrame([.. frame, 0], hash);

        DockerExecutionSpec complete = new(ComposeUp)
        {
            Backend = DockerBackend.ComposeWorker,
            CleanupOnExit = true,
            DaemonId = "daemon-test",
            Endpoint = "unix:///var/run/docker.sock",
            Directory = "sub",
            Compose = new() { Files = ["a.yaml", "b.yaml"], Profiles = ["p"], EnvironmentFiles = [".env"] }
        };
        ProcessWorkflowManifest typed = Plan(new DockerWorkflowStep("managed") { Docker = complete });
        DockerExecutionSpec decoded = NativeProcessInput.Decode(NativeProcessInput.Encode(typed, hash), hash).Nodes[0].Docker!;
        ComposeProject expectedProject = complete.Compose!;
        Check(decoded.Kind == complete.Kind && decoded.Backend == complete.Backend && decoded.CleanupOnExit &&
              decoded.DaemonId == complete.DaemonId && decoded.Endpoint == complete.Endpoint && decoded.Directory == "sub" &&
              decoded.Compose is { } project && project.Files.SequenceEqual(expectedProject.Files) &&
              project.Profiles.SequenceEqual(expectedProject.Profiles) && project.EnvironmentFiles.SequenceEqual(expectedProject.EnvironmentFiles));

        // The v1 draft already admitted Docker frames containing an exact JSON payload. Preserve their read authority,
        // never generate this field for a new operation. Re-encoding from the recovered typed plan uses v2.
        DockerExecutionSpec legacy = new(ComposeUp) { Compose = new() };
        MessageBuilder old = new();
        Wire.ProcessInput.Builder root = Wire.ProcessInput.InitRoot(old);
        root.SetVersion(1);
        root.SetSourceSha256(hash);
        Wire.ProcessInputNode.Builder node = root.InitNodes(1)[0];
        node.SetId("legacy");
        node.SetDockerSpec(JsonSerializer.Serialize(legacy, DockerWorkflowJson.Default.DockerExecutionSpec));
        byte[] historical = CapnpWire.Frame(CapnpWire.Canonicalize(old.CopySegment()));
        ProcessWorkflowManifest recovered = NativeProcessInput.Decode(historical, hash);
        Check(recovered.Nodes[0].Docker is { Kind: ComposeUp, Compose: not null });
        Check(Wire.ProcessInput.ReadRoot(FrameCodec.Read(NativeProcessInput.Encode(recovered, hash))).Version == 2);
    }

    private static void RejectFrame(byte[] frame, string hash)
    {
        try
        {
            _ = NativeProcessInput.Decode(frame, hash);
            throw new InvalidOperationException("Invalid Docker binary frame was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static void VerifyWorkerWire()
    {
        DockerExecutionSpec exec = new(ComposeExec)
        {
            Backend = DockerBackend.ComposeWorker,
            DaemonId = "daemon-test",
            Endpoint = "unix:///var/run/docker.sock",
            Service = "api"
        };
        string[] files = ["/workspace/compose.yaml", "/workspace/override.yaml"];
        string[] profiles = ["test"];
        string[] environment = ["/workspace/.env"];
        string[] arguments = ["echo", "two words; literal", "", "Привет"];
        byte[] request = ComposeWorkerAdapter.EncodeRequest(exec, "cmwf-wire", files, profiles, environment, arguments);
        byte[] reference = Convert.FromHexString(File.ReadAllText("tests/fixtures/docker-wire/request-v2.hex").Trim());
        foreach (byte[] bytes in new[] { request, reference })
        {
            WorkerWire.WorkerRequest.Reader wire = WorkerWire.WorkerRequest.ReadRoot(FrameCodec.Read(bytes));
            Check(wire.Protocol == 2 && wire.DecodeSdk() == "5.8.1" && wire.Kind == (ushort)ComposeExec &&
                  wire.DecodeProject() == "cmwf-wire" && wire.DecodeEndpoint() == exec.Endpoint &&
                  wire.DecodeDaemonId() == exec.DaemonId && wire.DecodeService() == exec.Service && !wire.AuthorizeRemoval);
            Check(wire.Files.Count == 2 && wire.Files.Decode(0) == files[0] && wire.Files.Decode(1) == files[1] &&
                  wire.Profiles.Decode(0) == profiles[0] && wire.EnvironmentFiles.Decode(0) == environment[0] &&
                  wire.Arguments.Count == 4 && wire.Arguments.Decode(1) == arguments[1] &&
                  wire.Arguments.Decode(2) == arguments[2] && wire.Arguments.Decode(3) == arguments[3]);
        }

        byte[] reply = Convert.FromHexString(File.ReadAllText("tests/fixtures/docker-wire/response-v2.hex").Trim());
        using MemoryStream output = new();
        ProcessNodeReport result = new() { Id = "worker", Status = "succeeded" };
        ComposeWorkerAdapter.Publish(reply, output, exec, result);
        Check(result.Status == "failed" && result.ExitCode == 23 && output.ToArray().AsSpan().SequenceEqual("worker result\0"u8));
        try
        {
            ComposeWorkerAdapter.Publish(reply, Stream.Null, exec with { Kind = ComposeLogs }, new() { Id = "wrong" });
            throw new InvalidOperationException("Worker reply with another operation was accepted.");
        }
        catch (InvalidDataException)
        {
        }

        try
        {
            ComposeWorkerAdapter.Publish([.. reply, 0], Stream.Null, exec, new() { Id = "trailing" });
            throw new InvalidOperationException("Worker reply with trailing data was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static async Task VerifyIdentityAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-identity-");
        try
        {
            DockerWorkflowStep create = new("create") { Docker = new(ContainerCreate) { Image = "busybox" } };
            DockerWorkflowStep start = new("start") { Docker = new(ContainerStart), Dependencies = ["create"] };
            Reject(create, create with { Id = "other" }, start with { Dependencies = ["create", "other"] });
            ProcessWorkflowManifest graph = Plan(create, start);
            WorkspaceReadPaths paths = new(temp.FullName);
            string id = new('a', 64);
            const string leaf = "process-artifact-create.log";
            string file = Path.Combine(temp.FullName, leaf);
            byte[] bytes = Encoding.ASCII.GetBytes(id + "\n");
            await File.WriteAllBytesAsync(file, bytes);
            Dictionary<string, ProcessNodeReport> reports = new(StringComparer.Ordinal)
            {
                ["create"] = new()
                {
                    Id = "create",
                    Status = "succeeded",
                    Stdout = "create.log",
                    Artifacts = [new("docker.stdout", leaf, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length)]
                }
            };
            DockerLaunch command = await DockerProcessAdapter.PrepareAsync(graph.Nodes[1], graph, reports, paths,
                temp.FullName, "unit", CancellationToken.None);
            Check(command.Info.ArgumentList.SequenceEqual(["container", "start", id]));
            await File.WriteAllTextAsync(file, new string('b', 64) + "\n");
            try
            {
                _ = await DockerProcessAdapter.PrepareAsync(graph.Nodes[1], graph, reports, paths,
                    temp.FullName, "unit", CancellationToken.None);
                throw new InvalidOperationException("Replaced Docker identity accepted.");
            }
            catch (InvalidDataException)
            {
            }
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static async Task InterruptedAsync(ProcessWorkflowManifest graph, string hash)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-interrupted-");
        try
        {
            WorkspaceReadPaths paths = new(temp.FullName);
            string output = Path.Combine(temp.FullName, "fault");
            int status = await ProcessWorkflowRunner.RunAsync(graph, hash, paths, output, 2,
                () => throw new IOException("injected dispatch loss"));
            Check(status == 4 && Directory.GetFiles(output, "*.log").Length == 0);
            byte[] checkpoint = await File.ReadAllBytesAsync(Path.Combine(output, "run.json"));
            try
            {
                _ = ProcessCheckpointEvidenceCodec.Instance.ForResume(checkpoint);
                throw new InvalidOperationException("Unreconciled dispatch admitted for resume.");
            }
            catch (InvalidOperationException error) when (error.Message == "resume_checkpoint_not_safe")
            {
            }

            using CancellationTokenSource cancellation = new();
            await cancellation.CancelAsync();
            int canceled = await ProcessWorkflowRunner.RunAsync(graph, hash, paths,
                Path.Combine(temp.FullName, "cancel"), 2, () => throw new InvalidOperationException(),
                cancellationToken: cancellation.Token);
            Check(canceled == 130);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static async Task LiveAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-docker-");
        try
        {
            foreach (string file in Directory.GetFiles("examples/docker"))
            {
                File.Copy(file, Path.Combine(temp.FullName, Path.GetFileName(file)));
            }

            WorkspaceReadPaths paths = new(temp.FullName);
            foreach (string fixture in new[] { "inspect", "engine", "live", "container" })
            {
                byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(temp.FullName, fixture + ".json"));
                string output = Path.Combine(temp.FullName, fixture);
                int status = await ProcessWorkflowRunner.RunAsync(ProcessWorkflowDomain.ReadPlan(bytes, paths),
                    ProcessWorkflowRecovery.Hash(bytes), paths, output, 2, () => Task.CompletedTask);
                if (status != 0)
                {
                    foreach (string log in Directory.GetFiles(output, "*.stderr.log"))
                    {
                        await Console.Error.WriteLineAsync(await File.ReadAllTextAsync(log));
                    }
                }

                Check(status == 0);
                if (fixture == "inspect")
                {
                    string graph = await File.ReadAllTextAsync(Path.Combine(output, "process_0002.stdout.log"));
                    Check(graph.Contains("service_healthy", StringComparison.Ordinal) &&
                          !graph.Contains("sentinel", StringComparison.Ordinal));
                }

                if (fixture == "container")
                {
                    string logs = await File.ReadAllTextAsync(Path.Combine(output, "process_0005.stdout.log"));
                    Check(logs.Trim() == "two words; literal");
                }

                Console.WriteLine("PASS daemon " + fixture);
            }
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static ProcessWorkflowManifest Plan(params DockerWorkflowStep[] steps) =>
        ProcessWorkflowDomain.ValidatePlan(ProcessWorkflowDomain.ParsePlan(JsonSerializer.SerializeToUtf8Bytes(
            new DockerWorkflowDefinition([.. steps]), DockerWorkflowJson.Default.DockerWorkflowDefinition)), null);

    private static void Reject(params DockerWorkflowStep[] steps)
    {
        try
        {
            _ = Plan(steps);
            throw new InvalidOperationException("Unsafe Docker operation admitted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static void Check(bool success)
    {
        if (!success)
        {
            throw new InvalidOperationException("Docker qualification failed.");
        }
    }
}
