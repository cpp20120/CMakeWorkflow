using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CMakeWorkflow.Profiling.Analysis;

internal sealed partial class PerfSchedulerReplay
{
    internal const string Suffix = ".perf-scheduler.json";
    private readonly LinuxSchedulerReconstruction reconstruction = new();
    private string? clock;

    [GeneratedRegex(
        @"(?:\[\s*(?<cpu>\d+)\]\s*)?\b(?<time>\d+\.\d{9}):\s*(?<event>sched:sched_(?:switch|wakeup_new|wakeup):|PERF_RECORD_(?:FORK|EXIT|COMM exec)\b)(?<body>.*)$")]
    private static partial Regex EventFields();

    [GeneratedRegex(@"^\s*\((?<pid>\d+):(?<tid>\d+)\):\(\d+:\d+\)")]
    private static partial Regex TaskFields();

    [GeneratedRegex(@":(?<pid>\d+)/(?<tid>\d+)\s*$")]
    private static partial Regex ExecFields();

    [GeneratedRegex(@"(?:^|\s)(prev_pid|next_pid|prev_state|pid|success)=(\S+)")]
    private static partial Regex SchedulerFields();

    // libtraceevent's optional sched plugin renders the same payload with
    // comm:TID [priority] and state instead of named tracepoint fields.
    [GeneratedRegex(
        @"^\s*(?:[^\r\n]*?:)?(?<previous>\d+)\s+\[-?\d+\]\s+(?<state>\S+)\s+==>\s+(?:[^\r\n]*?:)?(?<next>\d+)\s+\[-?\d+\]\s*$")]
    private static partial Regex CompactSwitch();

    [GeneratedRegex(@"^\s*(?:[^\r\n]*?:)?(?<tid>\d+)\s+\[-?\d+\](?:\s+success=(?<success>[01]))?(?:\s+CPU:\d+)?\s*$")]
    private static partial Regex CompactWakeup();

    [GeneratedRegex(@"(?:^|,\s*)clockid\s*=\s*(-?\d+)")]
    private static partial Regex ClockField();

    internal void Observe(string line)
    {
        if (line.StartsWith("# event :", StringComparison.Ordinal))
        {
            reconstruction.Providers(line.Contains("name = sched:sched_switch,", StringComparison.Ordinal),
                line.Contains("name = sched:sched_wakeup,", StringComparison.Ordinal) ||
                line.Contains("name = sched:sched_wakeup_new,", StringComparison.Ordinal));
            Match match = ClockField().Match(line);
            string current = match.Success ? match.Groups[1].Value : "perf-default";
            clock ??= current;
            if (clock != current)
            {
                reconstruction.MarkUnsafeClock();
            }
            else if (current is "1" or "4" or "7")
            {
                reconstruction.UseCommonClock();
            }
            else if (match.Success)
            {
                reconstruction.MarkUnsafeClock();
            }

            return;
        }

        if (line.Contains("PERF_RECORD_LOST", StringComparison.Ordinal))
        {
            reconstruction.ObserveLost();
            return;
        }

        if (!line.Contains("sched:sched_switch:", StringComparison.Ordinal) &&
            !line.Contains("sched:sched_wakeup:", StringComparison.Ordinal) &&
            !line.Contains("sched:sched_wakeup_new:", StringComparison.Ordinal) &&
            !line.Contains("PERF_RECORD_FORK", StringComparison.Ordinal) &&
            !line.Contains("PERF_RECORD_EXIT", StringComparison.Ordinal) &&
            !line.Contains("PERF_RECORD_COMM exec", StringComparison.Ordinal))
        {
            return;
        }

        Match record = EventFields().Match(line);
        if (!record.Success || !TryNanoseconds(record.Groups["time"].ValueSpan, out long time))
        {
            reconstruction.ObserveRejected();
            return;
        }

        string body = record.Groups["body"].Value;
        switch (record.Groups["event"].Value)
        {
            case "PERF_RECORD_FORK":
            case "PERF_RECORD_EXIT":
            case "PERF_RECORD_COMM exec":
                TaskEvent(record.Groups["event"].Value, body, time);
                break;
            case "sched:sched_switch:":
                SwitchEvent(record.Groups["cpu"].ValueSpan, body, time);
                break;
            case "sched:sched_wakeup:":
            case "sched:sched_wakeup_new:":
                if (TryWakeupFields(body, out int tid, out bool successful))
                {
                    reconstruction.Providers(@switch: false, wake: true);
                    if (successful)
                    {
                        reconstruction.Wake(tid, TryId(record.Groups["cpu"].ValueSpan, out int cpu) ? cpu : null, time);
                    }
                }
                else
                {
                    reconstruction.ObserveRejected();
                }

                break;
            default:
                break;
        }
    }

