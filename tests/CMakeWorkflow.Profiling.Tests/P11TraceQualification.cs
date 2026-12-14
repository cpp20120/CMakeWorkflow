using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Tests;

internal static class P11TraceQualification
{
    private static readonly string[] Backends = ["lttng", "perfetto"];

    private static readonly (string Domain, string Metric)[] ReferenceMetrics =
    [
        ("target-identity", "targetProcessGenerations"), ("target-identity", "targetThreads"),
        ("target-scheduling", "targetScheduledRunningTime"), ("target-scheduling", "targetReadyStateTime"),
        ("target-scheduling", "targetSleepStateTime"), ("target-scheduling", "targetMatchedWakeups"),
        ("target-scheduling", "targetWakeupLatency"), ("target-scheduling", "targetMaximumWakeupLatency")
    ];

    internal const string ReferenceQuery = """
                                           WITH members AS (SELECT t.utid FROM thread t JOIN process p USING (upid)
                                             WHERE p.pid=$pid AND t.tid>0),
                                           runs AS (SELECT s.* FROM sched s JOIN members m USING (utid) WHERE s.dur>=0),
                                           waits AS (SELECT s.* FROM thread_state s JOIN members m USING (utid) WHERE s.dur>=0),
                                           wakes AS (SELECT w.dur FROM waits w WHERE w.state='R' AND w.waker_utid IS NOT NULL
                                             AND EXISTS (SELECT 1 FROM sched r WHERE r.utid=w.utid AND r.ts=w.ts+w.dur))
                                           SELECT (SELECT count(*) FROM process WHERE pid=$pid) AS generations,
                                             (SELECT count(*) FROM members) AS threads,
                                             (SELECT sum(dur) FROM runs) AS running,
                                             (SELECT sum(dur) FROM waits WHERE state IN ('R','R+')) AS ready,
                                             (SELECT sum(dur) FROM waits WHERE state IN ('S','D')) AS sleeping,
                                             (SELECT count(*) FROM wakes) AS matched,
                                             (SELECT sum(dur) FROM wakes) AS wakeup,
                                             (SELECT max(dur) FROM wakes) AS maximum;
                                           """;

