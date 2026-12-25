using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using CMakeWorkflow.Client.DotNet;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.IntegrationTests.Support;
using static CMakeWorkflow.IntegrationTests.Support.TestHarness;

namespace CMakeWorkflow.IntegrationTests.Execution;

internal static class DotNetWorkflowLiveTests
{
    internal static void Run()
    {
        using TempTree temp = new();
        string workspace = OperatingSystem.IsMacOS() && temp.Path.StartsWith("/var/", StringComparison.Ordinal)
            ? "/private" + temp.Path
            : temp.Path;
        string catalog = Path.Combine(workspace, "catalog");
        string tools = Environment.GetEnvironmentVariable("CMWF_LIVE_DOTNET_STORE") ??
                       Path.Combine(workspace, "tool-store");
        string cas = Path.Combine(workspace, "cas");
        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["CMAKEWORKFLOW_TOOL_STORE"] = tools,
            ["CMAKEWORKFLOW_WORKSPACE_CATALOG"] = catalog,
            ["CMAKEWORKFLOW_ARTIFACT_CAS"] = cas,
            ["CMAKEWORKFLOW_TRUST_DECLARED_DOTNET_CACHE"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1"
        };
        foreach (string directory in new[] { tools, cas })
        {
            _ = Directory.CreateDirectory(directory);
        }

        string[] fixtures =
        [
            "console", "aot", "package", "solution", "solution/App", "solution/Library", "multitarget", "web", "tests",
            "faults"
        ];
        foreach (string fixture in fixtures)
        {
            CopyFixture("dotnet/" + fixture, Path.Combine(workspace, fixture));
        }

        string operationId = "";

        try
        {
            JsonObject created = JsonNode.Parse(Command(Cli, [
                "workspace", "create", "dotnet-live", "--tenant", Guid.NewGuid().ToString("D"),
                "--owner", Guid.NewGuid().ToString("D"), "--operation", Guid.NewGuid().ToString("D")
            ], environment: env).StandardOutput)!.AsObject();
            string id = S(created["workspace"]?["id"]);
            JsonObject selection = JsonNode.Parse(Command(Cli,
                ["tooling", "dotnet", "plan", id, workspace, "console", "--sdk-version", "10.0.405", "--json"],
                timeoutSeconds: 700, environment: env).StandardOutput)!.AsObject();
            string approval = S(selection["selectionSha256"]);
            Check(approval.Length == 64, "SDK resolution did not produce an exact selection digest.");
            JsonObject installation = JsonNode.Parse(Command(Cli, [
                "tooling", "dotnet", "setup", id, workspace, "console", "--sdk-version", "10.0.405",
                "--yes", "--selection-sha", approval, "--json"
            ], timeoutSeconds: 900, environment: env).StandardOutput)!.AsObject();
            string lockSha = S(installation["lockSha256"]);
            Check(lockSha.Length == 64, "SDK provisioning did not produce a lock digest.");

            string manifest = Compose("console", lockSha);

            JsonObject report = Execute(manifest, "dotnet-console");
            Check(
                S(report["status"]) == "succeeded" &&
                report["nodes"]!.AsArray().All(node => S(node?["status"]) == "succeeded"),
                "Console restore/build/run/publish workflow did not succeed.");
            JsonObject artifacts =
                JsonNode.Parse(Command(Cli, ["workflow", "dotnet", "artifacts", workspace, operationId],
                    environment: env).StandardOutput)!.AsObject();
            const string publishArtifact = "output:publish:app";
            Check(artifacts["artifacts"]!.AsArray().Any(item => S(item?["artifactId"]) == publishArtifact),
                "The operation catalog did not include the declared publish artifact.");
            string downloaded = Path.Combine(workspace, "verified-publish");
            _ = Command(Cli, ["workflow", "dotnet", "artifacts", workspace, operationId, publishArtifact, downloaded],
                environment: env);
            Check(new FileInfo(downloaded).Length > 0, "Verified publish output was not downloaded.");
            string leaf = S(Item(report, "publish")["artifacts"]![0]!["leaf"]);
            Check(leaf == Path.GetFileName(leaf) && leaf.Length > 0,
                "The publish report has no confined artifact leaf.");
            string snapshot = Path.Combine(workspace, "run-dotnet-console", leaf);
            byte[] original = File.ReadAllBytes(snapshot);
            byte[] modified = (byte[])original.Clone();
            modified[^1] ^= 1;
            string rejected = Path.Combine(workspace, "rejected-publish");
            try
            {
                File.WriteAllBytes(snapshot, modified);
                CommandResult tampering = Command(Cli,
                    ["workflow", "dotnet", "artifacts", workspace, operationId, publishArtifact, rejected],
                    expected: 1, environment: env);
                Check(!File.Exists(rejected) &&
                      (tampering.StandardError.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) ||
                       tampering.StandardError.Contains("digest", StringComparison.OrdinalIgnoreCase)),
                    "Same-length artifact tampering did not produce an integrity refusal. " + tampering.Output);
            }
            finally
            {
                File.WriteAllBytes(snapshot, original);
            }

            JsonObject inspection = JsonNode.Parse(Command(Cli, [
                "workflow", "dotnet", "inspect", workspace,
                "console/Hello.csproj", "--lock", lockSha, "--evaluate", "--configuration", "Release", "--framework", "net10.0"
            ], timeoutSeconds: 180, environment: env).StandardOutput)!.AsObject();
            Check(inspection["evaluationCompleted"]?.GetValue<bool>() == true &&
                  inspection["projects"]!.AsArray()
                      .Any(project => S(project?["projectPath"]) == "console/Hello.csproj"),
                "The Host did not evaluate the standalone project using the admitted SDK.");
            JsonObject dependencies = JsonNode.Parse(Command(Cli, [
                "workflow", "dotnet", "dependencies", workspace,
                "console/obj/project.assets.json"
            ], environment: env).StandardOutput)!.AsObject();
            Check(S(dependencies["fingerprintSha256"]).Length == 64,
                "The restore evidence did not include a dependency fingerprint.");
            string history = Path.Combine(workspace, ".cmakeworkflow", "history.sqlite");
            JsonArray runs = JsonNode.Parse(Command(Cli, ["history", "runs", "--db", history, "--json"],
                environment: env).StandardOutput)!.AsArray();
            Check(runs.Any(run => S(run?["workflow"]) == "dotnet" && S(run?["status"]) == "succeeded"),
                "The .NET workflow is missing from existing History.");
            _ = Command(Cli, ["tooling", "dotnet", "verify", id, "--lock", lockSha, "--offline", "--json"],
                timeoutSeconds: 180, environment: env);
            Pass(".NET console workflow, evaluation, NuGet evidence, artifact retrieval and History");
            string consoleEntry = DotNetBuildOutput.ReadTargetPath(workspace, "console/Hello.csproj", inspection);
            VerifyEmbeddedCancellationAsync(lockSha, consoleEntry).GetAwaiter().GetResult();
            VerifyPlatformOutput(lockSha, consoleEntry);
            string publishDirectory = Path.Combine(workspace, "publish");
            if (Directory.Exists(publishDirectory))
            {
                Directory.Delete(publishDirectory, recursive: true);
            }

            JsonObject definition = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
            JsonObject publishStep = definition["nodes"]!.AsArray().Select(node => node!.AsObject())
                .Single(node => S(node["id"]) == "publish");
            publishStep["dotNet"]!["artifacts"]![0]!["path"] = "@run/missing-required-output";
            string faultManifest = Path.Combine(workspace, "missing-output.json");
            File.WriteAllText(faultManifest, definition.ToJsonString());
            JsonObject failed = Execute(faultManifest, "dotnet-missing-output", expected: 1);
            JsonObject failedPublish = Item(failed, "publish");
            Check(S(failed["status"]) == "failed" && S(failedPublish["status"]) == "failed" &&
                  failedPublish["exitCode"]?.GetValue<int>() == 0 && failedPublish["artifacts"]!.AsArray().Count == 0 &&
                  S(failedPublish["error"])
                      .Contains("artifact or report validation failed: app:", StringComparison.Ordinal),
                "A missing required publish output did not fail after a successful process exit. " +
                failed.ToJsonString());
            Pass(".NET required-artifact failure");

            string fallback = Directory.CreateDirectory(Path.Combine(workspace, "unused NuGet fallback")).FullName;
            string aotDirectory = Path.Combine(workspace, "aot");
            // Deliberately model both NuGet.config and MSBuild fallback directories independently of the runner.
            new XElement("configuration", new XElement("fallbackPackageFolders",
                new XElement("clear"), new XElement("add", new XAttribute("key", "qualification"),
                    new XAttribute("value", fallback)))).Save(Path.Combine(aotDirectory, "NuGet.Config"));
            new XElement("Project", new XElement("PropertyGroup",
                new XElement("RestoreAdditionalProjectFallbackFolders", fallback)))
                .Save(Path.Combine(aotDirectory, "Directory.Build.props"));
            string nativeAssets = Path.Combine(aotDirectory, "obj", "project.assets.json");
            string nativeManifest = Compose("aot", lockSha, RuntimeInformation.RuntimeIdentifier);
            JsonObject native;
            try
            {
                native = Execute(nativeManifest, "dotnet-nativeaot");
            }
            finally
            {
                // Report only the binding fields of this synthetic fixture, not the full assets document.
                if (File.Exists(nativeAssets))
                {
                    JsonObject assets = J(File.ReadAllText(nativeAssets));
                    Console.WriteLine("NativeAOT restore binding: " + new JsonObject
                    {
                        ["projectPath"] = assets["project"]?["restore"]?["projectPath"]?.DeepClone(),
                        ["packagesPath"] = assets["project"]?["restore"]?["packagesPath"]?.DeepClone(),
                        ["packageFolders"] = assets["packageFolders"]?.DeepClone()
                    }.ToJsonString());
                }
            }
            Check(S(native["status"]) == "succeeded" &&
                  native["nodes"]!.AsArray().Any(node =>
                      S(node?["id"]) == "variant-0-run" && S(node?["status"]) == "succeeded"),
                "The NativeAOT workflow did not publish and execute the verified binary.");
            string prerequisitePath = Path.Combine(workspace, "native-prerequisites.json");
            _ = Command(Cli,
                ["workflow", "dotnet", "artifacts", workspace, operationId,
                    "output:variant-0:dotnet.diagnostics.native-prerequisites", prerequisitePath], environment: env);
            JsonObject prerequisites = J(File.ReadAllText(prerequisitePath));
            Check(S(prerequisites["runtimeIdentifier"]) == RuntimeInformation.RuntimeIdentifier &&
                  S(prerequisites["toolchainLock"]) == lockSha &&
                  prerequisites["restore"]?["packs"] is JsonArray { Count: 3 } &&
                  prerequisites["platform"]?["files"] is JsonArray { Count: >= 2 },
                "NativeAOT publication did not retain bound compiler, linker and runtime-pack identities.");
            VerifyUnsupportedNativeTarget(lockSha);
            VerifyNativeRestoreFolderBoundary(lockSha, nativeAssets, fallback);
            Pass(".NET NativeAOT publish and verified binary execution");
            VerifyPackageCache(lockSha);
            VerifyProjectScenarios(lockSha);
            DotNetRunnerLiveTests.Run(workspace, lockSha, env);
            DotNetDiagnosticsLiveTests.Run(workspace, lockSha, env);
            VerifyProcessFailures(lockSha, consoleEntry);
            VerifyPhaseCancellationAsync(lockSha).GetAwaiter().GetResult();
            Pass(nameof(DotNetWorkflowLiveTests));
        }
        catch
        {
            foreach (string log in Directory.EnumerateFiles(workspace, "*.log", SearchOption.AllDirectories)
                         .Order(StringComparer.Ordinal))
            {
                Console.Error.WriteLine($"=== {log} ===");
                Console.Error.WriteLine(File.ReadAllText(log));
            }

            throw;
        }

