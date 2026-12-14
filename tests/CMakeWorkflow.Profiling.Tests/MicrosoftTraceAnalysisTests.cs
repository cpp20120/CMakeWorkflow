using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Analysis;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Tests;

internal static class MicrosoftTraceAnalysisTests
{
    internal static async Task RunAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-traceprocessing-tests-");
        try
        {
            string worker = Path.Combine(temp.FullName, "trusted-worker.exe");
            string etl = Path.Combine(temp.FullName, "capture.etl");
            await File.WriteAllTextAsync(worker, "");
            await File.WriteAllTextAsync(etl, "fixture ETL bytes");
            string digest = await ProfileArtifactHash.Sha256Async(etl, CancellationToken.None);
            DateTimeOffset start = new(2026, 1, 2, 1, 0, 0, TimeSpan.Zero);
            TraceProcessingAnalyzer.Target target = new("cpu", "tool.exe", 42, start, start.AddSeconds(1));
            FixtureWorker process = new(target);
            TraceProcessingAnalyzer analyzer = new(process, worker);

            await TraceProcessingProjectsSamplesAndIncompleteEvidenceAsync(analyzer, target, etl, temp.FullName,
                digest);
            Require(process.Response is { } success && !Directory.Exists(Path.GetDirectoryName(success)),
                "Successful worker output directory was retained.");
            await TraceProcessingOmitsUnavailableMetricsAsync(analyzer, process, target, etl, temp.FullName, digest);
            await TraceProcessingRejectsMismatchedDigestAsync(analyzer, process, target, etl, temp.FullName);
            await TraceProcessingRejectsCorruptResponseAsync(analyzer, process, target, etl, temp.FullName, digest);
            await TraceProcessingCleansCanceledWorkerStagingAsync(analyzer, process, target, etl, temp.FullName,
                digest);
            await TraceProcessingCancellationKillsProcessTreeAsync(temp.FullName);

            process.Legacy = true;
            Require(await analyzer.TryAnalyzeAsync(etl, temp.FullName, digest, target, CancellationToken.None) is null,
                "The old helper's capability response did not preserve the legacy analysis path.");
            Console.WriteLine("PASS TraceProcessingUsesLegacyHelperWhenCapabilityIsAbsent");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task TraceProcessingProjectsSamplesAndIncompleteEvidenceAsync(TraceProcessingAnalyzer analyzer,
        TraceProcessingAnalyzer.Target target, string etl, string directory, string digest)
    {
        EtwAnalysisResult result =
            await analyzer.TryAnalyzeAsync(etl, directory, digest, target, CancellationToken.None)
            ?? throw new UnreachableException("TraceProcessing did not run.");
        using JsonDocument summary = JsonDocument.Parse(await File.ReadAllTextAsync(result.Summary));
        using JsonDocument sample = JsonDocument.Parse((await File.ReadAllLinesAsync(result.Samples)).Single());
        using JsonDocument stacks = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(Path.GetDirectoryName(result.Summary)!, target.CaptureId + ".stacks.json")));
        JsonElement row = sample.RootElement;
        Require(result.EventDump.Length == 0 && result.Analysis?.Status == "partial" &&
                result.Analysis.Measurements.Single() is { Name: "targetCpuSamples", Value: 2, Unit: "samples" } &&
                summary.RootElement.GetProperty("lostEvents").GetInt64() == 3 &&
                summary.RootElement.GetProperty("sampleRowsOmitted").GetInt32() == 1 &&
                summary.RootElement.GetProperty("rawTraceSha256").GetString() == digest &&
                row.GetProperty("processId").GetInt32() == 42 &&
                row.GetProperty("threadId").GetInt32() == 5 &&
                row.GetProperty("threadStartedAt").GetDateTimeOffset() == target.Started &&
                row.GetProperty("traceNanoseconds").GetInt64() == 500 &&
                row.GetProperty("rawStack").GetString()!.StartsWith("0x1000;", StringComparison.Ordinal) &&
                row.GetProperty("stackModules")[0].GetString() == "tool.exe" &&
                row.GetProperty("stackModules").GetArrayLength() == TraceProcessingProtocol.MaximumFrames &&
                row.GetProperty("stackTruncated").GetBoolean() &&
                stacks.RootElement.GetProperty("truncatedFrames").GetInt32() == 3,
            "TraceProcessing provenance, sample data or incomplete-trace status differs.");
        Console.WriteLine("PASS " + nameof(TraceProcessingProjectsSamplesAndIncompleteEvidenceAsync));
    }

    private static async Task TraceProcessingOmitsUnavailableMetricsAsync(TraceProcessingAnalyzer analyzer,
        FixtureWorker process, TraceProcessingAnalyzer.Target target, string etl, string directory, string digest)
    {
        foreach (TraceProcessingProtocol.Availability status in new[]
                 {
                     TraceProcessingProtocol.Availability.MissingSamples,
                     TraceProcessingProtocol.Availability.AmbiguousTarget,
                     TraceProcessingProtocol.Availability.TargetNotFound
                 })
        {
            process.Availability = status;
            EtwAnalysisResult result = await analyzer.TryAnalyzeAsync(etl, directory, digest, target,
                                           CancellationToken.None)
                                       ?? throw new UnreachableException("TraceProcessing did not run.");
            using JsonDocument summary = JsonDocument.Parse(await File.ReadAllTextAsync(result.Summary));
            Require(result.Analysis is { Status: "unavailable", Measurements.Count: 0 } &&
                    summary.RootElement.GetProperty("targetCpuSamples").ValueKind == JsonValueKind.Null &&
                    summary.RootElement.GetProperty("cpuSampleAvailability").GetString() == status.ToString() &&
                    new FileInfo(result.Samples).Length == 0,
                $"Unavailable source {status} published a CPU measurement.");
        }

        Console.WriteLine("PASS " + nameof(TraceProcessingOmitsUnavailableMetricsAsync));
    }

    private static async Task TraceProcessingRejectsMismatchedDigestAsync(TraceProcessingAnalyzer analyzer,
        FixtureWorker process, TraceProcessingAnalyzer.Target target, string etl, string directory)
    {
        int calls = process.DecodeCalls;
        try
        {
            _ = await analyzer.TryAnalyzeAsync(etl, directory, new string('0', 64), target, CancellationToken.None);
            throw new UnreachableException("Mismatched trace digest was accepted.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("SHA-256", StringComparison.Ordinal))
        {
            Require(calls == process.DecodeCalls, "Changed ETL reached the worker.");
        }

        Console.WriteLine("PASS " + nameof(TraceProcessingRejectsMismatchedDigestAsync));
    }

    private static async Task TraceProcessingRejectsCorruptResponseAsync(TraceProcessingAnalyzer analyzer,
        FixtureWorker process, TraceProcessingAnalyzer.Target target, string etl, string directory, string digest)
    {
        process.Corrupt = true;
        try
        {
            _ = await analyzer.TryAnalyzeAsync(etl, directory, digest, target, CancellationToken.None);
            throw new UnreachableException("Corrupted response was accepted.");
        }
        catch (EndOfStreamException)
        {
            Require(process.Response is { } path && !Directory.Exists(Path.GetDirectoryName(path)),
                "Invalid worker output directory was retained.");
        }

        Console.WriteLine("PASS " + nameof(TraceProcessingRejectsCorruptResponseAsync));
    }

    private static async Task TraceProcessingCleansCanceledWorkerStagingAsync(TraceProcessingAnalyzer analyzer,
        FixtureWorker process, TraceProcessingAnalyzer.Target target, string etl, string directory, string digest)
    {
        using CancellationTokenSource cancellation = new();
        process.Cancel = cancellation.Cancel;
        try
        {
            _ = await analyzer.TryAnalyzeAsync(etl, directory, digest, target, cancellation.Token);
            throw new UnreachableException("Canceled worker returned success.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Require(process.Response is { } path && !Directory.Exists(Path.GetDirectoryName(path)),
                "Canceled worker output directory was retained.");
        }

        Console.WriteLine("PASS " + nameof(TraceProcessingCleansCanceledWorkerStagingAsync));
    }

    internal static async Task PerfToolkitReadsUpstreamTraceAsync(string worker, string fixture)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-toolkit-tests-");
        try
        {
            string raw = Path.Combine(temp.FullName, "fixture.perf.data");
            File.Copy(fixture, raw);
            string digest = await ProfileArtifactHash.Sha256Async(raw, CancellationToken.None);
            Require(digest == "c96371a56494942fcc7fe326a306b42ed11336bf2719ae919c1ac617b8d3e81b",
                "The upstream perf fixture digest differs.");
            // Trace-controlled discovery settings must be ignored.
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "PluginLoadExclusions"),
                PerfToolkitProtocol.Plugin + ".dll");
            PerfToolkitAnalyzer analyzer = new(new ProfileProcess(), Path.GetFullPath(worker));
            JsonObject result =
                await analyzer.TryAnalyzeAsync(raw, temp.FullName, digest, "upstream", CancellationToken.None)
                ?? throw new UnreachableException("Perf Toolkit worker was not found.");
            Require(result["genericEventRows"]?.GetValue<int>() == 1003 &&
                    result["rawTraceSha256"]?.GetValue<string>() == digest &&
                    result["attribution"]?.GetValue<string>() == "entire trace" &&
                    result["workerPeakRssBytes"]?.GetValue<long>() > 0 &&
                    result["eventLoss"] is null &&
                    result["cpuSamples"] is null && result["cpuSampleStatus"]?.GetValue<string>() == "unavailable" &&
                    !result.ContainsKey("targetCpuSamples"),
                "Upstream Generic Events table or normalized semantics differ.");
            await PerfToolkitBinaryTests.CheckSchedulerAsync(raw, temp.FullName, result);
            Console.WriteLine(result.ToJsonString());
            Console.WriteLine("PASS " + nameof(PerfToolkitReadsUpstreamTraceAsync));

            await File.WriteAllBytesAsync(raw, [1, 2, 3]);
            string malformedDigest = await ProfileArtifactHash.Sha256Async(raw, CancellationToken.None);
            try
            {
                _ = await analyzer.TryAnalyzeAsync(raw, temp.FullName, malformedDigest, CancellationToken.None);
                throw new UnreachableException("Perf Toolkit accepted invalid binary data.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("Perf Toolkit perf.data processing",
                                                              StringComparison.Ordinal))
            {
                Console.WriteLine("PASS PerfToolkitRejectsInvalidInput");
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    internal static async Task PerfToolkitNativeCliAnalyzesSavedCaptureAsync(string cli, string fixture)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-native-perf-toolkit-tests-");
        try
        {
            const string rawName = "capture.perf.data";
            string raw = Path.Combine(temp.FullName, rawName);
            File.Copy(fixture, raw);
            string digest = await ProfileArtifactHash.Sha256Async(raw, CancellationToken.None);
            JsonObject capture = new()
            {
                ["captureId"] = "capture",
                ["backend"] = "perf",
                ["mode"] = "cpu",
                ["status"] = "complete",
                ["startedAt"] = "2026-01-01T00:00:00Z",
                ["finishedAt"] = "2026-01-01T00:00:01Z",
                ["eventSource"] = "perf record",
                ["rawTrace"] = rawName,
                ["rawTraceSha256"] = digest
            };
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "capture.results.json"), capture.ToJsonString());

            CommandResult result = await new ProfileProcess().RunAsync(Path.GetFullPath(cli),
                ["profile", "analyze", temp.FullName], temp.FullName, TimeSpan.FromMinutes(2),
                null, CancellationToken.None);
            Require(!result.TimedOut && result.ExitCode == 0, "Native CLI perf analysis failed: " + result.Output);
            using JsonDocument analysis = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(temp.FullName, "analysis.json")));
            JsonElement item = analysis.RootElement.EnumerateArray().Single();
            JsonElement toolkit = item.GetProperty("toolkitAnalysis");
            Require(toolkit.GetProperty("cpuSamples").GetInt64() == 52 &&
                    toolkit.GetProperty("cpuSampleStatus").GetString() == "complete" &&
                    toolkit.GetProperty("rawTraceSha256").GetString() == digest &&
                    item.GetProperty("reportedSamples").GetInt32() == 52 &&
                    item.GetProperty("summary").GetProperty("samples").GetInt32() == 52 &&
                    File.Exists(Path.Combine(temp.FullName, item.GetProperty("modules").GetString()!)) &&
                    File.Exists(Path.Combine(temp.FullName, toolkit.GetProperty("stacks").GetString()!)) &&
                    File.Exists(Path.Combine(temp.FullName, item.GetProperty("stacks").GetString()!)) &&
                    File.Exists(Path.Combine(temp.FullName, item.GetProperty("report").GetString()!)) &&
                    await ProfileArtifactHash.Sha256Async(raw, CancellationToken.None) == digest,
                "The native CLI did not expose both pinned Toolkit and existing perf analysis.");
            await VerifyNativePerfHistoryAsync(cli, temp.FullName);
            Console.WriteLine("PASS " + nameof(PerfToolkitNativeCliAnalyzesSavedCaptureAsync));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyNativePerfHistoryAsync(string cli, string directory)
    {
        string catalog = Path.Combine(directory, "history.sqlite");
        ProfileProcess process = new();

        async Task<string> HistoryAsync(params string[] args)
        {
            CommandResult result = await process.RunAsync(Path.GetFullPath(cli),
                ["history", .. args, "--db", catalog, "--json"], directory, TimeSpan.FromMinutes(1), null,
                CancellationToken.None);
            ProfileEnvironment.RequireSuccess(result, "Native CLI History");
            return result.Stdout ?? result.Output;
        }

        _ = await HistoryAsync("import", directory);
        using JsonDocument runs = JsonDocument.Parse(await HistoryAsync("runs"));
        string runId = runs.RootElement.EnumerateArray().Single().GetProperty("id").GetString()!;
        using JsonDocument detail = JsonDocument.Parse(await HistoryAsync("show", runId));
        JsonElement metric = detail.RootElement.GetProperty("measurements").EnumerateArray()
            .Single(item => item.GetProperty("metric").GetString() == "perfToolkitCpuSamples");
        string?[] artifactTypes =
        [
            .. detail.RootElement.GetProperty("artifacts").EnumerateArray()
                .Select(artifact => artifact.GetProperty("type").GetString())
        ];
        Require(metric.GetProperty("unit").GetString() == "samples" && metric.GetProperty("value").GetDouble() == 52 &&
                metric.GetProperty("method").GetString() == "Microsoft LinuxTracepoints binary CPU samples" &&
                artifactTypes.Contains("perf-toolkit-stacks", StringComparer.Ordinal) &&
                artifactTypes.Contains("perf-modules", StringComparer.Ordinal),
            "Native History changed the worker's units, method or artifact contract.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new UnreachableException(message);
        }
    }

    private static async Task TraceProcessingCancellationKillsProcessTreeAsync(string directory)
    {
        string pidPath = Path.Combine(directory, "worker-pids");
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(20));
        Task<CommandResult> execution = new ProfileProcess().RunAsync("dotnet",
            [typeof(MicrosoftTraceAnalysisTests).Assembly.Location, "--traceprocessing-tree-parent", pidPath],
            directory, TimeSpan.FromMinutes(1), null, cancellation.Token);
        try
        {
            while (!File.Exists(pidPath))
            {
                await Task.Delay(25, cancellation.Token);
            }

            string[] pids = (await File.ReadAllTextAsync(pidPath, cancellation.Token)).Split(' ');
            int parent = int.Parse(pids[0], CultureInfo.InvariantCulture);
            int child = int.Parse(pids[1], CultureInfo.InvariantCulture);
            Require(IsRunning(parent) && IsRunning(child), "Worker process tree did not start.");
            await cancellation.CancelAsync();
            try
            {
                _ = await execution.WaitAsync(TimeSpan.FromSeconds(10));
                throw new UnreachableException("Canceled process-tree fixture reported success.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                using CancellationTokenSource finished = new(TimeSpan.FromSeconds(5));
                while (IsRunning(parent) || IsRunning(child))
                {
                    await Task.Delay(25, finished.Token);
                }
            }

            Console.WriteLine("PASS " + nameof(TraceProcessingCancellationKillsProcessTreeAsync));
        }
        finally
        {
            await cancellation.CancelAsync();
            try
            {
                _ = await execution.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }
    }

    internal static async Task RunProcessTreeFixtureAsync(string pidPath)
    {
        ProcessStartInfo start = new("dotnet")
        {
            UseShellExecute = false,
            ArgumentList = { typeof(MicrosoftTraceAnalysisTests).Assembly.Location, "--traceprocessing-tree-child" }
        };
        using Process child = Process.Start(start) ?? throw new UnreachableException("Could not start worker child.");
        await File.WriteAllTextAsync(pidPath + ".tmp",
            FormattableString.Invariant($"{Environment.ProcessId} {child.Id}"));
        File.Move(pidPath + ".tmp", pidPath);
        await child.WaitForExitAsync();
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            if (OperatingSystem.IsLinux())
            {
                // An orphaned zombie in a container has already terminated.
                string stat = File.ReadAllText($"/proc/{pid}/stat");
                return stat[stat.LastIndexOf(')') + 2] != 'Z';
            }

            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException)
        {
            return false;
        }
    }

    private sealed class FixtureWorker(TraceProcessingAnalyzer.Target target) : IProfileProcess
    {
        internal TraceProcessingProtocol.Availability Availability { get; set; }
        internal string? Response { get; private set; }
        internal int DecodeCalls { get; private set; }
        internal bool Corrupt { get; set; }
        internal bool Legacy { get; set; }
        internal Action? Cancel { get; set; }

        public Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            string workingDirectory, TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment,
            CancellationToken cancellationToken)
        {
            if (arguments is ["--capabilities"])
            {
                return Task.FromResult(Legacy
                    ? new CommandResult(2, "Unknown arguments", false)
                    : new CommandResult(0, TraceProcessingProtocol.Capability, false));
            }

            Require(arguments is [TraceProcessingProtocol.Command, _, _, "42", _, _] &&
                    workingDirectory == Path.GetDirectoryName(executable) &&
                    timeout == TimeSpan.FromMinutes(15), "Unexpected worker invocation.");
            DecodeCalls++;
            Response = arguments[2];
            using BinaryWriter result = new(File.Create(Response));
            Cancel?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            long start = target.Started.UtcTicks;
            long end = target.Finished.UtcTicks;
            TraceProcessingProtocol.WriteHeader(result, new(Availability, 3, 0, 0, start, end, start, end, "tool.exe"));
            if (!Corrupt)
            {
                bool available = Availability == TraceProcessingProtocol.Availability.Available;
                result.Write(available ? 2 : 0);
                result.Write(available ? 1 : 0);
                if (available)
                {
                    TraceProcessingProtocol.Frame[] frames =
                    [
                        .. Enumerable.Repeat(
                            new TraceProcessingProtocol.Frame(0x1000, "tool.exe"),
                            TraceProcessingProtocol.MaximumFrames)
                    ];
                    TraceProcessingProtocol.WriteSample(result,
                        new(start + 5, 500, 5, start, end, 2, 0x1000, "tool.exe", 3, frames));
                }
            }

            return Task.FromResult(new CommandResult(0, "", false));
        }
    }
}