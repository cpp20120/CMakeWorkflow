using System.Globalization;
using System.Security.Cryptography;
using CMakeWorkflow.Client.Transport;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.History;
using StreamJsonRpc;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static partial class SshNetLiveLifecycleTests
{
    private static async Task NativePreparationFaultsAsync(SshNetLaunchOptions options, string fault,
        CancellationToken ct)
    {
        using Barrier barrier = new(2);
        await Task.WhenAll(Task.Run(() => NativePreparationControllerAsync(options, fault, barrier, ct), ct),
            Task.Run(() => NativePreparationControllerAsync(options, fault, barrier, ct), ct));
    }

    private static async Task NativePreparationControllerAsync(SshNetLaunchOptions options, string fault,
        Barrier barrier, CancellationToken ct)
    {
        using Probe probe = new(options);
        string workspace = options.Workspace + "/prep-" + Guid.NewGuid().ToString("N")[..8];
        string endpoint = workspace + "/host.sock";
        string arm = endpoint + ".transport-fault";
        string build = workspace + "/build";
        string results = workspace + "/result";
        string effects = workspace + "/effects";
        string remote = Quote(options.RemoteExecutable);
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cmwf-prepare-ssh-");
        int pid = 0;
        try
        {
            _ = probe.Run("mkdir -m 700 -- " + Quote(workspace));
            probe.UploadText(workspace + "/CMakeLists.txt", """
                                                            cmake_minimum_required(VERSION 3.26)
                                                            project(preparation NONE)
                                                            add_custom_target(capture COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/effect.cmake")
                                                            """);
            probe.UploadText(workspace + "/effect.cmake", """
                                                          file(APPEND "${CMAKE_CURRENT_LIST_DIR}/effects" "ran\n")
                                                          string(REPEAT "payload" 450000 payload)
                                                          message("${payload}")
                                                          """);
            _ = probe.Run($"cmake -S {Quote(workspace)} -B {Quote(build)} -G Ninja -DCMAKE_BUILD_TYPE=Debug && " +
                          remote + " workflow init-binary " + Quote(workspace));
            pid = StartPersistentHost(probe, workspace, endpoint, options.RemoteExecutable, "");
            SshNetHostOptions connection = new(options.Host, options.Username, options.PrivateKeyPath,
                options.HostKeySha256, endpoint, workspace)
            {
                RemoteExecutable = fault,
                Port = options.Port
            };
            PrepareTargetOptions request = new(Guid.NewGuid().ToString("N"), results,
                "invoke", build, "capture", Configuration: "Debug")
            {
                Native = true
            };

            await DropAsync("target/prepare", 1, async client =>
                _ = await client.Targets.PrepareAsync(request, ct));
            PreparedWorkflow prepared;
            await using (CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectSshNetAsync(connection, ct))
            {
                prepared = await client.Targets.PrepareAsync(request, ct);
            }

            ExecutionStartOptions start = new("cmake-capnp-v1", "independent-prepared-controller", prepared.Manifest,
                prepared.ManifestSha256, 1, results)
            {
                HistoryPolicy = new(HistoryPolicyMode.Disabled)
            };
            await DropAsync("execution/start", 1, async client =>
                _ = await client.Executions.StartAsync(start, ct));

            string operation;
            OperationArtifactInfo artifact;
            await using (CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectSshNetAsync(connection, ct))
            {
                operation = (await client.Operations.FindAsync(start.ClientRequestId, ct)).OperationId;
                WorkflowOperation exact = await client.Executions.StartAsync(start, ct);
                Check(
                    exact.OperationId == operation && (await exact.WaitForCompletionAsync(ct: ct)).State == "succeeded",
                    "An interrupted prepared admission changed the operation.");
                artifact = (await exact.ListArtifactsAsync(ct)).Artifacts.Single(a => a.Size >= 3 * 1024 * 1024);
            }

            string destination = Path.Combine(scratch.FullName, "artifact");
            for (int checkpoint = 1; checkpoint <= 2; checkpoint++)
            {
                await DropAsync("operations/artifacts/readChunk", 18, async client =>
                    _ = await client.Operations.GetHandle(operation)
                        .DownloadArtifactAsync(artifact, destination, ct: ct));
                long retained = new FileInfo(destination + ".cmwf.part").Length;
                Check(!File.Exists(destination) && retained >= checkpoint * 1024L * 1024 &&
                      retained < (checkpoint + 1) * 1024L * 1024,
                    "Repeated transport loss failed to retain the expected prefix or published partial content.");
            }

            await using (CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectSshNetAsync(connection, ct))
            {
                _ = await client.Operations.GetHandle(operation).DownloadArtifactAsync(artifact, destination, ct: ct);
                Check((await client.Operations.ListAsync(ct: ct)).Items.Count == 1,
                    "Fault replay admitted an extra operation.");
            }

            string actual = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(destination, ct)));
            Check(actual.Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase) &&
                  probe.Read(effects) == "ran\n" &&
                  !File.Exists(destination + ".cmwf.part") && !File.Exists(destination + ".cmwf.part.meta"),
                "Resumed transfer changed bytes or repeated a target effect.");

            async Task DropAsync(string method, int ordinal, Func<CMakeWorkflowClient, Task> call)
            {
                string rule = FormattableString.Invariant($"response {method} {ordinal}");
                _ = probe.Run("rm -f -- " + Quote(arm + ".observed"));
                probe.UploadText(arm, rule);
                barrier.SignalAndWait(ct);
                await using CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectSshNetAsync(connection, ct);
                try
                {
                    await call(client);
                    throw new InvalidOperationException("A selected SSH response reached its controller.");
                }
                catch (ConnectionLostException)
                {
                    Check(probe.Read(arm + ".observed") == rule && probe.Alive(pid),
                        "Selected response was not dropped while the independent Host stayed alive.");
                    Console.WriteLine($"SSH bridge for {workspace} dropped {rule}.");
                }
            }
        }
        finally
        {
            if (probe.Alive(pid))
            {
                _ = probe.Run("kill -TERM " + pid.ToString(CultureInfo.InvariantCulture));
                await probe.WaitForExitAsync(pid, CancellationToken.None);
            }

            _ = probe.Run("rm -rf -- " + Quote(workspace));
            scratch.Delete(recursive: true);
        }
    }
}