        void VerifyNativeRestoreFolderBoundary(string lockSha, string assetsPath, string fallback)
        {
            byte[] original = File.ReadAllBytes(assetsPath);
            JsonObject assets = J(File.ReadAllText(assetsPath));
            JsonObject folders = assets["packageFolders"]!.AsObject();
            Check(folders.Count == 1, "NativeAOT restore included a non-workspace package folder.");
            folders.Add(fallback, new JsonObject());
            try
            {
                File.WriteAllText(assetsPath, assets.ToJsonString());
                const string project = "aot/Aot.csproj";
                DotNetExecutionSpec publish = new(project, lockSha, DotNetOperationKind.Publish)
                {
                    Configuration = "Release",
                    RuntimeIdentifier = RuntimeInformation.RuntimeIdentifier,
                    NativeAot = true,
                    NoRestore = true,
                    Inputs = [Fingerprint(project), Fingerprint("aot/Program.cs")]
                };
                JsonObject refused = Execute(WriteWorkflow("native-fallback-refusal", new("publish", publish)),
                    "dotnet-native-fallback-refusal", expected: 1);
                JsonObject step = Item(refused, "publish");
                Check(S(step["status"]) == "failed" && step["exitCode"] is null &&
                      S(step["error"]).Contains("packageFolders", StringComparison.Ordinal),
                    "NativeAOT admitted an unexpected fallback package folder. " + refused.ToJsonString());
            }
            finally
            {
                File.WriteAllBytes(assetsPath, original);
            }

            Pass(".NET NativeAOT isolated restore store and external fallback refusal");
        }

