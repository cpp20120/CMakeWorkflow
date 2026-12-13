using System.Text.Json;
using System.Text.Json.Nodes;

namespace CMakeWorkflow.Profiling.Tests;

internal static class P11EtwParityGate
{
    private static readonly (string Name, string Unit)[] Metrics =
    [
        ("targetCpuSamples", "samples"), ("targetContextSwitchesIn", "events"),
        ("targetContextSwitchesOut", "events"), ("targetReadyEvents", "events"),
        ("scheduledRunningMilliseconds", "ms"), ("readyLatencySamples", "intervals"),
        ("readyLatencySumMilliseconds", "ms"), ("readyLatencyMeanMilliseconds", "ms")
    ];

    private static readonly string[] Arms = ["legacy", "traceProcessing"];

    internal static async Task<int> RunAsync(string input, string output)
    {
        JsonObject result;
        try
        {
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(input));
            result = Evaluate(document.RootElement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or InvalidOperationException)
        {
            result = new()
            {
                ["schemaVersion"] = 1,
                ["qualified"] = false,
                ["blockers"] = new JsonArray(JsonValue.Create(error.Message))
            };
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, result.ToJsonString() + "\n");
        foreach (JsonNode? blocker in result["blockers"]!.AsArray())
        {
            await Console.Error.WriteLineAsync(blocker?.GetValue<string>());
        }

        bool qualified = result["qualified"]!.GetValue<bool>();
        if (qualified)
        {
            Console.WriteLine("PASS ETW same-input common-projection parity gate");
        }

        return qualified ? 0 : 1;
    }

    internal static JsonObject Evaluate(JsonElement report)
    {
        List<string> errors = [];

        void Check(bool condition, string message)
        {
            if (!condition)
            {
                errors.Add(message);
            }
        }

        Check(Get(report, "qualifiedInputsAndOutputs").ValueKind == JsonValueKind.True,
            "Both analysis arms must qualify inputs and outputs");
        string? digest = Text(report, "rawTraceSha256");
        string? capture = Text(report, "captureId");
        Check(digest is { Length: 64 } && digest.All(Uri.IsHexDigit), "Missing valid ETL SHA-256");
        Check(!string.IsNullOrEmpty(capture), "Missing capture identity");
        JsonElement[] pairs = Rows(report, "pairs");
        Check(pairs.Length == 2, "Exactly two alternating-order pairs are required");
        Dictionary<string, (decimal? Legacy, decimal? Candidate)>? previous = null;
        for (int i = 0; i < Math.Min(pairs.Length, 2); i++)
        {
            JsonElement pair = pairs[i];
            string label = FormattableString.Invariant($"pair {i + 1}");
            JsonElement[] order = Rows(pair, "order");
            Check(order.Length == 2 && IsText(order[0], i == 0 ? "legacy" : "traceprocessing") &&
                  IsText(order[1], i == 0 ? "traceprocessing" : "legacy"), label + ": wrong execution order");
            Check(Get(pair, "exactParity").ValueKind == JsonValueKind.True,
                label + ": producer did not report exact parity");
            foreach (string arm in Arms)
            {
                JsonElement details = Get(pair, arm);
                Check(Number(details, "exitCode") == 0, label + "/" + arm + ": analysis failed");
                Check(Get(details, "observedDecoderProcess").ValueKind == JsonValueKind.True,
                    label + "/" + arm + ": decoder not observed");
                Check(Get(details, "rssSamples").TryGetInt64Safe() is > 0, label + "/" + arm + ": no RSS samples");
                Check(Get(details, "normalizedTotalBytes").TryGetInt64Safe() is > 0,
                    label + "/" + arm + ": missing artifacts");
            }

            JsonElement candidate = Get(pair, "traceProcessing");
            Check(Number(candidate, "lostEvents") == 0 && Number(candidate, "lostBuffers") == 0,
                label + ": event or buffer loss not explicitly zero");
            Check(Text(candidate, "status") == "complete", label + ": candidate scheduling not complete");
            Dictionary<string, (decimal? Legacy, decimal? Candidate)> observed = new(StringComparer.Ordinal);
            foreach (JsonElement row in Rows(pair, "metricComparison"))
            {
                string? name = Text(row, "metric");
                string? unit = Metrics.FirstOrDefault(m => m.Name == name).Unit;
                if (name is null || unit is null ||
                    !observed.TryAdd(name, (Number(row, "legacy"), Number(row, "traceProcessing"))))
                {
                    errors.Add(label + ": unexpected or repeated metric " + name);
                    continue;
                }

                (decimal? legacy, decimal? managed) = observed[name];
                Check(Text(row, "unit") == unit, label + "/" + name + ": wrong unit");
                Check(legacy is > 0 && managed is > 0, label + "/" + name + ": positive observed values required");
                if (unit != "ms" && legacy.HasValue && managed.HasValue)
                {
                    Check(decimal.Truncate(legacy.Value) == legacy && decimal.Truncate(managed.Value) == managed,
                        label + "/" + name + ": non-integral count");
                }

                Check(legacy == managed && Number(row, "difference") == 0, label + "/" + name + ": unequal projection");
            }

            Check(observed.Count == Metrics.Length, label + ": incomplete metric set");
            if (previous is not null)
            {
                Check(
                    observed.Count == previous.Count && observed.All(row =>
                        previous.TryGetValue(row.Key, out (decimal?, decimal?) old) && old == row.Value),
                    label + ": repeat changed the common projections");
            }

            previous = observed;
        }

        return new()
        {
            ["schemaVersion"] = 1,
            ["captureId"] = capture,
            ["rawTraceSha256"] = digest,
            ["policy"] = "exact-common-projection-v1; complete candidate; no event or buffer loss",
            ["qualified"] = errors.Count == 0,
            ["blockers"] = new JsonArray([.. errors.Select(error => (JsonNode?)JsonValue.Create(error))])
        };
    }