    internal static string ReferenceSql(int pid)
    {
        Require(pid > 0, "Invalid recorded workload PID");
        return ReferenceQuery.Replace("$pid", pid.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }

    internal static JsonElement Parse(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> LoadAsync(string path, CancellationToken ct) =>
        Parse(await File.ReadAllTextAsync(path, ct));

    internal static string Text(JsonElement row, string name) =>
        row.GetProperty(name).GetString() ?? throw new InvalidDataException("Missing " + name);

    internal static JsonElement Domain(JsonElement trace, string name) => trace.GetProperty("analyses").EnumerateArray()
        .Single(row => Text(row, "domain") == name);

    internal static JsonElement Metric(JsonElement domain, string name) => domain.GetProperty("measurements")
        .EnumerateArray().Single(row => Text(row, "name") == name);

    private static long Value(JsonElement trace, string domain, string name) =>
        Metric(Domain(trace, domain), name).GetProperty("value").GetInt64();

    internal static async Task<string> DigestAsync(string path, CancellationToken ct)
    {
        Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0, "Linked trace: " + path);
        if (File.Exists(path))
        {
            await using FileStream stream = File.OpenRead(path);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        }

        Require(Directory.Exists(path), "Missing trace: " + path);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        List<string> files = [];
        Stack<string> pending = new();
        pending.Push(path);
        while (pending.TryPop(out string? directory))
        {
            foreach (string child in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                FileAttributes attributes = File.GetAttributes(child);
                Require((attributes & FileAttributes.ReparsePoint) == 0, "Linked trace member: " + child);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(child);
                }
                else
                {
                    files.Add(child);
                }
            }
        }

        foreach (string file in files.OrderBy(file => Path.GetRelativePath(path, file).Replace('\\', '/'),
                     StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(path, file).Replace('\\', '/');
            await using FileStream stream = File.OpenRead(file);
            string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\0" + digest + "\n"));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string Contained(string root, string relative)
    {
        string path = Path.GetFullPath(Path.Combine(root, relative));
        string local = Path.GetRelativePath(root, path);
        Require(
            !Path.IsPathRooted(local) && local != "." && local != ".." &&
            !local.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal),
            "Artifact escaped run directory");
        string current = root;
        foreach (string part in local.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            Require((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0, "Linked path: " + current);
        }

        return path;
    }

    internal static async Task<string> CheckProvenanceAsync(string directory, JsonElement trace, JsonElement capture,
        CancellationToken ct)
    {
        Require(
            Text(trace, "captureId") == Text(capture, "captureId") &&
            Text(trace, "backend") == Text(capture, "backend"), "Analysis identity does not match capture");
        string raw = Contained(directory, Text(trace, "rawTrace"));
        Require(
            raw.Equals(Contained(directory, Text(capture, "rawTrace")),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            "Analysis raw trace path differs from capture");
        string digest = Text(trace, "rawTraceSha256");
        Require(await DigestAsync(raw, ct) == digest && digest == Text(capture, "rawTraceSha256"),
            "Raw trace digest mismatch");
        foreach (JsonElement domain in trace.GetProperty("analyses").EnumerateArray())
        {
            if (!domain.TryGetProperty("artifact", out JsonElement link) || link.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            string artifact = Contained(directory, link.GetString()!);
            Require(File.Exists(artifact) && await DigestAsync(artifact, ct) == Text(domain, "artifactSha256"),
                "Artifact digest mismatch");
            JsonElement payload = await LoadAsync(artifact, ct);
            Require(Text(payload, "rawTraceSha256") == digest && Text(payload, "captureId") == Text(trace, "captureId"),
                "Artifact provenance mismatch");
        }

        return raw;
    }

    // Babeltrace's compact details sink emits a single record per message,
    // including explicit discarded events/packets. No CTF decoder is shared.
    internal static void ObserveCtfLine(string line, Dictionary<string, long> counts)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        int end = line.IndexOf('}', StringComparison.Ordinal);
        Require(line.StartsWith('{') && end >= 0, "Unrecognized Babeltrace compact message: " + line);
        ReadOnlySpan<char> message = line.AsSpan(end + 1).Trim();
        Require(!message.StartsWith("Discarded ", StringComparison.Ordinal),
            "Babeltrace reports discarded events or packets");
        if (message.StartsWith("Event `", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> name = message[7..];
            int close = name.IndexOf('`');
            Require(close > 0, "Missing Babeltrace event name");
            string key = name[..close].ToString();
            counts[key] = checked(counts.GetValueOrDefault(key) + 1);
        }
        else
        {
            Require(message.StartsWith("Stream beginning", StringComparison.Ordinal) ||
                    message.StartsWith("Stream end", StringComparison.Ordinal) ||
                    message.StartsWith("Packet beginning", StringComparison.Ordinal) ||
                    message.StartsWith("Packet end", StringComparison.Ordinal),
                "Unknown Babeltrace message: " + message.ToString());
        }
    }

    private static async Task<JsonObject> CtfReferenceAsync(string raw, JsonElement trace, CancellationToken ct)
    {
        ProcessStartInfo start = new("babeltrace2")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--component=sink.text.details");
        start.ArgumentList.Add("--params=compact=yes,with-metadata=no,with-time=no,color=never");
        start.ArgumentList.Add(raw);
        start.Environment["BABELTRACE_TERM_COLOR"] = "NEVER";
        using Process child = Process.Start(start) ??
                              throw new InvalidOperationException("Could not start Babeltrace 2.");
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        Task<string> stderr = child.StandardError.ReadToEndAsync(CancellationToken.None);
        Dictionary<string, long> counts = new(StringComparer.Ordinal);
        try
        {
            while (await child.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
            {
                ObserveCtfLine(line, counts);
            }

            await child.WaitForExitAsync(deadline.Token);
            string diagnostic = await stderr;
            Require(child.ExitCode == 0 && string.IsNullOrWhiteSpace(diagnostic),
                "Babeltrace failed or reported diagnostics: " + diagnostic);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }

            _ = await stderr;
        }

        long events = counts.Values.Sum();
        long switches = counts.GetValueOrDefault("sched_switch");
        Require(events > 0 && events == Value(trace, "events", "decodedEvents"),
            "Babeltrace event count differs from the CTF worker");
        Require(counts.Count == Value(trace, "events", "decodedEventTypes"),
            "Babeltrace event names differ from the CTF worker");
        Require(switches > 0 && switches == Value(trace, "scheduling", "schedulerSwitchRecords"),
            "Babeltrace scheduler switch count differs from the CTF worker");
        return new()
        { ["decodedEvents"] = events, ["eventTypes"] = counts.Count, ["schedulerSwitchRecords"] = switches };
    }

    internal static JsonObject CheckReference(JsonElement trace, long[] values)
    {
        Require(values.Length == ReferenceMetrics.Length, "Expected eight Perfetto reference values");
        JsonObject result = [];
        for (int i = 0; i < values.Length; i++)
        {
            (string domain, string metric) = ReferenceMetrics[i];
            Require(Value(trace, domain, metric) == values[i], "Perfetto reference mismatch: " + metric);
            result[metric] = values[i];
        }

        return result;
    }

    private static async Task<JsonObject> PerfettoReferenceAsync(string processor, string raw, int pid,
        JsonElement trace, CancellationToken ct)
    {
        string text = await RunAsync(processor, ["-Q", ReferenceSql(pid), raw], ct);
        string[] lines = text.Trim().Split('\n', StringSplitOptions.TrimEntries);
        Require(
            lines.Length == 2 && lines[0].Replace("\"", "", StringComparison.Ordinal) ==
            "generations,threads,running,ready,sleeping,matched,wakeup,maximum",
            "Unexpected Perfetto reference header or row count");
        string[] cells = lines[1].Split(',');
        return CheckReference(trace,
            [.. cells.Select(cell => long.Parse(cell, NumberStyles.None, CultureInfo.InvariantCulture))]);
    }

    internal static int CheckHistory(JsonElement history, JsonElement trace)
    {
        string prefix = Text(trace, "backend") + ".";
        Dictionary<string, double> expected = new(StringComparer.Ordinal);
        HashSet<string> withheld = new(StringComparer.Ordinal);
        foreach (JsonElement domain in trace.GetProperty("analyses").EnumerateArray())
        {
            foreach (JsonElement metric in domain.GetProperty("measurements").EnumerateArray())
            {
                string name = prefix + Text(metric, "name");
                JsonElement value = metric.GetProperty("value");
                if (Text(domain, "status") is "observed" or "complete" &&
                    Text(metric, "status") is "observed" or "complete" && value.ValueKind == JsonValueKind.Number)
                {
                    expected[name] = value.GetDouble();
                }
                else
                {
                    _ = withheld.Add(name);
                }
            }
        }

        ILookup<string, double> actual = history.GetProperty("measurements").EnumerateArray()
            .Where(row => Text(row, "metric").StartsWith(prefix, StringComparison.Ordinal))
            .ToLookup(row => Text(row, "metric"), row => row.GetProperty("value").GetDouble(), StringComparer.Ordinal);
        foreach ((string name, double value) in expected)
        {
            Require(
                actual.Contains(name) && actual[name]
                    .All(v => Math.Abs(v - value) <= 1e-14 * Math.Max(Math.Abs(v), Math.Abs(value))),
                "History omitted or changed observed measurement " + name);
        }

        Require(!withheld.Any(name => !expected.ContainsKey(name) && actual.Contains(name)),
            "History promoted partial/unavailable evidence");
        Require(expected.Count > 0, "No observed measurements reached History");
        return expected.Count;
    }

    internal static async Task RunLiveAsync(string cli, string build, string output)
    {
        Require(OperatingSystem.IsLinux(), "Live trace format qualification requires Linux.");
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(20));
        cli = Path.GetFullPath(cli);
        build = Path.GetFullPath(build);
        output = Path.GetFullPath(output);
        foreach (string backend in Backends)
        {
            await VerifyAsync(cli, build, output, backend, deadline.Token);
        }
    }

    private static async Task VerifyAsync(string cli, string build, string output, string backend, CancellationToken ct)
    {
        string destination = Path.Combine(output, backend);
        Require(!Directory.Exists(destination), "Qualification output already exists: " + destination);
        _ = await RunAsync(cli, [
            "profile", "run", "--build-dir", build, "--target", "profile-target", "--backend", backend,
            "--mode", "scheduler", "--repeats", "1", "--timeout-seconds", "30", "--results-dir", destination, "--",
            "--scheduler"
        ], ct);
        string report = Directory.EnumerateFiles(destination, "analysis.json", SearchOption.AllDirectories).Single();
        string directory = Path.GetDirectoryName(report)!;
        JsonElement trace = await ReadTraceAsync(report, backend, ct);
        string captureId = Text(trace, "captureId");
        Require(Path.GetFileName(captureId) == captureId, "Invalid capture identity");
        JsonElement capture = await LoadAsync(Path.Combine(directory, captureId + ".results.json"), ct);
        Require(Text(capture, "status") is "complete" or "succeeded" && Text(capture, "mode") == "scheduler",
            "Capture did not complete");
        int pid = capture.GetProperty("targetProcessId").GetInt32();
        Require(pid > 0, "Capture lacks target PID");
        string raw = await CheckProvenanceAsync(directory, trace, capture, ct);
        Require(Value(trace, "target-scheduling", "targetScheduledRunningTime") > 0 &&
                Value(trace, "target-scheduling", "targetWakeupLatency") > 0 &&
                Value(trace, "target-scheduling", "targetReadyStateTime") > 0 && Value(trace, "target-scheduling",
                    backend == "lttng" ? "targetBlockedStateTime" : "targetSleepStateTime") > 0,
            backend + ": positive target scheduler evidence required");
        JsonObject reference;
        if (backend == "lttng")
        {
            Require(Value(trace, "target-scheduling", "targetProcessGenerations") == 1,
                "LTTng: ambiguous workload identity");
            JsonElement detail =
                await LoadAsync(Contained(directory, Text(Domain(trace, "scheduling"), "artifact")), ct);
            Require(!detail.GetProperty("durationsWithheld").GetBoolean(), "LTTng: lost or unsafe scheduler evidence");
            reference = await CtfReferenceAsync(raw, trace, ct);
        }
        else
        {
            Require(
                Value(trace, "target-identity", "targetProcessGenerations") == 1 &&
                Value(trace, "trace", "positiveDataLossIndicators") == 0 &&
                Value(trace, "trace", "positiveErrorIndicators") == 0,
                "Perfetto: ambiguous identity, trace loss or errors");
            reference = await PerfettoReferenceAsync(
                Path.Combine(Path.GetDirectoryName(cli)!, "perfetto", "trace_processor_shell"), raw, pid, trace, ct);
        }

        _ = await RunAsync(cli, ["profile", "analyze", directory], ct);
        JsonElement again = await ReadTraceAsync(report, backend, ct);
        Require(JsonElement.DeepEquals(trace, again), backend + ": offline replay changed evidence");
        _ = await CheckProvenanceAsync(directory, again, capture, ct);
        string db = Path.Combine(destination, "history.sqlite");
        _ = await RunAsync(cli, ["history", "import", directory, "--db", db, "--json"], ct);
        JsonElement runs = Parse(await RunAsync(cli, ["history", "runs", "--db", db, "--json"], ct));
        string id = Text(runs.EnumerateArray().Single(), "id");
        JsonElement history = Parse(await RunAsync(cli, ["history", "show", id, "--db", db, "--json"], ct));
        string type = backend == "lttng" ? "ctf-scheduler" : "perfetto-evidence";
        Require(history.GetProperty("artifacts").EnumerateArray().Any(row => Text(row, "type") == type),
            backend + ": normalized artifact missing from History");
        int observed = CheckHistory(history, trace);
        JsonObject qualification = new()
        {
            ["backend"] = backend,
            ["targetPid"] = pid,
            ["rawTraceSha256"] = await DigestAsync(raw, ct),
            ["reference"] = reference,
            ["historyObservedMetrics"] = observed
        };
        await File.WriteAllTextAsync(Path.Combine(destination, "qualification.json"),
            qualification.ToJsonString() + "\n", ct);
        Console.WriteLine("PASS " + backend + " capture/reference/replay/History");
    }

    private static async Task<JsonElement> ReadTraceAsync(string report, string backend, CancellationToken ct)
    {
        JsonElement data = await LoadAsync(report, ct);
        return data.EnumerateArray().Single(row =>
                row.TryGetProperty("traceEvidence", out JsonElement trace) && Text(trace, "backend") == backend)
            .GetProperty("traceEvidence");
    }

    private static async Task<string> RunAsync(string executable, string[] arguments, CancellationToken ct)
    {
        CommandResult command = await new ProfileProcess().RunAsync(executable, arguments,
            Directory.GetCurrentDirectory(), TimeSpan.FromMinutes(3), null, ct);
        ProfileEnvironment.RequireSuccess(command, executable);
        return command.Stdout ?? command.Output;
    }
}