        void VerifyUnsupportedNativeTarget(string lockSha)
        {
            const string project = "aot/Aot.csproj";
            string other = OperatingSystem.IsWindows() ? "linux-x64" : "win-x64";
            DotNetExecutionSpec publish = new(project, lockSha, DotNetOperationKind.Publish)
            {
                Configuration = "Release",
                RuntimeIdentifier = other,
                NativeAot = true,
                NoRestore = true,
                Inputs = [Fingerprint(project), Fingerprint("aot/Program.cs")]
            };
            JsonObject refusal = Execute(WriteWorkflow("native-cross-target", new("publish", publish)),
                "dotnet-native-cross-target", expected: 1);
            JsonObject step = Item(refusal, "publish");
            Check(S(step["status"]) == "failed" && step["exitCode"] is null &&
                  S(step["error"]).Contains("matching native runtime identifier", StringComparison.Ordinal),
                "An unsupported NativeAOT target reached process launch. " + refusal.ToJsonString());

            DotNetExecutionSpec implicitPublish = publish with
            {
                RuntimeIdentifier = RuntimeInformation.RuntimeIdentifier,
                NoRestore = false
            };
            JsonObject implicitRestore = Execute(WriteWorkflow("native-implicit-restore", new("publish", implicitPublish)),
                "dotnet-native-implicit-restore", expected: 1);
            JsonObject restoreStep = Item(implicitRestore, "publish");
            Check(S(restoreStep["status"]) == "failed" && restoreStep["exitCode"] is null &&
                  S(restoreStep["error"]).Contains("in a separate step", StringComparison.Ordinal),
                "NativeAOT publication admitted implicit restore after prerequisite verification. " + implicitRestore.ToJsonString());
        }
        Task VerifyEmbeddedCancellationAsync(string lockSha, string entry)
        {
            string marker = Path.Combine(workspace, "cancel-started");
            string dependentMarker = Path.Combine(workspace, "cancel-dependent-started");
            DotNetExecutionSpec run = ConsoleExecution(lockSha, entry);
            return VerifyCancellationAsync("assembly", new("wait", run) { Arguments = ["wait", marker] }, marker,
                new("after", run) { Arguments = ["wait", dependentMarker], Dependencies = ["wait"] }, dependentMarker);
        }

