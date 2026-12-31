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
            System.Diagnostics.ProcessStartInfo command = await DockerProcessAdapter.PrepareAsync(graph.Nodes[1], graph, reports, paths,
                temp.FullName, "unit", CancellationToken.None);
            Check(command.ArgumentList.SequenceEqual(["container", "start", id]));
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
