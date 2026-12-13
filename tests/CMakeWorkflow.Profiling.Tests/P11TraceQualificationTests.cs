using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using static CMakeWorkflow.Profiling.Tests.P11TraceQualification;

namespace CMakeWorkflow.Profiling.Tests;

internal static class P11TraceQualificationTests
{
    internal static async Task RunAsync()
    {
        await ProvenanceAsync();
        History();
        await ReferenceAsync();
        CtfMessages();
        Console.WriteLine("PASS P11 trace format qualification (4 scenarios)");
    }

    private static async Task ProvenanceAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-p11-provenance-");
        try
        {
            string root = temp.FullName;
            string raw = Directory.CreateDirectory(Path.Combine(root, "raw")).FullName;
            string a = Path.Combine(raw, "a");
            await File.WriteAllTextAsync(a, "first");
            await File.WriteAllTextAsync(Path.Combine(raw, "b"), "second");
            string expected = Hash("a\0" + Hash("first") + "\nb\0" + Hash("second") + "\n");
            Require(await DigestAsync(raw, CancellationToken.None) == expected, "Tree digest mismatch");
            JsonObject capture = new()
            { ["captureId"] = "test", ["backend"] = "lttng", ["rawTrace"] = "raw", ["rawTraceSha256"] = expected };
            string artifact = Path.Combine(root, "artifact.json");
            await File.WriteAllTextAsync(artifact, capture.ToJsonString());
            JsonObject trace = (JsonObject)capture.DeepClone();
            trace["analyses"] = new JsonArray(new JsonObject
            {
                ["artifact"] = "artifact.json",
                ["artifactSha256"] = await DigestAsync(artifact, CancellationToken.None)
            });
            JsonElement evidence = Parse(trace.ToJsonString());
            JsonElement original = Parse(capture.ToJsonString());
            Require(await CheckProvenanceAsync(root, evidence, original, CancellationToken.None) == raw,
                "Provenance path mismatch");
            await File.WriteAllTextAsync(artifact, "changed");
            await RejectAsync(() => CheckProvenanceAsync(root, evidence, original, CancellationToken.None),
                "Artifact digest");
            await File.WriteAllTextAsync(a, "changed");
            await RejectAsync(() => CheckProvenanceAsync(root, evidence, original, CancellationToken.None),
                "Raw trace digest");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void History()
    {
        JsonElement trace = Parse(/*lang=json,strict*/ """
                                  {"backend":"perfetto","analyses":[
                                    {"status":"observed","measurements":[{"name":"zero","value":0,"status":"observed"}]},
                                    {"status":"partial","measurements":[{"name":"unsafe","value":5,"status":"partial"}]}]}
                                  """);
        Require(CheckHistory(Parse(/*lang=json,strict*/ """{"measurements":[{"metric":"perfetto.zero","value":0}]}"""), trace) == 1,
            "History omitted zero");
        Reject(
            () => _ = CheckHistory(
                Parse(
                                         /*lang=json,strict*/
                                         """{"measurements":[{"metric":"perfetto.zero","value":0},{"metric":"perfetto.unsafe","value":5}]}"""),
                trace), "promoted");
        Reject(() => _ = CheckHistory(Parse(/*lang=json,strict*/ """{"measurements":[]}"""), trace), "omitted");
    }

    private static async Task ReferenceAsync()
    {
        JsonObject trace = (JsonObject)JsonNode.Parse("""
                                                      {"analyses":[
                                                        {"domain":"target-identity","measurements":[{"name":"targetProcessGenerations","value":1},{"name":"targetThreads","value":2}]},
                                                        {"domain":"target-scheduling","measurements":[{"name":"targetScheduledRunningTime","value":30},{"name":"targetReadyStateTime","value":4},
                                                          {"name":"targetSleepStateTime","value":12},{"name":"targetMatchedWakeups","value":2},{"name":"targetWakeupLatency","value":4},{"name":"targetMaximumWakeupLatency","value":3}]}]}
                                                      """)!;
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
                              CREATE TABLE process(upid INTEGER,pid INTEGER);
                              CREATE TABLE thread(upid INTEGER,utid INTEGER,tid INTEGER);
                              CREATE TABLE sched(utid INTEGER,ts INTEGER,dur INTEGER);
                              CREATE TABLE thread_state(utid INTEGER,ts INTEGER,dur INTEGER,state TEXT,waker_utid INTEGER);
                              INSERT INTO process VALUES (1,42),(2,99);
                              INSERT INTO thread VALUES (1,10,42),(1,11,43),(2,12,99);
                              INSERT INTO sched VALUES (10,3,20),(11,11,10),(10,50,-1),(12,0,500);
                              INSERT INTO thread_state VALUES (10,0,3,'R',12),(11,10,1,'R',10),
                                (10,25,12,'S',NULL),(10,50,-1,'R',NULL),(12,0,500,'S',NULL);
                              """;
        _ = await command.ExecuteNonQueryAsync();
        command.CommandText = ReferenceQuery;
        _ = command.Parameters.AddWithValue("$pid", 42);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        Require(await reader.ReadAsync(), "Missing reference row");
        long[] values = new long[reader.FieldCount];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = reader.GetInt64(i);
        }

        Require(!await reader.ReadAsync(), "Unexpected reference row");
        Require(
            CheckReference(Parse(trace.ToJsonString()), values)["targetScheduledRunningTime"]!.GetValue<long>() == 30,
            "Reference target mismatch");
        trace["analyses"]![1]!["measurements"]![0]!["value"] = 31;
        Reject(() => _ = CheckReference(Parse(trace.ToJsonString()), values), "reference mismatch");
    }

    private static void CtfMessages()
    {
        Dictionary<string, long> counts = new(StringComparer.Ordinal);
        ObserveCtfLine("{0 0 0} Stream beginning", counts);
        ObserveCtfLine("{0 0 0} Packet beginning", counts);
        ObserveCtfLine("{0 0 0} Event `sched_switch` (1)", counts);
        ObserveCtfLine("{0 0 0} Event `sched_switch` (1)", counts);
        ObserveCtfLine("{0 0 0} Event `sched_wakeup` (2)", counts);
        ObserveCtfLine("{0 0 0} Packet end", counts);
        ObserveCtfLine("{0 0 0} Stream end", counts);
        Require(counts.Count == 2 && counts["sched_switch"] == 2 && counts["sched_wakeup"] == 1,
            "CTF compact message counts differ");
        Reject(() => ObserveCtfLine("{0 0 0} Discarded events (1 event)", counts), "discarded");
        Reject(() => ObserveCtfLine("{0 0 0} Discarded packets (unknown)", counts), "discarded");
        Reject(() => ObserveCtfLine("{0 0 0} Event (3)", counts), "Unknown Babeltrace");
        Reject(() => ObserveCtfLine("unrecognized", counts), "Unrecognized");
    }

    private static void Reject(Action action, string message)
    {
        try
        {
            action();
        }
        catch (InvalidDataException error) when (error.Message.Contains(message, StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidDataException("Expected rejection: " + message);
    }

    private static async Task RejectAsync(Func<Task<string>> action, string message)
    {
        try
        {
            _ = await action();
        }
        catch (InvalidDataException error) when (error.Message.Contains(message, StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidDataException("Expected rejection: " + message);
    }
}