        DotNetExecutionSpec ConsoleExecution(string lockSha, string entry)
        {
            return new(".", lockSha, DotNetOperationKind.ExecuteAssembly)
            {
                Entry = entry,
                Inputs = [Fingerprint(entry)]
            };
        }

        void VerifyPlatformOutput(string lockSha, string defaultEntry)
        {
            const string project = "console/Hello.csproj";
            const string platform = "P13Qualification";
            DotNetExecutionSpec build = new(project, lockSha, DotNetOperationKind.Build)
            {
                Configuration = "Release",
                Platform = platform,
                NoRestore = true,
                Inputs = [Fingerprint(project), Fingerprint("console/Program.cs")]
            };
            _ = Execute(WriteWorkflow("explicit-platform", new("build", build)), "dotnet-explicit-platform");
            string entry = DotNetBuildOutput.Resolve(workspace, project, lockSha, env, platform);
            Check(entry != defaultEntry && entry.Split('/').Contains(platform, StringComparer.Ordinal),
                "Evaluating the explicit MSBuild Platform did not resolve its distinct output. " + entry);
            _ = Execute(WriteWorkflow("explicit-platform-run", new("run", ConsoleExecution(lockSha, entry))),
                "dotnet-explicit-platform-run");
            Pass(".NET explicit MSBuild Platform output resolution and execution");
        }

