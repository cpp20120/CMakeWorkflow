using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.IntegrationTests.Support;
using static CMakeWorkflow.IntegrationTests.Support.TestHarness;

namespace CMakeWorkflow.IntegrationTests.Execution;

internal static class DotNetDiagnosticsLiveTests
{
    internal static void Run(string workspace, string lockSha, Dictionary<string, string> environment)
    {
        const string fixture = "diagnostics";
        const string project = fixture + "/Diagnostics.csproj";
        const string canary = "CmwfSyntheticBinlogSecret61d8";
        CopyFixture("dotnet/" + fixture, Path.Combine(workspace, fixture));

        DotNetExecutionSpec restore = new(project, lockSha, DotNetOperationKind.Restore)
        {
            Configuration = "Release",
            Inputs = [Fingerprint(project), Fingerprint(fixture + "/Program.cs")]
        };
        DotNetExecutionSpec build = restore with
        {
            Kind = DotNetOperationKind.Build,
            NoRestore = true,
            Binlog = "@run/build.binlog"
        };
        (string operation, _) = Execute("default-binlog", [
            new("restore", restore),
            new("build", build) { Dependencies = ["restore"] }
        ]);
        string summarized = File.ReadAllText(Download(operation, "build", "dotnet.diagnostics.msbuild"));
        DotNetBinlogInspection binlog =
            JsonSerializer.Deserialize(summarized, DotNetWorkflowJson.Default.DotNetBinlogInspection)!;
        Check(binlog.SourceSha256 is { Length: 64 } &&
              binlog.Events.Any(item => item.Kind == "TargetStartedEventArgs") &&
              !summarized.Contains(canary, StringComparison.Ordinal) && binlog.Events.All(item =>
                  item.Message.Length == 0 &&
                  item.ProjectFile is null && item.TargetName is null && item.EvaluatedProperties is null),
            "Default binlog publication leaked Workspace-controlled text or lost structural evidence.");
        Check(
            !Directory.EnumerateFiles(Path.Combine(workspace, "dotnet-diagnostics-default-binlog"), "*.binlog",
                SearchOption.AllDirectories).Any(),
            "The default retention policy left a raw MSBuild binlog behind.");

        DotNetExecutionSpec publishRaw = build with
        {
            BinlogRetention = DotNetBinlogRetention.PublishRaw,
            Artifacts = [new("binary-log", "@run/build.binlog")]
        };
        (string rawOperation, _) = Execute("raw-binlog", [new("build", publishRaw)]);
        string rawBinlog = Download(rawOperation, "build", "binary-log");
        DotNetBinlogInspection published = JsonSerializer.Deserialize(
            File.ReadAllBytes(Download(rawOperation, "build", "dotnet.diagnostics.msbuild")),
            DotNetWorkflowJson.Default.DotNetBinlogInspection)!;
        CommandResult examined = Command(Cli, ["workflow", "dotnet", "binlog", workspace, rawBinlog, "--lock", lockSha],
            environment: environment);
        Check(
            published.SourceSha256 == Digest(rawBinlog) &&
            examined.StandardOutput.Contains(canary, StringComparison.Ordinal),
            "Explicit binary log publication and inspection did not preserve the synthetic target.");
        Pass(".NET binlog temporary cleanup, summary disclosure limits and explicit raw publication");

        string entry = DotNetBuildOutput.Resolve(workspace, project, lockSha, environment);
        DotNetExecutionSpec application = new(".", lockSha, DotNetOperationKind.ExecuteAssembly)
        {
            Entry = entry,
            Inputs = [Fingerprint(entry)]
        };
        DotNetExecutionSpec eventPipe = application with
        {
            Profile = DotNetDiagnosticProfile.EventPipe,
            Artifacts = [new("nettrace", "@run/application.nettrace")]
        };
        (string eventOperation, _) = Execute("eventpipe", [new("run", eventPipe)]);
        string trace = Download(eventOperation, "run", "nettrace");
        DotNetEventPipeInspection managed = JsonSerializer.Deserialize(
            File.ReadAllBytes(Download(eventOperation, "run", "dotnet.diagnostics.eventpipe")),
            DotNetWorkflowJson.Default.DotNetEventPipeInspection)!;
        Check(managed.SourceSha256 == Digest(trace) && managed.SourceBytes == new FileInfo(trace).Length &&
              managed.EventsRead > 0 &&
              managed.EventCounts.GetValueOrDefault("cpu-sample") > 0 &&
              managed.EventCounts.GetValueOrDefault("allocation-tick") > 0,
            "The EventPipe evidence did not match its trace or include CPU and allocation samples.");
        Pass(".NET verified EventPipe trace and structured runtime evidence");

        DotNetWorkflowStep native = new("run", application with { Profile = DotNetDiagnosticProfile.Native });
        if (Environment.GetEnvironmentVariable("CMWF_TEST_DOTNET_NATIVE_PROFILE") == "1")
        {
            (string nativeOperation, _) = Execute("native-profile", [native]);
            JsonObject capture = J(File.ReadAllText(Download(nativeOperation, "run", "dotnet.diagnostics.native")));
            Check(S(capture["evidence"]?["rawTraceSha256"]).Length == 64 &&
                  S(capture["evidence"]?["backend"]) == (OperatingSystem.IsLinux() ? "perf" : "etw"),
                "Native profiling did not bind the selected backend's trace.");
            Pass(".NET native process profiling through the existing profiler");
        }
        else if (OperatingSystem.IsMacOS())
        {
            (_, JsonObject report) = Execute("native-profile-unavailable", [native], expected: 1);
            Check(S(Item(report, "run")["error"]).Contains("Linux perf and Windows ETW", StringComparison.Ordinal),
                "Unavailable typed .NET native profiling did not report its platform boundary.");
            Pass(".NET native profiler availability boundary");
        }

        NodeExecutionInput Fingerprint(string path) => new(path, Digest(Path.Combine(workspace, path)));

        (string Operation, JsonObject Report) Execute(string scenario, DotNetWorkflowStep[] steps, int expected = 0)
        {
            string request = "dotnet-diagnostics-" + scenario;
            string manifest = Path.Combine(workspace, request + ".json");
            string output = Path.Combine(workspace, request);
            File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(new DotNetWorkflowDefinition([.. steps]),
                DotNetWorkflowJson.Default.DotNetWorkflowDefinition));
            CommandResult result = Command(Cli, ["workflow", "dotnet", "run", workspace, manifest, output, request],
                expected: expected, timeoutSeconds: 300, environment: environment);
            string id = result.StandardError.Split('\n').Select(line => line.Trim())
                .Single(line => line.StartsWith("Operation ", StringComparison.Ordinal))["Operation ".Length..];
            return (id, J(result.StandardOutput));
        }

        string Download(string operationId, string step, string name)
        {
            string target = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
            _ = Command(Cli,
                ["workflow", "dotnet", "artifacts", workspace, operationId, $"output:{step}:{name}", target],
                environment: environment);
            return target;
        }
    }

    private static string Digest(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
