using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Analysis;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Tests;

internal static class PerfToolkitBinaryTests
{
    internal static async Task RunAsync(string worker, string fixtures)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmw-perf-toolkit-tests-");
        try
        {
            PerfToolkitAnalyzer analyzer = new(new ProfileProcess(), Path.GetFullPath(worker));
            string fp = Path.Combine(fixtures, "cpu-fp.perf.data");
            JsonObject recorded = await AnalyzeAsync(analyzer, fp, temp.FullName, "fp");
            Require(recorded["cpuSamples"]?.GetValue<long>() == 52 &&
                    recorded["cpuSampleStatus"]?.GetValue<string>() == "complete" &&
                    recorded["samplesWithProcessAndThreadIds"]?.GetValue<long>() == 52 &&
                    recorded["samplesWithRecordedCallchains"]?.GetValue<long>() == 52 &&
                    recorded["callchainStatus"]?.GetValue<string>() == "recorded-addresses" &&
                    recorded["symbolResolution"]?.GetValue<string>() == "unavailable" &&
                    recorded["scheduling"]?["switches"]?["status"]?.GetValue<string>() == "unavailable" &&
                    recorded["scheduling"]?["switches"]?["cookedRecords"] is null,
                "Frame-pointer capture evidence or absent scheduler source differs.");

            string[] rows =
                await File.ReadAllLinesAsync(Path.Combine(temp.FullName, recorded["samples"]!.GetValue<string>()));
            // perf script orders records by timestamp. The worker preserves CPU sample file order.
            string earliest = rows.Single(row =>
                row.Contains("\"perfNanoseconds\":45501887927193,", StringComparison.Ordinal));
            using JsonDocument first = JsonDocument.Parse(earliest);
            JsonElement sample = first.RootElement;
            using JsonDocument stacks = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(temp.FullName, recorded["stacks"]!.GetValue<string>())));
            Require(rows.Length == 52 && sample.GetProperty("processId").GetUInt32() == 807438 &&
                    sample.GetProperty("threadId").GetUInt32() == 807438 &&
                    sample.GetProperty("cpu").ValueKind == JsonValueKind.Null &&
                    sample.GetProperty("perfNanoseconds").GetUInt64() == 45501887927193 &&
                    sample.GetProperty("rawCallchain")[0].GetString() == "0xfffffffffffffe00" &&
                    sample.GetProperty("rawCallchain")[1].GetString() ==
                    sample.GetProperty("instructionPointer").GetString() &&
                    stacks.RootElement.GetProperty("parsedSamples").GetInt32() == 52 &&
                    stacks.RootElement.GetProperty("resolvedFrames").GetInt32() == 0 &&
                    stacks.RootElement.GetProperty("unresolvedFrames").GetInt32() > 0,
                "Sample fields, callchain metadata or StackEvidence resolution quality differ.");

            JsonObject dwarf = await AnalyzeAsync(analyzer, Path.Combine(fixtures, "cpu-dwarf.perf.data"),
                temp.FullName, "dwarf");
            Require(dwarf["cpuSamples"]?.GetValue<long>() == 7 &&
                    dwarf["samplesWithOfflineUnwindDataRequested"]?.GetValue<long>() == 7 &&
                    dwarf["cpuSampleStatus"]?.GetValue<string>() == "complete" &&
                    dwarf["callchainStatus"]?.GetValue<string>() is "partial" or "unavailable",
                "A raw DWARF capture was presented as fully unwound.");

            JsonObject zero = await AnalyzeAsync(analyzer, Path.Combine(fixtures, "cpu-zero.perf.data"), temp.FullName,
                "zero");
            Require(zero["cpuSamples"]?.GetValue<long>() == 0 &&
                    zero["cpuSampleStatus"]?.GetValue<string>() == "complete" &&
                    zero["callchainStatus"]?.GetValue<string>() == "unavailable",
                "The configured sampling source with zero observed samples was reported unavailable.");

            await CheckIncompleteAsync(analyzer, fp, temp.FullName);
            await CheckCapabilityAndCleanupAsync(fp, temp.FullName);
            Console.WriteLine("PASS PerfToolkitReadsCpuIdentityCallchainsAndObservedZeros");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    internal static async Task CheckSchedulerAsync(string trace, string directory, JsonObject result)
    {
        JsonNode schedule = result["scheduling"]!;
        Require(schedule["switches"]?["status"]?.GetValue<string>() == "complete" &&
                schedule["switches"]?["cookedRecords"]?.GetValue<long>() == 285 &&
                schedule["wakeups"]?["cookedRecords"] is null && schedule["newTaskWakeups"]?["cookedRecords"] is null &&
                schedule["runningIntervals"] is null && schedule["readyLatency"] is null,
            "Scheduler observed records or absent provider semantics differ.");
        string[] rows = await File.ReadAllLinesAsync(Path.Combine(directory, schedule["events"]!.GetValue<string>()));
        using JsonDocument first = JsonDocument.Parse(rows[0]);
        JsonElement row = first.RootElement;
        Require(rows.Length == 285 && row.GetProperty("event").GetString() == "sched:sched_switch" &&
                row.GetProperty("previousThreadId").GetUInt32() == 2384 &&
                row.GetProperty("emitterThreadId").GetUInt32() == 2002 &&
                row.GetProperty("nextThreadId").GetUInt32() == 17 &&
                row.GetProperty("cpu").GetUInt32() == 0 &&
                row.GetProperty("perfNanoseconds").GetUInt64() == 12782555136396,
            "Cooked scheduler payload, emitter attribution or clock differs.");
        await PerfToolkitComparison.CheckSwitchParityAsync(trace, directory, rows);
    }

    private static async Task CheckIncompleteAsync(PerfToolkitAnalyzer analyzer, string fixture, string directory)
    {
        byte[] bytes = await File.ReadAllBytesAsync(fixture);
        int dataOffset = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(40)));
        int dataEnd = dataOffset + checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(48)));
        int lastSample = -1;
        for (int offset = dataOffset; offset < dataEnd;)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)) == 9)
            {
                lastSample = offset;
            }

            offset += BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 6));
        }

        Require(lastSample >= 0, "No final sample to interrupt in the checked-in capture.");
        // Make the last record extend beyond the declared data section while preserving the descriptor sections.
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(lastSample + 6), ushort.MaxValue);
        string partial = Path.Combine(directory, "interrupted.perf.data");
        await File.WriteAllBytesAsync(partial, bytes);
        JsonObject observed = await AnalyzeAsync(analyzer, partial, directory, "interrupted");
        Require(observed["reachedEndOfFile"]?.GetValue<bool>() == false &&
                observed["cpuSamples"]?.GetValue<long>() == 51 &&
                observed["cpuSampleStatus"]?.GetValue<string>() == "partial",
            "A truncated record lost the accepted prefix or was reported complete.");

        // Restore the record size and label the final record with PERF_RECORD_LOST.
        byte[] loss = await File.ReadAllBytesAsync(fixture);
        BinaryPrimitives.WriteUInt32LittleEndian(loss.AsSpan(lastSample), 2);
        string lossy = Path.Combine(directory, "observed-loss.perf.data");
        await File.WriteAllBytesAsync(lossy, loss);
        observed = await AnalyzeAsync(analyzer, lossy, directory, "observed_loss");
        Require(observed["reachedEndOfFile"]?.GetValue<bool>() == true &&
                observed["observedLossRecords"]?.GetValue<long>() == 1 &&
                observed["cpuSamples"]?.GetValue<long>() == 51 &&
                observed["cpuSampleStatus"]?.GetValue<string>() == "partial",
            "An observed loss record did not qualify the CPU sample count.");
        Console.WriteLine("PASS PerfToolkitPreservesPartialSampleCounts");
    }

    private static async Task CheckCapabilityAndCleanupAsync(string trace, string directory)
    {
        string executable = Path.Combine(directory, "fake-worker");
        await File.WriteAllTextAsync(executable, "");
        FixtureWorker process = new();
        PerfToolkitAnalyzer analyzer = new(process, executable);
        try
        {
            _ = await analyzer.TryAnalyzeAsync(trace, directory, new string('0', 64), CancellationToken.None);
            throw new UnreachableException("Perf Toolkit accepted a bad input hash.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("SHA-256", StringComparison.Ordinal))
        {
            Require(process.Calls == 0, "An unverified input was sent to the worker.");
        }

        JsonObject legacy = await AnalyzeAsync(analyzer, trace, directory, "legacy");
        Require(legacy["workerCapability"]?.GetValue<string>() == PerfToolkitProtocol.Capability &&
                legacy["genericEventRows"]?.GetValue<int>() == 7 && !legacy.ContainsKey("cpuSamples") &&
                process.ResponsePath is { } success && !Directory.Exists(Path.GetDirectoryName(success)),
            "The compatible v1 response or staging cleanup was lost.");

        using CancellationTokenSource cancellation = new();
        process.Cancel = cancellation.Cancel;
        string digest = await ProfileArtifactHash.Sha256Async(trace, CancellationToken.None);
        try
        {
            _ = await analyzer.TryAnalyzeAsync(trace, directory, digest, cancellation.Token);
            throw new UnreachableException("Canceled Perf Toolkit work completed.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Require(process.ResponsePath is { } canceled && !Directory.Exists(Path.GetDirectoryName(canceled)),
                "Canceled Perf Toolkit staging was retained.");
        }

        Console.WriteLine("PASS PerfToolkitMaintainsLegacyCapabilityAndCleansCancellation");
    }

    private static async Task<JsonObject> AnalyzeAsync(PerfToolkitAnalyzer analyzer, string trace, string directory,
        string capture)
    {
        string digest = await ProfileArtifactHash.Sha256Async(trace, CancellationToken.None);
        return await analyzer.TryAnalyzeAsync(trace, directory, digest, capture, CancellationToken.None)
               ?? throw new UnreachableException("Perf Toolkit fixture analysis did not run.");
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new UnreachableException(message);
        }
    }

    private sealed class FixtureWorker : IProfileProcess
    {
        internal int Calls { get; private set; }
        internal string? ResponsePath { get; private set; }
        internal Action? Cancel { get; set; }

        public Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment, CancellationToken cancellationToken)
        {
            Calls++;
            if (arguments is ["--capabilities", PerfToolkitProtocol.AnalysisCapability])
            {
                return Task.FromResult(new CommandResult(2, "Unrecognized invocation", false));
            }

            if (arguments is ["--capabilities"])
            {
                return Task.FromResult(new CommandResult(0, PerfToolkitProtocol.Capability, false));
            }

            Require(arguments is [PerfToolkitProtocol.Command, _, _], "Unexpected compatible perf command.");
            ResponsePath = arguments[2];
            using BinaryWriter output = new(File.Create(ResponsePath));
            Cancel?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            PerfToolkitProtocol.Write(output, new(7, 1, 2));
            return Task.FromResult(new CommandResult(0, "", false));
        }
    }
}