        async Task VerifyPhaseCancellationAsync(string lockSha)
        {
            const string project = "faults/Faults.csproj";
            DotNetExecutionSpec restore = new(project, lockSha, DotNetOperationKind.Restore)
            {
                RuntimeIdentifier = RuntimeInformation.RuntimeIdentifier,
                Configuration = "Release",
                Inputs =
                [
                    Fingerprint(project), Fingerprint("faults/Directory.Build.targets"),
                    Fingerprint("faults/Program.cs")
                ]
            };
            await VerifyMsBuildBoundaryAsync("restore", restore, "Restore");
            _ = Execute(WriteWorkflow("fault-prepare-native", new("restore", restore)), "dotnet-fault-prepare-native");
            await VerifyMsBuildBoundaryAsync("compile",
                restore with { Kind = DotNetOperationKind.Build, NoRestore = true }, "CoreCompile");

            string marker = Path.Combine(workspace, "cancel-test-started");
            const string testProject = "tests/Tests.csproj";
            DotNetExecutionSpec test = new(testProject, lockSha, DotNetOperationKind.Test)
            {
                Configuration = "Release",
                Inputs = [Fingerprint(testProject), Fingerprint("tests/Cancellation.cs")],
                TestRunner = DotNetTestRunner.VSTest,
                TestFilter = "FullyQualifiedName=CMakeWorkflow.Fixture.Tests.Cancellation.StartsBeforeCancellation",
                NoRestore = true
            };
            await VerifyCancellationAsync("test", new("test", test)
            {
                Environment = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal)
                    .Add("CMWF_INPUT_FAULT_MARKER", marker)
            }, marker);

            await VerifyMsBuildBoundaryAsync("nativeaot-publish", restore with
            {
                Kind = DotNetOperationKind.Publish,
                NoRestore = true,
                NativeAot = true,
                OutputDirectory = "@run/native"
            }, "IlcCompile");

