using CMakeWorkflow.Execution.Persistence;
using System.Security.Cryptography;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Host.Profiling;
using CMakeWorkflow.Host.Protocol;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Storage.Documents;
using StreamJsonRpc;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyNativePreparationAsync(string cli, string fault, string capnp, string schema)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("The native preparation workload fixture uses Linux tools.");
        }

        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(4));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("cmwf-prepare-");
        string root = temporary.FullName;
        string? oldPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            BinaryWorkflowSubmission.InitializeWorkspace(root);
            string tools = Directory.CreateDirectory(Path.Combine(root, "tools")).FullName;
            string perf = Path.Combine(tools, "perf");
            // The test runs the real target through the production profiler adapter.
            // This adapter fixture supplies the trace output without requiring kernel perf privileges.
            await File.WriteAllTextAsync(perf, """
                                               #!/bin/sh
                                               mode=$1
                                               shift
                                               while [ "$#" -gt 0 ]; do
                                                   case "$1" in
                                                       -o) out=$2; shift 2 ;;
                                                       --) shift; break ;;
                                                       *) shift ;;
                                                   esac
                                               done
                                               [ -n "$out" ] || exit 2
                                               if [ "$mode" = stat ]; then
                                                   printf '42,,cycles,100,100\n' > "$out"
                                               else
                                                   printf 'capture\n' > "$out"
                                               fi
                                               exec "$@"
                                               """, ct);
            File.SetUnixFileMode(perf, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("PATH", tools + Path.PathSeparator + oldPath);
            string src = Directory.CreateDirectory(Path.Combine(root, "s")).FullName;
            await File.WriteAllTextAsync(Path.Combine(src, "CMakeLists.txt"), """
                                                                              cmake_minimum_required(VERSION 3.26)
                                                                              project(preparation C)
                                                                              add_executable(probe probe.c)
                                                                              add_custom_target(harness
                                                                                  COMMAND "${CMAKE_COMMAND}" "-DPROBE=$<TARGET_FILE:probe>" "-DEFFECT=${EFFECT}"
                                                                                      -P "${CMAKE_CURRENT_SOURCE_DIR}/harness.cmake"
                                                                                  DEPENDS probe VERBATIM)
                                                                              """, ct);
            await File.WriteAllTextAsync(Path.Combine(src, "harness.cmake"), """
                                                                             file(SHA256 "${PROBE}" digest)
                                                                             get_filename_component(build "${PROBE}" DIRECTORY)
                                                                             file(MAKE_DIRECTORY "${build}/harness")
                                                                             string(CONFIGURE [=[
                                                                             {"binary":"@PROBE@","binary_sha256":"@digest@","cases":{"replay":{"seed":1}},
                                                                              "replayCases":{"replay":{"schemaVersion":1,"replayable":true,
                                                                               "workingDirectory":"@build@","arguments":["@EFFECT@","harness"]}}}
                                                                             ]=] manifest @ONLY)
                                                                             file(WRITE "${build}/harness/manifest.json" "${manifest}")
                                                                             file(WRITE "${build}/harness/summary.json" "{}")
                                                                             file(WRITE "${build}/harness/runs.jsonl" "")
                                                                             message(STATUS "Harness result: ${build}/harness/summary.json")
                                                                             """, ct);
            await File.WriteAllTextAsync(Path.Combine(src, "probe.c"), """
                                                                       #include <stdio.h>
                                                                       int main(int argc, char **argv) {
                                                                           if (argc != 3) return 1;
                                                                           FILE *out = fopen(argv[1], "a");
                                                                           if (!out) return 2;
                                                                           fprintf(out, "%s\n", argv[2]);
                                                                           return fclose(out);
                                                                       }
                                                                       """, ct);
            string baseline = Path.Combine(root, "baseline");
            string candidate = Path.Combine(root, "candidate");
            string effect = Path.Combine(root, "effects");
            string beforeBuild = Path.Combine(root, "b1");
            string afterBuild = Path.Combine(root, "b2");
            foreach (string build in new[] { beforeBuild, afterBuild })
            {
                string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
                await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
            }

            await RunCommandAsync("cmake",
                ["-S", src, "-B", beforeBuild, "-G", "Ninja", "-DCMAKE_BUILD_TYPE=Release", "-DEFFECT=" + effect], ct);
            await RunCommandAsync("cmake",
                ["-S", src, "-B", afterBuild, "-G", "Ninja", "-DCMAKE_BUILD_TYPE=Release", "-DEFFECT=" + effect], ct);

            TargetPrepareRequest target = new("11000000000000000000000000000001", baseline, "run", beforeBuild,
                "probe", Configuration: "Release", Arguments: [effect, "original"])
            {
                Native = true
            };
            await StopAtPublicationAsync("before-preparation-publication", rpc => rpc.TargetPrepareAsync(target, ct));
            DocumentStore documents = DocumentStore.OpenExistingReportStore(WorkflowLedgerPath.Documents(root));
            string targetReference = "workflow-preparation/target/" + target.RequestId;
            Require(await documents.ResolveReferenceAsync(targetReference, ct) is null,
                "Preparation committed before its barrier.");
            await StopAtPublicationAsync("after-preparation-publication", rpc => rpc.TargetPrepareAsync(target, ct));

            TargetPreparation ready;
            string baselineBlob;
            ProfileReplayPrepareRequest replay = new("22000000000000000000000000000001", Path.Combine(root, "replay"),
                baseline, candidate, "run_1", Backend: "perf", TimeoutSeconds: 10)
            {
                Native = true
            };
            using (Peer host = await Peer.StartAsync(cli, root, ct))
            using (JsonRpc connection = HostConnection.Create(await LocalTransport.ConnectAsync(host.Endpoint, ct)))
            {
                IHostRpc rpc = await ConnectAsync(connection, root, ct);
                ready = await rpc.TargetPrepareAsync(target, ct);
                Require(await rpc.TargetPrepareAsync(target, ct) == ready && !File.Exists(ready.Manifest),
                    "Target retry changed identity or created a workflow file.");
                await RejectAsync(() => rpc.TargetPrepareAsync(target with { Arguments = [effect, "changed"] }, ct));
                await RejectAsync(() => rpc.TargetPrepareAsync(target with { ResultsDirectory = candidate }, ct));
                await CheckBlobAsync(targetReference, ready.ManifestSha256, async () =>
                {
                    await RejectAsync(() =>
                        rpc.ExecutionStartAsync(
                            Start("target-baseline", ready.Manifest, ready.ManifestSha256, baseline), ct));
                    await RejectAsync(() => rpc.TargetPrepareAsync(target, ct));
                });
                await VerifyMissingAsync(rpc, ready.Manifest, ready.ManifestSha256, baseline);
                await File.WriteAllTextAsync(ready.Manifest, /*lang=json,strict*/
                    """{"forged":"compatibility projection"}""", ct);
                string baselineOperation =
                    await RunAsync(rpc, "target-baseline", ready.Manifest, ready.ManifestSha256, baseline);
                baselineBlob = (await rpc.OperationArtifactListAsync(new(baselineOperation), ct)).NativeReportBlobId
                               ?? throw new InvalidDataException("Missing original native report.");
                File.Delete(ready.Manifest);
                TargetPreparation other = await rpc.TargetPrepareAsync(target with
                {
                    RequestId = "11000000000000000000000000000002",
                    BuildDirectory = afterBuild,
                    ResultsDirectory = candidate
                }, ct);
                _ = await RunAsync(rpc, "target-candidate", other.Manifest, other.ManifestSha256, candidate);

                TargetPreparation legacy = await rpc.TargetPrepareAsync(target with { Native = false }, ct);
                Require(File.Exists(legacy.Manifest),
                    "Legacy target preparation stopped publishing its JSON manifest.");
                File.Delete(legacy.Manifest);
                await File.WriteAllTextAsync(Path.Combine(baseline, "run.json"), /*lang=json,strict*/
                    """{"status":"corrupt"}""", ct);
                Require(!File.Exists(Path.Combine(candidate, "run.json")),
                    "Candidate unexpectedly requires a JSON report.");
            }

            await StopAtPublicationAsync("after-preparation-publication",
                rpc => rpc.ProfileReplayPrepareAsync(replay, ct));
            using (Peer host = await Peer.StartAsync(cli, root, ct))
            using (JsonRpc connection = HostConnection.Create(await LocalTransport.ConnectAsync(host.Endpoint, ct)))
            {
                IHostRpc rpc = await ConnectAsync(connection, root, ct);
                ProfilePreparation prepared = await rpc.ProfileReplayPrepareAsync(replay, ct);
                string reference = "workflow-preparation/profile-replay/" + replay.RequestId;
                Require(await rpc.ProfileReplayPrepareAsync(replay, ct) == prepared && !File.Exists(prepared.Manifest),
                    "Replay retry changed identity or created a workflow file.");
                await RejectAsync(() => rpc.ProfileReplayPrepareAsync(replay with { TimeoutSeconds = 11 }, ct));
                await RejectAsync(() =>
                    rpc.ProfileReplayPrepareAsync(
                        replay with { BaselineDirectory = candidate, CandidateDirectory = baseline }, ct));
                await RejectAsync(() =>
                    rpc.ProfileReplayPrepareAsync(replay with { BaselineDirectory = replay.ResultsDirectory }, ct));
                await CheckBlobAsync(reference, prepared.ManifestSha256, async () =>
                {
                    await RejectAsync(() =>
                        rpc.ExecutionStartAsync(
                            Start("replay", prepared.Manifest, prepared.ManifestSha256, prepared.ResultsDirectory),
                            ct));
                    await RejectAsync(() => rpc.ProfileReplayPrepareAsync(replay, ct));
                });
                await VerifyMissingAsync(rpc, prepared.Manifest, prepared.ManifestSha256, prepared.ResultsDirectory);
                string originalReport = Path.Combine(documents.Root, "blobs", baselineBlob);
                byte[] original = await File.ReadAllBytesAsync(originalReport, ct);
                await File.WriteAllBytesAsync(originalReport, [0, 1, 2], ct);
                await RejectAsync(() => rpc.ProfileReplayPrepareAsync(replay, ct));
                await RejectAsync(() =>
                    rpc.ExecutionStartAsync(
                        Start("replay", prepared.Manifest, prepared.ManifestSha256, prepared.ResultsDirectory), ct));
                await File.WriteAllBytesAsync(originalReport, original, ct);
                _ = await RunAsync(rpc, "replay", prepared.Manifest, prepared.ManifestSha256,
                    prepared.ResultsDirectory);
                Require((await File.ReadAllLinesAsync(effect, ct)).SequenceEqual(Enumerable.Repeat("original", 8)),
                    "Preparation/replay retries repeated or changed the workload.");
                Require(!File.Exists(Path.Combine(prepared.ResultsDirectory, "run.json")),
                    "Native replay persisted a JSON result.");

                string beforeHarness = await RunHarnessAsync(rpc, beforeBuild, "before");
                string afterHarness = await RunHarnessAsync(rpc, afterBuild, "after");
                ProfileReplayPrepareRequest harness = replay with
                {
                    RequestId = "22000000000000000000000000000002",
                    ResultsDirectory = Path.Combine(root, "harness-replay"),
                    BaselineDirectory = beforeHarness,
                    CandidateDirectory = afterHarness,
                    NodeId = "target",
                    CaseName = "replay"
                };
                string harnessManifest = Directory.GetFiles(beforeHarness, "manifest.json", SearchOption.AllDirectories)
                    .Single();
                byte[] savedManifest = await File.ReadAllBytesAsync(harnessManifest, ct);
                await File.AppendAllTextAsync(harnessManifest, " ", ct);
                await RejectAsync(() => rpc.ProfileReplayPrepareAsync(harness, ct));
                await File.WriteAllBytesAsync(harnessManifest, savedManifest, ct);
                ProfilePreparation harnessReady = await rpc.ProfileReplayPrepareAsync(harness, ct);
                _ = await RunAsync(rpc, "harness-replay", harnessReady.Manifest, harnessReady.ManifestSha256,
                    harness.ResultsDirectory);
                Require((await File.ReadAllLinesAsync(effect, ct)).SequenceEqual(
                        Enumerable.Repeat("original", 8).Concat(Enumerable.Repeat("harness", 6))),
                    "Verified harness replay did not preserve exact arguments and effects.");
            }

            Console.WriteLine(
                "Native target and replay preparation passed: publication interruption, restart, identity, conflicts, corruption, and repeated admission.");

            async Task StopAtPublicationAsync(string point, Func<IHostRpc, Task> request)
            {
                string marker = Path.Combine(root, "barrier-" + Guid.NewGuid().ToString("N")[..8]);
                using Peer host = await Peer.StartAsync(fault, root, ct, marker, point, node: null);
                using JsonRpc connection = HostConnection.Create(await LocalTransport.ConnectAsync(host.Endpoint, ct));
                IHostRpc rpc = await ConnectAsync(connection, root, ct);
                Task pending = request(rpc);
                await WaitForAsync(() => Task.FromResult(pending.IsCompleted || File.Exists(marker)), ct);
                if (pending.IsCompleted)
                {
                    await pending;
                    throw new InvalidOperationException("Preparation completed before the fault barrier.");
                }

                await host.KillAsync(ct);
                try
                {
                    await pending;
                    throw new InvalidOperationException("Interrupted publication returned a response.");
                }
                catch (ConnectionLostException)
                {
                }
            }

            async Task CheckBlobAsync(string reference, string hash, Func<Task> reject)
            {
                DocumentDescriptor descriptor = await documents.ResolveReferenceAsync(reference, ct)
                                                ?? throw new InvalidDataException(
                                                    "Missing immutable preparation reference.");
                Require(descriptor.Blob.Value.Equals(hash, StringComparison.OrdinalIgnoreCase),
                    "Preparation response does not name the retained physical frame.");
                string blob = Path.Combine(documents.Root, "blobs", descriptor.Blob.Value);
                byte[] original = await File.ReadAllBytesAsync(blob, ct);
                await VerifyOfficialFrameAsync(capnp, schema, blob, ct, "Manifest");
                File.Delete(blob);
                await reject();
                await File.WriteAllBytesAsync(blob, [1, 2, 3], ct);
                await reject();
                await File.WriteAllBytesAsync(blob, original, ct);
            }

            async Task VerifyMissingAsync(IHostRpc rpc, string manifest, string hash, string results)
            {
                string absent = Path.Combine(Path.GetDirectoryName(manifest)!,
                    "ff000000000000000000000000000000.capnp");
                _ = Directory.CreateDirectory(Path.GetDirectoryName(absent)!);
                await File.WriteAllTextAsync(absent, /*lang=json,strict*/
                    """{"schemaVersion":2,"contexts":{},"nodes":[]}""", ct);
                await RejectAsync(() => rpc.ExecutionStartAsync(Start("missing", absent, hash, results), ct));
                string physicalHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(absent, ct)));
                await RejectAsync(() => rpc.WorkflowStartAsync(new("legacy-bypass", absent,
                    physicalHash, 1, results), ct));
            }

            async Task<string> RunHarnessAsync(IHostRpc rpc, string build, string side)
            {
                string results = Path.Combine(root, side + "-harness");
                TargetPrepareRequest request = new(Guid.NewGuid().ToString("N"), results, "invoke", build, "harness",
                    Configuration: "Release")
                {
                    Native = true
                };
                TargetPreparation prepared = await rpc.TargetPrepareAsync(request, ct);
                _ = await RunAsync(rpc, side + "-harness", prepared.Manifest, prepared.ManifestSha256, results);
                return results;
            }

            async Task<string> RunAsync(IHostRpc rpc, string request, string manifest, string hash, string directory)
            {
                ExecutionStartRequest start = Start(request, manifest, hash, directory);
                OperationReference first = await rpc.ExecutionStartAsync(start, ct);
                await WaitForAsync(async () => (await rpc.OperationGetAsync(new(first.OperationId), ct)).State
                    is "succeeded" or "failed" or "canceled", ct);
                WorkflowReportSnapshot report = await rpc.OperationReportAsync(new(first.OperationId), ct);
                Require(report.Report.Status == "succeeded",
                    string.Join(", ", report.Report.Nodes.Select(n => n.Id + ":" + n.Error)));
                Require((await rpc.ExecutionStartAsync(start, ct)).OperationId == first.OperationId,
                    "Exact admission replay changed operation identity.");
                return first.OperationId;
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            temporary.Delete(recursive: true);
        }

        static ExecutionStartRequest Start(string id, string manifest, string hash, string directory) =>
            new(BinaryWorkflowSubmission.Domain, id, manifest, hash, 1, directory)
            {
                HistoryPolicy = new(HistoryPolicyMode.Disabled)
            };
    }
}