    private void TaskEvent(string kind, string body, long time)
    {
        bool exec = kind == "PERF_RECORD_COMM exec";
        Match match = (exec ? ExecFields() : TaskFields()).Match(body);
        if (!match.Success || !TryId(match.Groups["pid"].ValueSpan, out int pid) ||
            !TryId(match.Groups["tid"].ValueSpan, out int tid))
        {
            reconstruction.ObserveRejected();
            return;
        }

        if (kind == "PERF_RECORD_EXIT")
        {
            reconstruction.Exit(pid, tid, time);
        }
        else
        {
            reconstruction.Start(pid, tid, time, exec);
        }
    }

    private void SwitchEvent(ReadOnlySpan<char> cpuField, string body, long time)
    {
        if (!TryId(cpuField, out int cpu) ||
            !TrySwitchFields(body, out int previous, out int next, out string previousState))
        {
            reconstruction.ObserveRejected();
            return;
        }

        LinuxSchedulerReconstruction.SwitchOut disposition = previousState switch
        {
            "R" or "R+" => LinuxSchedulerReconstruction.SwitchOut.Runnable,
            "S" or "D" => LinuxSchedulerReconstruction.SwitchOut.Sleeping,
            _ => LinuxSchedulerReconstruction.SwitchOut.Unknown
        };
        reconstruction.Switch(cpu, previous, next, disposition, time);
    }

    internal static bool TrySwitchFields(string body, out int previous, out int next, out string previousState)
    {
        previousState = Field(body, "prev_state");
        next = 0;
        if (TryId(Field(body, "prev_pid"), out previous) && TryId(Field(body, "next_pid"), out next) &&
            previousState.Length > 0)
        {
            return previous != next;
        }

        Match compact = CompactSwitch().Match(body);
        previousState = compact.Groups["state"].Value;
        return compact.Success && TryId(compact.Groups["previous"].ValueSpan, out previous) &&
               TryId(compact.Groups["next"].ValueSpan, out next) && previous != next;
    }

    internal static bool TryWakeupFields(string body, out int tid, out bool successful)
    {
        string success = Field(body, "success");
        successful = success != "0";
        if (TryId(Field(body, "pid"), out tid))
        {
            return success is "" or "0" or "1";
        }

        Match compact = CompactWakeup().Match(body);
        successful = compact.Groups["success"].Value != "0";
        return compact.Success && TryId(compact.Groups["tid"].ValueSpan, out tid);
    }

    internal LinuxSchedulerReconstruction.Result Complete(bool externalLoss = false) =>
        reconstruction.Complete(externalLoss);

    internal static Task<JsonObject> PublishAsync(string directory, string captureId, string raw,
        string digest, LinuxSchedulerReconstruction.Result result, CancellationToken ct) =>
        PublishAsync(directory, captureId, raw, digest, result, ctf: false, ct);

    internal static Task<JsonObject> PublishCtfAsync(string directory, string captureId, string raw,
        string digest, LinuxSchedulerReconstruction.Result result, CancellationToken ct) =>
        PublishAsync(directory, captureId, raw, digest, result, ctf: true, ct);