            Task VerifyMsBuildBoundaryAsync(string phase, DotNetExecutionSpec operation, string target)
            {
                string path = Path.Combine(workspace, "cancel-" + phase + "-started");
                return VerifyCancellationAsync(phase, new(phase, operation with
                {
                    GlobalProperties = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal)
                        .Add("P131FaultTarget", target).Add("P131FaultMarker", path)
                }), path);
            }
        }

        void VerifyProcessFailures(string lockSha, string entry)
        {
            DotNetExecutionSpec execute = ConsoleExecution(lockSha, entry);
            string timeoutMarker = Path.Combine(workspace, "timeout-started");
            // Node deadlines include lease acquisition, installed toolchain verification and process preparation.
            // Give slower live runners time to actually enter the wait branch, which sleeps for five minutes.
            // This changes only the fixture budget, not the Host timeout contract or the child-start requirement.
            const int timeoutSeconds = 60;
            string timeoutManifest = WriteWorkflow("timeout", new("timeout", execute)
            {
                Arguments = ["wait", timeoutMarker],
                TimeoutSeconds = timeoutSeconds
            });
            JsonObject timeout = Execute(timeoutManifest, "dotnet-timeout", expected: 1);
            JsonObject timeoutNode = Item(timeout, "timeout");
            DateTimeOffset started = timeoutNode["startedAt"]!.GetValue<DateTimeOffset>();
            DateTimeOffset finished = timeoutNode["finishedAt"]!.GetValue<DateTimeOffset>();
            TimeSpan elapsed = finished - started;
            bool markerExists = File.Exists(timeoutMarker);
            TimeSpan? markerDelay = markerExists ? File.GetLastWriteTimeUtc(timeoutMarker) - started : null;
            string evidence = FormattableString.Invariant(
                $"markerExists={markerExists}, markerDelay={markerDelay}, nodeElapsed={elapsed}. ") +
                timeout.ToJsonString();
            Check(markerExists && File.ReadAllText(timeoutMarker) == "started" &&
                  markerDelay >= TimeSpan.FromSeconds(-1) && markerDelay < elapsed &&
                  S(timeoutNode["status"]) == "failed" && timeoutNode["exitCode"] is null &&
                  S(timeoutNode["error"]).Contains(
                      FormattableString.Invariant($"Timed out after {timeoutSeconds} seconds."), StringComparison.Ordinal) &&
                  elapsed >= TimeSpan.FromSeconds(timeoutSeconds - 1) &&
                  elapsed <= TimeSpan.FromSeconds(timeoutSeconds + 30),
                "The launched .NET assembly did not produce bounded timeout evidence. " + evidence);
            Console.WriteLine(FormattableString.Invariant(
                $".NET timeout evidence: markerDelay={markerDelay}, nodeElapsed={elapsed}."));

            string crashManifest = WriteWorkflow("crash", new("crash", execute) { Arguments = ["crash"] });
            JsonObject crash = Execute(crashManifest, "dotnet-crash", expected: 1);
            Check(
                Status(crash, "crash") == "failed" &&
                Item(crash, "crash")["exitCode"]?.GetValue<int>() is not (null or 0),
                "The .NET assembly crash did not produce a failed process outcome. " + crash.ToJsonString());

            string lockMarker = Path.Combine(workspace, "invalid-lock-started");
            string invalidLock = WriteWorkflow("invalid-lock",
                new("invalid-lock", execute with { ToolchainLock = new string('f', 64) })
                {
                    Arguments = ["wait", lockMarker]
                });
            JsonObject refused = Execute(invalidLock, "dotnet-invalid-lock", expected: 1);
            JsonObject refusedStep = Item(refused, "invalid-lock");
            Check(!File.Exists(lockMarker) && S(refused["status"]) == "failed" &&
                  S(refusedStep["status"]) == "failed" && refusedStep["exitCode"] is null &&
                  S(refusedStep["error"]) == "The .NET toolchain lock is not present in the managed store.",
                "The workflow did not record pre-launch refusal of the unknown toolchain lock. " + refused.ToJsonString());
            Pass(".NET timeout, process crash and refusal of an unadmitted lock");
        }

        string WriteWorkflow(string name, DotNetWorkflowStep first, DotNetWorkflowStep? second = null)
        {
            string manifest = Path.Combine(workspace, name + "-workflow.json");
            File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(
                new DotNetWorkflowDefinition(second is null ? [first] : [first, second]),
                DotNetWorkflowJson.Default.DotNetWorkflowDefinition));
            return manifest;
        }

        async Task VerifyCancellationAsync(string name, DotNetWorkflowStep step, string marker,
            DotNetWorkflowStep? dependent = null, string? dependentMarker = null)
        {
            string manifest = WriteWorkflow("cancel-" + name, step, dependent);

            ProcessStartInfo start = new(Cli)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in new[]
                     {
                         "workflow", "dotnet", "run", workspace, manifest,
                         Path.Combine(workspace, "run-dotnet-cancel-" + name), "dotnet-cancel-" + name
                     })
            {
                start.ArgumentList.Add(argument);
            }

            foreach ((string key, string value) in env)
            {
                start.Environment[key] = value;
            }

            using Process process = Process.Start(start) ??
                                    throw new UnreachableException("Could not start the workflow CLI.");
            using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            try
            {
                string? line;
                do
                {
                    line = await process.StandardError.ReadLineAsync(deadline.Token);
                    Check(line is not null, "The workflow exited before reporting its operation id.");
                } while (!line!.StartsWith("Operation ", StringComparison.Ordinal));

                string activeId = line!["Operation ".Length..];
                Task<string> stderr = process.StandardError.ReadToEndAsync(deadline.Token);
                while (!File.Exists(marker))
                {
                    if (process.HasExited)
                    {
                        throw new UnreachableException("The .NET " + name +
                                                       " operation exited before its fault boundary. " +
                                                       await stdout + await stderr);
                    }

                    await Task.Delay(50, deadline.Token);
                }

                string[] cancel = ["workflow", "dotnet", "cancel", workspace, activeId];
                _ = Command(Cli, cancel, timeoutSeconds: 30, environment: env);
                _ = Command(Cli, cancel, timeoutSeconds: 30, environment: env);
                await process.WaitForExitAsync(deadline.Token);
                string result = await stdout;
                string diagnostic = await stderr;
                JsonObject report = J(result);
                Check(
                    process.ExitCode == 130 && S(report["status"]) == "canceled" &&
                    Status(report, step.Id) == "canceled",
                    "Cancellation did not finalize the .NET " + name + " step. " + result + diagnostic);
                if (dependent is not null)
                {
                    Check(
                        !File.Exists(dependentMarker) &&
                        string.IsNullOrEmpty(S(Item(report, dependent.Id)["startedAt"])),
                        "The canceled workflow dispatched the dependent .NET step.");
                }

                Pass(".NET cancellation during " + name);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }

        void VerifyProjectScenarios(string lockSha)
        {
            string[] scenarios = ["solution", "multitarget", "web", "tests"];
            foreach (string scenario in scenarios)
            {
                JsonObject result = Execute(Compose(scenario, lockSha), "dotnet-" + scenario);
                Check(S(result["status"]) == "succeeded", "The .NET " + scenario + " workflow did not succeed.");
                Pass(".NET " + scenario + " workflow");
            }

            File.AppendAllText(Path.Combine(workspace, "tests", "Tests.cs"),
                "\npublic sealed class Failure { [Xunit.Fact] public void Fails() => Xunit.Assert.True(false, \"Expected acceptance failure.\"); }\n");
            JsonObject failure = Execute(Compose("tests", lockSha), "dotnet-test-failure", expected: 1);
            JsonObject failedTest = failure["nodes"]!.AsArray().Select(node => node!.AsObject())
                .Single(node => S(node["id"]) == "variant-0");
            Check(S(failedTest["status"]) == "failed" &&
                  failedTest["artifacts"]!.AsArray().Any(artifact => S(artifact?["name"]) == "tests.normalized"),
                "The failed test run did not retain normalized evidence.");
            Pass(".NET failed-test evidence");
        }

        void VerifyPackageCache(string lockSha)
        {
            string fallback = Directory.CreateDirectory(Path.Combine(workspace, "unused Pack fallback")).FullName;
            // Reproduce a machine NuGet fallback on every runner without introducing an untracked MSBuild import.
            new XElement("configuration", new XElement("fallbackPackageFolders",
                new XElement("clear"), new XElement("add", new XAttribute("key", "qualification"),
                    new XAttribute("value", fallback)))).Save(Path.Combine(workspace, "package", "NuGet.Config"));
            JsonObject prepared = Execute(Compose("package", lockSha), "dotnet-package");
            Check(S(prepared["status"]) == "succeeded", "The .NET package fixture did not build.");

            const string project = "package/Package.csproj";
            const string source = "package/Marker.cs";
            string entry = DotNetBuildOutput.Resolve(workspace, project, lockSha, env);
            NodeExecutionInput sourceTree = DotNetInputTrees.CaptureAsync(workspace, "package").GetAwaiter().GetResult();
            DotNetExecutionSpec pack = new(project, lockSha, DotNetOperationKind.Pack)
            {
                Configuration = "Release",
                NoRestore = true,
                NoBuild = true,
                Cache = true,
                OutputDirectory = "@run/packages",
                GlobalProperties = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal)
                    .Add("Deterministic", "true").Add("ContinuousIntegrationBuild", "true"),
                Inputs =
                [
                    sourceTree, Fingerprint(project), Fingerprint(source), Fingerprint("package/packages.lock.json"),
                    Fingerprint("package/obj/project.assets.json"),
                    Fingerprint(entry), Fingerprint(Path.ChangeExtension(entry, ".deps.json")),
                    Fingerprint(Path.ChangeExtension(entry, ".pdb"))
                ],
                Artifacts = [new("package", "@run/packages/CMakeWorkflow.Fixture.Package.1.0.0.nupkg")]
            };
            string manifest = Path.Combine(workspace, "package-cache.json");
            File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(
                new DotNetWorkflowDefinition([new("pack", pack)]),
                DotNetWorkflowJson.Default.DotNetWorkflowDefinition));

            JsonNode? first = Execute(manifest, "dotnet-cache-miss")["nodes"]![0];
            JsonNode? second = Execute(manifest, "dotnet-cache-hit")["nodes"]![0];
            Check(first?["actionCacheKey"] is null && S(second?["actionCacheKey"]).Length == 64 &&
                  S(first?["artifacts"]?[0]?["sha256"]) == S(second?["artifacts"]?[0]?["sha256"]),
                "The Action Cache did not restore the package with its original artifact digest. First: " +
                first?.ToJsonString() + "; second: " + second?.ToJsonString() + "; generated imports: " +
                File.ReadAllText(Path.Combine(workspace, "package", "obj", "Package.csproj.nuget.g.props")));
            string props = Path.Combine(workspace, "Directory.Build.props");
            File.WriteAllText(props, "<Project><PropertyGroup><PackageDescription>Changed ancestor input</PackageDescription></PropertyGroup></Project>");
            try
            {
                JsonNode? uncached = Execute(manifest, "dotnet-cache-import-drift")["nodes"]![0];
                Check(uncached?["actionCacheKey"] is null &&
                      S(uncached?["artifacts"]?[0]?["sha256"]) != S(first?["artifacts"]?[0]?["sha256"]),
                    "Pack reused a cached artifact after an ancestor MSBuild import changed the package.");
            }
            finally
            {
                File.Delete(props);
            }

            File.AppendAllText(Path.Combine(workspace, source), "\n// Acceptance source drift.\n");
            JsonObject drift = Execute(manifest, "dotnet-cache-source-drift", expected: 1);
            Check(S(drift["nodes"]?[0]?["error"]).Contains("changed", StringComparison.OrdinalIgnoreCase),
                "Source drift was not detected before Action Cache lookup.");
            Pass(".NET package Action Cache and source drift");
        }

        NodeExecutionInput Fingerprint(string path) => new(path,
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(workspace, path)))));

        string Compose(string scenario, string lockSha, params string[] arguments)
        {
            string script = Path.Combine(Root, "examples", "scripting", "dotnet", "workflow.cs");
            CommandResult generated = Command(Cli, [
                    "script", "compose", script, "--output-dir", workspace,
                    "--timeout-seconds", "900", "--", scenario, workspace, lockSha, .. arguments
                ],
                timeoutSeconds: 960, environment: env, workingDirectory: Root);
            string receipt = generated.StandardOutput.Split('\n').Select(line => line.Trim())
                .Single(line => line.StartsWith("SHA-256 ", StringComparison.Ordinal));
            int separator = receipt.IndexOf("  ", StringComparison.Ordinal);
            Check(separator > 0, "Script composition did not report a manifest path.");
            string manifest = receipt[(separator + 2)..];
            _ = Command(Cli, ["workflow", "dotnet", "plan", workspace, manifest], timeoutSeconds: 180,
                environment: env);
            return manifest;
        }

        JsonObject Execute(string workflow, string request, int expected = 0)
        {
            string output = Path.Combine(workspace, "run-" + request);
            CommandResult execution = Command(Cli,
                ["workflow", "dotnet", "run", workspace, workflow, output, request, "--jobs", "2"],
                expected: expected, timeoutSeconds: 900, environment: env);
            operationId =
                execution.StandardError.Split('\n').Select(line => line.Trim())
                    .Single(line => line.StartsWith("Operation ", StringComparison.Ordinal))["Operation ".Length..];
            return JsonNode.Parse(execution.StandardOutput)!.AsObject();
        }
    }
}
