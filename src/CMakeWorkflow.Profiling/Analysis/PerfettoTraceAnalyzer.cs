using System.Globalization;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Profiling.Capture;
using static CMakeWorkflow.Profiling.Analysis.NormalizedTraceEvidence;

namespace CMakeWorkflow.Profiling.Analysis;

internal static class PerfettoTraceAnalyzer
{
    internal const string Method = "Perfetto Trace Processor v51.2";

    private const string Header = """
                                  "loss","errors","processes","threads","slices","samples","callchains","mappings","buildids","switches","closed","running_ns","state_rows","ready","ready_ns","sleeping","sleep_ns","sample_skips","wakeups","matched_wakeups","wakeup_ns","wakeup_max","frames","named_frames","symbol_sets","target_matches","target_upid","target_threads","target_samples","target_callchains","target_runs","target_closed","target_run_ns","target_wakeups","target_matches_wake","target_wake_ns","target_wake_max","open_waits","target_ready","target_ready_ns","target_sleeping","target_sleep_ns","target_open_ready","target_open_sleep","open_ready","open_sleep","target_state_rows","symbol_rows","resolved_frames","detail"
                                  """;

    private const string Query = """
                                 WITH target AS (
                                   SELECT upid,pid,start_ts,end_ts,machine_id,name FROM process WHERE pid = TARGET_PID AND pid > 0
                                 ), membership AS (
                                   SELECT utid FROM thread WHERE upid = (SELECT min(upid) FROM target HAVING count(*) = 1) AND tid > 0
                                 ), cpu AS (
                                   SELECT s.utid,s.ts,s.dur FROM sched s JOIN thread t USING (utid) WHERE t.tid > 0
                                 ), state AS (
                                   SELECT s.utid,s.ts,s.dur,s.state,s.waker_utid FROM thread_state s JOIN thread t USING (utid) WHERE t.tid > 0
                                 ), wake AS (
                                   SELECT r.utid,r.dur,
                                          r.dur >= 0 AND EXISTS (SELECT 1 FROM sched s WHERE s.utid=r.utid AND s.ts=r.ts+r.dur) AS matched
                                   FROM state r WHERE r.state='R' AND r.waker_utid IS NOT NULL
                                 )
                                 SELECT
                                   (SELECT count(*) FROM stats WHERE severity = 'data_loss' AND value > 0) AS loss,
                                   (SELECT count(*) FROM stats WHERE severity = 'error' AND value > 0 AND name <> 'perf_samples_skipped') AS errors,
                                   (SELECT count(*) FROM process WHERE pid > 0) AS processes,
                                   (SELECT count(*) FROM thread WHERE tid > 0) AS threads,
                                   (SELECT count(*) FROM slice) AS slices,
                                   (SELECT count(*) FROM perf_sample) AS samples,
                                   (SELECT count(*) FROM perf_sample WHERE callsite_id IS NOT NULL) AS callchains,
                                   (SELECT count(*) FROM stack_profile_mapping) AS mappings,
                                   (SELECT count(*) FROM stack_profile_mapping WHERE length(build_id) > 0) AS buildids,
                                   (SELECT count(*) FROM cpu) AS switches,
                                   (SELECT count(*) FROM cpu WHERE dur >= 0) AS closed,
                                   (SELECT coalesce(sum(dur),0) FROM cpu WHERE dur >= 0) AS running_ns,
                                   (SELECT count(*) FROM state) AS state_rows,
                                   (SELECT count(*) FROM state WHERE state IN ('R','R+') AND dur >= 0) AS ready,
                                   (SELECT coalesce(sum(dur),0) FROM state WHERE state IN ('R','R+') AND dur >= 0) AS ready_ns,
                                   (SELECT count(*) FROM state WHERE state IN ('S','D') AND dur >= 0) AS sleeping,
                                   (SELECT coalesce(sum(dur),0) FROM state WHERE state IN ('S','D') AND dur >= 0) AS sleep_ns,
                                   (SELECT coalesce(sum(value),0) FROM stats WHERE name = 'perf_samples_skipped' AND value > 0) AS sample_skips,
                                   (SELECT count(*) FROM wake) AS wakeups,
                                   (SELECT count(*) FROM wake WHERE matched) AS matched_wakeups,
                                   (SELECT coalesce(sum(dur),0) FROM wake WHERE matched) AS wakeup_ns,
                                   (SELECT coalesce(max(dur),0) FROM wake WHERE matched) AS wakeup_max,
                                   (SELECT count(*) FROM stack_profile_frame) AS frames,
                                   (SELECT count(*) FROM stack_profile_frame WHERE length(name)>0 AND name NOT GLOB '0x[0-9a-fA-F]*') AS named_frames,
                                   (SELECT count(*) FROM stack_profile_frame WHERE symbol_set_id IS NOT NULL) AS symbol_sets,
                                   (SELECT count(*) FROM target) AS target_matches,
                                   (SELECT coalesce(min(upid),0) FROM target) AS target_upid,
                                   (SELECT count(*) FROM membership) AS target_threads,
                                   (SELECT count(*) FROM perf_sample WHERE utid IN membership) AS target_samples,
                                   (SELECT count(*) FROM perf_sample WHERE utid IN membership AND callsite_id IS NOT NULL) AS target_callchains,
                                   (SELECT count(*) FROM cpu WHERE utid IN membership) AS target_runs,
                                   (SELECT count(*) FROM cpu WHERE utid IN membership AND dur >= 0) AS target_closed,
                                   (SELECT coalesce(sum(dur),0) FROM cpu WHERE utid IN membership AND dur >= 0) AS target_run_ns,
                                   (SELECT count(*) FROM wake WHERE utid IN membership) AS target_wakeups,
                                   (SELECT count(*) FROM wake WHERE utid IN membership AND matched) AS target_matches_wake,
                                   (SELECT coalesce(sum(dur),0) FROM wake WHERE utid IN membership AND matched) AS target_wake_ns,
                                   (SELECT coalesce(max(dur),0) FROM wake WHERE utid IN membership AND matched) AS target_wake_max,
                                   (SELECT count(*) FROM state WHERE state IN ('R','R+','S','D') AND dur < 0) AS open_waits,
                                   (SELECT count(*) FROM state WHERE utid IN membership AND state IN ('R','R+') AND dur >= 0) AS target_ready,
                                   (SELECT coalesce(sum(dur),0) FROM state WHERE utid IN membership AND state IN ('R','R+') AND dur >= 0) AS target_ready_ns,
                                   (SELECT count(*) FROM state WHERE utid IN membership AND state IN ('S','D') AND dur >= 0) AS target_sleeping,
                                   (SELECT coalesce(sum(dur),0) FROM state WHERE utid IN membership AND state IN ('S','D') AND dur >= 0) AS target_sleep_ns,
                                   (SELECT count(*) FROM state WHERE utid IN membership AND state IN ('R','R+') AND dur < 0) AS target_open_ready,
                                   (SELECT count(*) FROM state WHERE utid IN membership AND state IN ('S','D') AND dur < 0) AS target_open_sleep,
                                   (SELECT count(*) FROM state WHERE state IN ('R','R+') AND dur < 0) AS open_ready,
                                   (SELECT count(*) FROM state WHERE state IN ('S','D') AND dur < 0) AS open_sleep,
                                   (SELECT count(*) FROM state WHERE utid IN membership) AS target_state_rows,
                                   (SELECT count(*) FROM stack_profile_symbol) AS symbol_rows,
                                   (SELECT count(*) FROM stack_profile_frame f WHERE EXISTS (SELECT 1 FROM stack_profile_symbol s
                                     WHERE s.symbol_set_id=f.symbol_set_id AND length(s.name)>0)) AS resolved_frames,
                                   hex(json_object(
                                     'targetProcesses', (SELECT json_group_array(json_object(
                                       'pid',pid,'upid',upid,'startNanoseconds',start_ts,'endNanoseconds',end_ts,'machineId',machine_id,'name',substr(name,1,512)))
                                       FROM (SELECT * FROM target ORDER BY upid LIMIT 128)),
                                     'targetThreads', (SELECT json_group_array(json_object(
                                       'tid',tid,'utid',utid,'upid',upid,'startNanoseconds',start_ts,'endNanoseconds',end_ts,'name',substr(name,1,512)))
                                       FROM (SELECT * FROM thread WHERE utid IN membership ORDER BY utid LIMIT 128)),
                                     'mappings', (SELECT json_group_array(json_object(
                                       'id',id,'path',substr(name,1,512),'buildId',nullif(substr(build_id,1,160),''),
                                       'start',printf('%016x',start),'end',printf('%016x',end),'fileOffset',printf('%016x',exact_offset)))
                                       FROM (SELECT * FROM stack_profile_mapping ORDER BY id LIMIT 256)),
                                     'frames', (SELECT json_group_array(json_object(
                                       'id',f.id,'mappingId',f.mapping,'relativeAddress',printf('%016x',f.rel_pc),'recordedName',nullif(substr(f.name,1,512),''),
                                       'symbolSetId',f.symbol_set_id,'deobfuscatedName',substr(f.deobfuscated_name,1,512)))
                                       FROM (SELECT * FROM stack_profile_frame WHERE mapping IN
                                             (SELECT id FROM stack_profile_mapping ORDER BY id LIMIT 256) ORDER BY id LIMIT 256) f),
                                     'symbols', (SELECT json_group_array(json_object(
                                       'id',id,'symbolSetId',symbol_set_id,'name',substr(name,1,512),
                                       'sourceFile',substr(source_file,1,512),'lineNumber',line_number))
                                       FROM (SELECT * FROM stack_profile_symbol WHERE symbol_set_id IN
                                         (SELECT symbol_set_id FROM (SELECT * FROM stack_profile_frame WHERE mapping IN
                                           (SELECT id FROM stack_profile_mapping ORDER BY id LIMIT 256) ORDER BY id LIMIT 256))
                                         ORDER BY id LIMIT 256))
                                   )) AS detail;
                                 """;