    private static async Task<JsonObject> PublishAsync(string directory, string captureId, string raw,
        string digest, LinuxSchedulerReconstruction.Result result, bool ctf, CancellationToken ct)
    {
        JsonObject summary = new()
        {
            ["schemaVersion"] = 1,
            ["method"] = ctf ? LttngTraceAnalyzer.SchedulerMethod : "Linux perf paired scheduler events",
            ["rawTrace"] = Path.GetRelativePath(directory, raw),
            ["rawTraceSha256"] = digest,
            ["captureId"] = captureId,
            ["attribution"] = "observed task generations across the recording",
            ["timestampDomain"] = ctf ? "recorded CTF clock nanoseconds" : "recorded perf clock nanoseconds",
            ["status"] = !result.SwitchSource ? "unavailable"
                : result.Unsafe || result.Incomplete > 0 || result.Unattributed > 0 || !result.WakeSource ? "partial"
                : "complete",
            ["observedSwitchRecords"] = result.SwitchSource ? result.Switches : null,
            ["observedWakeupRecords"] = result.WakeSource ? result.Wakeups : null,
            ["observedLossRecords"] = result.LossRecords,
            ["rejectedRecords"] = result.RejectedRecords,
            ["unattributedEndpoints"] = result.Unattributed,
            ["incompleteIntervals"] = result.Incomplete,
            ["durationsWithheld"] = result.Unsafe,
            ["omittedIntervals"] = result.OmittedIntervals,
            ["omittedLifetimes"] = result.OmittedLifetimes,
            ["running"] = Metric(result, LinuxSchedulerReconstruction.Kind.Running),
            ["ready"] = Metric(result, LinuxSchedulerReconstruction.Kind.Ready),
            ["blocked"] = Metric(result, LinuxSchedulerReconstruction.Kind.Blocked),
            ["wakeupLatency"] = Metric(result, LinuxSchedulerReconstruction.Kind.WakeupLatency)
        };
        string file = Path.Combine(directory, "traces", "normalized",
            captureId + (ctf ? ".ctf-scheduler.json" : Suffix));
        JsonObject artifact = (JsonObject)summary.DeepClone();
        artifact["processes"] = new JsonArray([
            .. result.Processes.Select(group => (JsonNode)new JsonObject
            {
                ["processId"] = group.Pid, ["generation"] = group.Generation, ["startedNanoseconds"] = group.Start,
                ["leaderExitNanoseconds"] = group.LeaderExit, ["supersededNanoseconds"] = group.Superseded
            })
        ]);
        artifact["threads"] = new JsonArray([
            .. result.Tasks.Select(task => (JsonNode)new JsonObject
            {
                ["processId"] = task.Pid, ["threadId"] = task.Tid, ["generation"] = task.Generation,
                ["processGeneration"] = task.ProcessGeneration, ["startedNanoseconds"] = task.Start,
                ["exitNanoseconds"] = task.Exit, ["supersededNanoseconds"] = task.Superseded,
                ["execBoundary"] = task.ExecBoundary
            })
        ]);
        artifact["intervals"] = new JsonArray([
            .. result.Intervals.Select(interval => (JsonNode)new JsonObject
            {
                ["processId"] = interval.Pid, ["threadId"] = interval.Tid, ["generation"] = interval.Generation,
                ["kind"] = interval.Kind.ToString(), ["startNanoseconds"] = interval.Start,
                ["endNanoseconds"] = interval.End
            })
        ]);
        await ProfileArtifactWriter.WriteTextAsync(file, artifact.ToJsonString() + "\n", ct);
        summary["artifact"] = Path.GetRelativePath(directory, file);
        return summary;
    }

    private static JsonObject? Metric(LinuxSchedulerReconstruction.Result result,
        LinuxSchedulerReconstruction.Kind kind)
    {
        LinuxSchedulerReconstruction.Totals total = result.Totals[(int)kind];
        bool needsWake = kind is LinuxSchedulerReconstruction.Kind.Blocked
            or LinuxSchedulerReconstruction.Kind.WakeupLatency;
        bool available = !result.Unsafe && result.SwitchSource && (!needsWake || result.WakeSource)
                         && (total.Count > 0 || (result.Incomplete == 0 && result.Unattributed == 0));
        return available
            ? new JsonObject
            {
                ["matchedIntervals"] = total.Count,
                ["sumNanoseconds"] = total.Nanoseconds,
                ["maximumNanoseconds"] = total.Count > 0 ? total.Maximum : null
            }
            : null;
    }

    private static string Field(string body, string field)
    {
        foreach (Match match in SchedulerFields().Matches(body))
        {
            if (match.Groups[1].ValueSpan.SequenceEqual(field))
            {
                return match.Groups[2].Value;
            }
        }

        return "";
    }

    internal static bool TryNanoseconds(ReadOnlySpan<char> text, out long time)
    {
        time = 0;
        return text.Length > 10 && text[^10] == '.'
                                && long.TryParse(text[..^10], NumberStyles.None, CultureInfo.InvariantCulture,
                                    out long seconds)
                                && long.TryParse(text[^9..], NumberStyles.None, CultureInfo.InvariantCulture,
                                    out long fraction)
                                && ParseClock(seconds, fraction, out time);
    }

    private static bool ParseClock(long seconds, long fraction, out long time)
    {
        time = 0;
        if (seconds < 0 || seconds > (long.MaxValue - fraction) / 1_000_000_000)
        {
            return false;
        }

        time = (seconds * 1_000_000_000) + fraction;
        return true;
    }

    private static bool TryId(ReadOnlySpan<char> text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}