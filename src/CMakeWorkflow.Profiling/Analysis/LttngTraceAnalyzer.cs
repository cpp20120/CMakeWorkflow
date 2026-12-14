using System.Text.Json.Nodes;
using System.Globalization;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;
using static CMakeWorkflow.Profiling.Analysis.NormalizedTraceEvidence;

namespace CMakeWorkflow.Profiling.Analysis;

internal static class LttngTraceAnalyzer
{
    internal const string Method = "Microsoft LTTng CTF Trace Stats 1.3.1";
    internal const string SchedulerMethod = "Linux CTF paired scheduler events via Microsoft LTTng 1.3.1";

    internal static async Task<string> AnalyzeAsync(string trace, string directory, string captureId, string digest,
        NormalizedTraceEvidence evidence, int? targetPid, CancellationToken ct)
    {
        string reader = PerfToolkitAnalyzer.InstalledReader;
        if (!File.Exists(reader))
        {
            evidence.Add("events", Method, "whole capture", "CTF clock", "unavailable", []);
            return "unavailable";
        }

        ProfileProcess process = new();
        string worker = Path.GetDirectoryName(reader)!;
        CommandResult probe = await process.RunAsync(reader, ["--capabilities", LttngProtocol.Capability], worker,
            TimeSpan.FromSeconds(15), null, ct);
        if (probe.ExitCode != 0 || (probe.Stdout ?? probe.Output).Trim() != LttngProtocol.Capability || probe.TimedOut)
        {
            evidence.Add("events", Method, "whole capture", "CTF clock", "unavailable", []);
            return "unavailable";
        }

        DirectoryInfo staging = Directory.CreateTempSubdirectory("cmw-ctf-reader-");
        try
        {
            string response = Path.Combine(staging.FullName, "response.bin");
            CommandResult schedulerProbe = await process.RunAsync(reader,
                ["--capabilities", LttngSchedulingProtocol.Capability],
                worker, TimeSpan.FromSeconds(15), null, ct);
            bool scheduler = schedulerProbe.ExitCode == 0 && !schedulerProbe.TimedOut
                                                          && (schedulerProbe.Stdout ?? schedulerProbe.Output).Trim() ==
                                                          LttngSchedulingProtocol.Capability;
            string schedulingResponse = Path.Combine(staging.FullName, "scheduler.bin");
            string[] arguments = scheduler
                ?
                [
                    LttngSchedulingProtocol.Command, trace, response, schedulingResponse,
                    (targetPid ?? 0).ToString(CultureInfo.InvariantCulture)
                ]
                : [LttngProtocol.Command, trace, response];
            CommandResult result = await process.RunAsync(reader, arguments, worker,
                TimeSpan.FromMinutes(15), null, ct);
            ProfileEnvironment.RequireSuccess(result, "LTTng CTF decode");
            if (await ImportedTraceInput.HashAsync("lttng", trace, ct) != digest)
            {
                throw new InvalidDataException("CTF input changed during analysis.");
            }

            using BinaryReader binary = new(File.OpenRead(response));
            LttngProtocol.Result data = LttngProtocol.Read(binary);
            string status = data.DiscardObserved ? "partial" : "observed";
            string artifact = await WriteEventsAsync(data, directory, captureId, digest, ct);
            evidence.Add("events", Method, "decoded CTF events across the capture", "CTF clock", status,
                [
                    Measure("decodedEvents", "events", data.Events, status),
                    Measure("decodedEventTypes", "types", data.EventTypes, status),
                    Measure("lostEvents", "events", null)
                ], Path.GetRelativePath(directory, artifact),
                await ProfileArtifactHash.Sha256Async(artifact, ct));
            string outcome = scheduler
                ? await AddSchedulingAsync(trace, directory, captureId, digest, evidence, targetPid, schedulingResponse,
                    status, ct)
                : status;
            evidence.Add("cpu-samples", Method, "CTF CPU sampling not decoded by this worker", "CTF clock",
                "unavailable", []);
            evidence.Add("stack-mappings", Method, "CTF module and symbol evidence not decoded by this worker",
                "CTF clock", "unavailable", []);
            return outcome;
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    private static async Task<string> AddSchedulingAsync(string trace, string directory, string captureId,
        string digest,
        NormalizedTraceEvidence evidence, int? targetPid, string response, string eventStatus, CancellationToken ct)
    {
        using BinaryReader binary = new(File.OpenRead(response));
        LinuxSchedulerReconstruction.Result data = LttngSchedulingProtocol.Read(binary);
        JsonObject summary = await PerfSchedulerReplay.PublishCtfAsync(directory, captureId, trace, digest, data, ct);
        string status = summary["status"]!.GetValue<string>();
        const string clock = "recorded CTF clock";
        const string scope = "observed task generations across the recording";
        evidence.Add("scheduling", SchedulerMethod, scope, clock, status,
            [
                Measure("schedulerSwitchRecords", "records", data.SwitchSource ? data.Switches : null, status),
                Measure("schedulerWakeupRecords", "records", data.WakeSource ? data.Wakeups : null, status),
                Measure("scheduledRunningTime", "ns", Duration("running"), status),
                Measure("readyStateTime", "ns", Duration("ready"), status),
                Measure("blockedStateTime", "ns", Duration("blocked"), status),
                Measure("wakeupLatency", "ns", Duration("wakeupLatency"), status)
            ],
            summary["artifact"]!.GetValue<string>(), await ProfileArtifactHash.Sha256Async(
                Path.Combine(directory, summary["artifact"]!.GetValue<string>()), ct));
        if (targetPid is int pid)
        {
            string targetScope =
                FormattableString.Invariant($"recorded PID {pid}; uniquely matched CTF process generation");
            string quality = data.TargetGenerations == 1 && data.SwitchSource ? status : "unavailable";
            evidence.Add("target-scheduling", SchedulerMethod, targetScope, clock, quality,
            [
                Measure("targetProcessGenerations", "processes", data.TargetGenerations, eventStatus),
                Measure("targetScheduledRunningTime", "ns", Target(0), quality),
                Measure("targetReadyStateTime", "ns", Target(1), quality),
                Measure("targetBlockedStateTime", "ns", Target(2), quality),
                Measure("targetWakeupLatency", "ns", Target(3), quality)
            ]);
        }

        return status == "partial" ? status : eventStatus;

        long? Duration(string kind) => summary[kind]?["sumNanoseconds"]?.GetValue<long>();
        long? Target(int kind) => data.TargetTotals[kind].Count > 0 ? data.TargetTotals[kind].Nanoseconds : null;
    }

    private static async Task<string> WriteEventsAsync(LttngProtocol.Result data, string directory, string captureId,
        string digest, CancellationToken ct)
    {
        JsonArray rows = [];
        foreach (LttngProtocol.EventType row in data.Rows)
        {
            rows.Add((JsonNode)new JsonObject
            {
                ["eventType"] = row.Name,
                ["observedEvents"] = row.Count,
                ["payloadBytes"] = row.PayloadBytes
            });
        }

        JsonObject detail = new()
        {
            ["schemaVersion"] = 1,
            ["backend"] = "lttng",
            ["captureId"] = captureId,
            ["rawTraceSha256"] = digest,
            ["discardCounterPositive"] = data.DiscardObserved ? true : null,
            ["firstNanoseconds"] = data.FirstNanoseconds,
            ["lastNanoseconds"] = data.LastNanoseconds,
            ["omittedEventTypes"] = data.EventTypes - data.Rows.Length,
            ["eventTypes"] = rows
        };
        string file = Path.Combine(directory, "traces", "normalized", captureId + ".ctf-events.json");
        await ProfileArtifactWriter.WriteTextAsync(file, detail.ToJsonString() + "\n", ct);
        return file;
    }
}