    internal static async Task<string> AnalyzeAsync(string trace, string directory, string captureId, string digest,
        NormalizedTraceEvidence evidence, int? targetPid, CancellationToken ct)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "perfetto",
            OperatingSystem.IsWindows() ? "trace_processor_shell.exe" : "trace_processor_shell");
        if (!File.Exists(executable))
        {
            evidence.Add("trace", Method, "whole capture", "Perfetto trace clock", "unavailable", []);
            return "unavailable";
        }

        ProfileProcess process = new();
        string working = Path.GetDirectoryName(executable)!;
        CommandResult version = await process.RunAsync(executable, ["--version"], working,
            TimeSpan.FromSeconds(15), null, ct);
        ProfileEnvironment.RequireSuccess(version, "Perfetto Trace Processor version");
        if (!(version.Stdout ?? version.Output).StartsWith("Perfetto v51.2-", StringComparison.Ordinal))
        {
            evidence.Add("trace", Method, "whole capture", "Perfetto trace clock", "unavailable", []);
            return "unavailable";
        }

        string sql = Query.Replace("TARGET_PID", (targetPid ?? 0).ToString(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
        CommandResult query = await process.RunAsync(executable, ["-Q", sql, trace], working,
            TimeSpan.FromMinutes(10), null, ct);
        ProfileEnvironment.RequireSuccess(query, "PerfettoSQL analysis");
        if (await TraceInputFiles.HashAsync(trace, guard: null, ct) != digest)
        {
            throw new InvalidDataException("Perfetto input changed during analysis.");
        }

        (long[] rows, JsonObject detail) = Parse(query.Stdout ?? query.Output);
        detail["schemaVersion"] = 1;
        detail["captureId"] = captureId;
        detail["rawTraceSha256"] = digest;
        detail["targetProcessId"] = targetPid;
        detail["omittedMappings"] = rows[7] - detail["mappings"]!.AsArray().Count;
        detail["omittedFrames"] = rows[22] - detail["frames"]!.AsArray().Count;
        detail["omittedSymbols"] = rows[47] - detail["symbols"]!.AsArray().Count;
        detail["omittedTargetProcesses"] = rows[25] - detail["targetProcesses"]!.AsArray().Count;
        detail["omittedTargetThreads"] = rows[27] - detail["targetThreads"]!.AsArray().Count;
        string path = Path.Combine(directory, "traces", "normalized", captureId + ".perfetto-evidence.json");
        await ProfileArtifactWriter.WriteTextAsync(path, detail.ToJsonString() + "\n", ct);
        return Project(rows, evidence, targetPid, Path.GetRelativePath(directory, path),
            await ProfileArtifactHash.Sha256Async(path, ct));
    }

    private static (long[] Rows, JsonObject Detail) Parse(string output)
    {
        string[] lines = output.Trim().Split('\n', StringSplitOptions.TrimEntries);
        if (lines is not [Header, string row])
        {
            throw new InvalidDataException("Unexpected PerfettoSQL response header or row count.");
        }

        string[] cells = row.Split(',');
        long[] values = new long[49];
        if (cells.Length != values.Length + 1)
        {
            throw new InvalidDataException("Unexpected PerfettoSQL column count.");
        }

        for (int i = 0; i < values.Length; i++)
        {
            if (!long.TryParse(cells[i], NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
            {
                throw new InvalidDataException("Invalid PerfettoSQL analytical value.");
            }
        }

        ReadOnlySpan<char> encoded = cells[^1].AsSpan().Trim('"');
        return encoded.Length <= 4 * 1024 * 1024 && JsonNode.Parse(Convert.FromHexString(encoded)) is JsonObject detail
            ? (values, detail)
            : throw new InvalidDataException("Invalid PerfettoSQL detail.");
    }

    private static string Project(long[] rows, NormalizedTraceEvidence evidence, int? targetPid, string artifact,
        string digest)
    {
        bool loss = rows[0] > 0 || rows[1] > 0;
        string status = loss ? "partial" : "observed";
        string sampleStatus = loss || rows[17] > 0 ? "partial" : "observed";
        const string clock = "Perfetto trace clock";
        evidence.Add("trace", Method, "parsed trace tables", clock, status,
        [
            Measure("positiveDataLossIndicators", "indicators", rows[0], status),
            Measure("positiveErrorIndicators", "indicators", rows[1], status),
            Measure("observedProcesses", "processes", Positive(rows[2]), status),
            Measure("observedThreads", "threads", Positive(rows[3]), status),
            Measure("instrumentedSlices", "slices", Positive(rows[4]), status)
        ]);
        evidence.Add("cpu-samples", Method, "perf_sample rows across the trace", clock,
            rows[5] == 0 && rows[17] == 0 ? "unavailable" : sampleStatus,
            [
                Measure("cpuSamples", "samples", Positive(rows[5]), sampleStatus),
                Measure("samplesWithCallsite", "samples", rows[5] > 0 ? rows[6] : null, sampleStatus),
                Measure("skippedSamples", "samples", rows[5] > 0 ? rows[17] : Positive(rows[17]), sampleStatus)
            ]);
        evidence.Add("stack-mappings", Method, "stack profile mapping table", clock,
            rows[7] == 0 ? "unavailable" : status,
            [
                Measure("stackMappings", "mappings", Positive(rows[7]), status),
                Measure("mappingsWithBuildId", "mappings", rows[7] > 0 ? rows[8] : null, status),
                Measure("stackFrames", "frames", Positive(rows[22]), status),
                Measure("framesWithRecordedNames", "frames", rows[22] > 0 ? rows[23] : null, status),
                Measure("framesWithSymbolSets", "frames", rows[22] > 0 ? rows[24] : null, status),
                Measure("traceSymbolRows", "symbols", rows[22] > 0 ? rows[47] : null, status),
                Measure("framesWithTraceSymbols", "frames", rows[22] > 0 ? rows[48] : null, status)
            ], artifact, digest);
        string scheduling = rows[9] == 0 && rows[12] == 0 ? "unavailable"
            : loss || rows[9] != rows[10] || rows[37] > 0 || rows[18] != rows[19] ? "partial" : status;
        evidence.Add("scheduling", Method, "non-idle sched and thread_state rows across the trace", clock, scheduling,
        [
            Measure("schedulerSlices", "slices", Positive(rows[9]), scheduling),
            Measure("closedSchedulerSlices", "slices", rows[9] > 0 ? rows[10] : null, scheduling),
            Measure("scheduledRunningTime", "ns", !loss && rows[10] > 0 ? rows[11] : null, scheduling),
            Measure("readyStateTime", "ns", !loss && rows[13] > 0 ? rows[14] : null,
                StateStatus(rows[13], rows[44], loss)),
            Measure("sleepStateTime", "ns", !loss && rows[15] > 0 ? rows[16] : null,
                StateStatus(rows[15], rows[45], loss)),
            Measure("wakeupLatency", "ns", !loss && rows[19] > 0 ? rows[20] : null,
                WakeStatus(rows[18], rows[19], loss)),
            Measure("matchedWakeups", "events", rows[18] > 0 ? rows[19] : null, WakeStatus(rows[18], rows[19], loss)),
            Measure("maximumWakeupLatency", "ns", !loss && rows[19] > 0 ? rows[21] : null,
                WakeStatus(rows[18], rows[19], loss))
        ]);
        if (targetPid is int pid)
        {
            AddTarget(rows, evidence, pid, loss, sampleStatus, clock);
        }

        return loss || rows[17] > 0 || scheduling == "partial" ? "partial" : "observed";
    }

    private static void AddTarget(long[] rows, NormalizedTraceEvidence evidence, int pid, bool loss,
        string sampleStatus,
        string clock)
    {
        string scope = FormattableString.Invariant($"recorded PID {pid}; uniquely matched Perfetto process lifetime");
        string identity = rows[25] == 1 ? loss ? "partial" : "observed" : "unavailable";
        evidence.Add("target-identity", Method, scope, clock, identity,
        [
            Measure("targetProcessGenerations", "processes", rows[25], loss ? "partial" : "observed"),
            Measure("targetUniqueProcessId", "upid", rows[25] == 1 ? rows[26] : null, identity),
            Measure("targetThreads", "threads", rows[25] == 1 ? rows[27] : null, identity)
        ]);
        if (rows[25] != 1)
        {
            evidence.Add("target-cpu-samples", Method, scope, clock, "unavailable", []);
            evidence.Add("target-scheduling", Method, scope, clock, "unavailable", []);
            return;
        }

        evidence.Add("target-cpu-samples", Method, scope, clock, rows[5] > 0 ? sampleStatus : "unavailable",
        [
            Measure("targetCpuSamples", "samples", rows[5] > 0 ? rows[28] : null, sampleStatus),
            Measure("targetSamplesWithCallsite", "samples", rows[5] > 0 ? rows[29] : null, sampleStatus)
        ]);
        string schedule = rows[30] == 0 && rows[46] == 0
            ? "unavailable"
            : loss || rows[30] != rows[31] || rows[42] > 0 || rows[43] > 0 || rows[33] != rows[34]
                ? "partial"
                : "observed";
        string wake = WakeStatus(rows[33], rows[34], loss);
        evidence.Add("target-scheduling", Method, scope, clock, schedule,
        [
            Measure("targetSchedulerSlices", "slices", rows[9] > 0 ? rows[30] : null, loss ? "partial" : "observed"),
            Measure("targetScheduledRunningTime", "ns", !loss && rows[31] > 0 ? rows[32] : null, schedule),
            Measure("targetReadyStateTime", "ns", !loss && rows[38] > 0 ? rows[39] : null,
                StateStatus(rows[38], rows[42], loss)),
            Measure("targetSleepStateTime", "ns", !loss && rows[40] > 0 ? rows[41] : null,
                StateStatus(rows[40], rows[43], loss)),
            Measure("targetMatchedWakeups", "events", rows[33] > 0 ? rows[34] : null, wake),
            Measure("targetWakeupLatency", "ns", !loss && rows[34] > 0 ? rows[35] : null, wake),
            Measure("targetMaximumWakeupLatency", "ns", !loss && rows[34] > 0 ? rows[36] : null, wake)
        ]);
    }

    private static string StateStatus(long closed, long open, bool loss) =>
        closed == 0 && open == 0 ? "unavailable" : loss || open > 0 ? "partial" : "observed";

    private static string WakeStatus(long events, long matched, bool loss) =>
        events == 0 ? "unavailable" : loss || events != matched ? "partial" : "observed";

    private static long? Positive(long value) => value > 0 ? value : null;
}