    private static JsonElement Get(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out JsonElement value) ? value : default;

    private static JsonElement[] Rows(JsonElement row, string name) =>
        Get(row, name) is { ValueKind: JsonValueKind.Array } array ? [.. array.EnumerateArray()] : [];

    private static string? Text(JsonElement row, string name) =>
        Get(row, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool IsText(JsonElement value, string text) =>
        value.ValueKind == JsonValueKind.String && value.GetString() == text;

    private static decimal? Number(JsonElement row, string name)
    {
        JsonElement value = Get(row, name);
        // Reject values that round or underflow in decimal rather than accepting false parity.
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal number) &&
               JsonElement.DeepEquals(value, JsonSerializer.SerializeToElement(number))
            ? number
            : null;
    }

    private static long? TryGetInt64Safe(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;

    internal static void Test()
    {
        Expect(Fixture(), true);
        Reject(report => report["pairs"]![0]!["metricComparison"]![0]!["traceProcessing"] = 3);
        JsonNode?[] invalidLoss =
            [null, JsonValue.Create(-1), JsonValue.Create(1), JsonValue.Create(false), JsonNode.Parse("1e-100")];
        foreach (JsonNode? value in invalidLoss)
        {
            Reject(report => report["pairs"]![0]!["traceProcessing"]!["lostBuffers"] = value);
        }

        Reject(report => report["pairs"]![1]!["traceProcessing"]!["status"] = "partial");
        Reject(report =>
        {
            JsonNode row = report["pairs"]![1]!["metricComparison"]![0]!;
            row["legacy"] = 3;
            row["traceProcessing"] = 3;
        });
        Reject(report =>
        {
            report["pairs"]![1]!["metricComparison"]!.AsArray().RemoveAt(0);
            report["pairs"]![1]!["order"] = new JsonArray("legacy", "traceprocessing");
        });
        Reject(report =>
        {
            JsonNode row = report["pairs"]![0]!["metricComparison"]![0]!;
            row["unit"] = "ms";
            row["legacy"] = 0;
            row["traceProcessing"] = 0;
        });
        Console.WriteLine("PASS P11 ETW parity gate (7 scenarios)");
    }

    private static void Reject(Action<JsonObject> mutate)
    {
        JsonObject report = Fixture();
        mutate(report);
        Expect(report, false);
    }

    private static void Expect(JsonObject report, bool expected)
    {
        using JsonDocument document = JsonDocument.Parse(report.ToJsonString());
        if (Evaluate(document.RootElement)["qualified"]!.GetValue<bool>() != expected)
        {
            throw new InvalidDataException("ETW gate regression: unexpected qualification outcome.");
        }
    }

    private static JsonObject Fixture()
    {
        JsonObject details = new()
        {
            ["exitCode"] = 0,
            ["observedDecoderProcess"] = true,
            ["rssSamples"] = 4,
            ["normalizedTotalBytes"] = 100,
            ["lostEvents"] = 0,
            ["lostBuffers"] = 0,
            ["status"] = "complete"
        };
        JsonArray rows = new([
            .. Metrics.Select(metric => (JsonNode?)new JsonObject
            {
                ["metric"] = metric.Name,
                ["unit"] = metric.Unit,
                ["legacy"] = metric.Unit == "ms" ? 1.25m : 2m,
                ["traceProcessing"] = metric.Unit == "ms" ? 1.25m : 2m,
                ["difference"] = 0
            })
        ]);
        JsonArray pairs = [];
        for (int i = 0; i < 2; i++)
        {
            pairs.Add(new JsonObject
            {
                ["order"] = i == 0
                    ? new JsonArray("legacy", "traceprocessing")
                    : new JsonArray("traceprocessing", "legacy"),
                ["exactParity"] = true,
                ["legacy"] = details.DeepClone(),
                ["traceProcessing"] = details.DeepClone(),
                ["metricComparison"] = rows.DeepClone()
            });
        }

        return new()
        {
            ["qualifiedInputsAndOutputs"] = true,
            ["captureId"] = "capture",
            ["rawTraceSha256"] = new string('a', 64),
            ["pairs"] = pairs
        };
    }
}