using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.CMake.Execution;

namespace CMakeWorkflow.History.Storage;

/// <summary>Imports only completed, hash-bound schedule-v1 historical captures; legacy archives retain their interpretation.</summary>
/// <remarks>
/// Seed, block and pair identities remain in each workload recipe. They are ordering factors, not extra
/// independent observations. Import performs no scheduling and does not infer how an older archive was ordered.
/// </remarks>
internal static class HistoricalHistoryReports
{
    private static readonly string[] WorkloadFields =
    [
        "seed", "prng", "prng_version", "schedule_strategy",
        "shuffle_scope", "measurement_set_sha256", "block_id", "pair_id", "workers", "scenario"
    ];

    /// <summary>Verifies completion hashes and matches every raw row to its saved block, pair and order.</summary>
    /// <remarks>Builds detached history data; the store commits only after the full import batch parses successfully.</remarks>
    internal static async Task<ParsedRun?> ParseAsync(string directory, CancellationToken ct,
        Action<string>? pathGuard = null)
    {
        string markerPath = Path.Combine(directory, "historical-completion.json");
        byte[] markerBytes = await File.ReadAllBytesAsync(markerPath, ct);
        using JsonDocument marker = JsonDocument.Parse(markerBytes);
        JsonElement completion = marker.RootElement;
        int completionVersion = completion.GetProperty("schemaVersion").GetInt32();
        if (completionVersion is not (1 or 2 or 3))
        {
            throw new InvalidDataException("Unsupported historical completion schema.");
        }

        if (completion.GetProperty("status").GetString() != "succeeded")
        {
            return null;
        }

        OrderedCommandJournal.HistoricalScheduleReference? binding = completionVersion >= 2
            ? new OrderedCommandJournal(directory).FindHistoricalSchedule(pathGuard)
            : null;
        bool nativeSchedule = completionVersion == 3 || binding is not null;
        string[] names = nativeSchedule
            ? ["manifest.json", "timings.jsonl", "counters.jsonl", "summary.json"]
            : ["manifest.json", "schedule.json", "timings.jsonl", "counters.jsonl", "summary.json"];
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        byte[] manifestBytes = await ReadVerifiedAsync("manifest.json");
        _ = await ReadVerifiedAsync("summary.json");

        using JsonDocument manifestDocument = JsonDocument.Parse(manifestBytes);
        JsonElement manifest = manifestDocument.RootElement;
        using JsonDocument? scheduleDocument = nativeSchedule
            ? null
            : JsonDocument.Parse(await ReadVerifiedAsync("schedule.json"));
        JsonElement schedule = scheduleDocument?.RootElement ?? default;
        JsonElement identity = nativeSchedule ? default : schedule.GetProperty("identity");
        HistoricalScheduleEvidence? retained = null;
        bool hasNativeVersion =
            manifest.TryGetProperty("native_command_journal_version", out JsonElement nativeVersion);
        if (completionVersion >= 2 || hasNativeVersion || OrderedCommandJournal.Exists(directory) ||
            completion.TryGetProperty("commands_native_sha256", out _))
        {
            if (completionVersion < 2 || !hasNativeVersion || nativeVersion.GetInt32() != 1 ||
                !completion.TryGetProperty("commands_native_sha256", out JsonElement nativeHash))
            {
                throw new InvalidDataException("Incomplete native historical command evidence identity.");
            }

            OrderedCommandJournal journal = new(directory);
            if (nativeSchedule)
            {
                if (binding is null || (completionVersion == 3
                        ? binding.Blob != completion.GetProperty("schedule_native_sha256").GetString()
                        : binding.Approval is null || !string.Equals(binding.PublicSha256,
                            completion.GetProperty("sha256").GetProperty("schedule.json").GetString(),
                            StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidDataException(
                        "Historical completion differs from its ordered journal schedule binding.");
                }

                retained = await HistoricalScheduleDocuments.ReadAsync(directory, binding, pathGuard, ct);
                if (manifest.GetProperty("schedule_sha256").GetString() != retained.PublicSha256)
                {
                    throw new InvalidDataException("Historical manifest changed its public schedule identity.");
                }

                if (completionVersion == 3)
                {
                    hashes.Add("schedule.native", binding.Blob);
                }
                else
                {
                    // Legacy History hashes exact JSON bytes using Convert.ToHexString.
                    // Retained document identities may be lowercase. Preserve the v2
                    // source identity without reintroducing a dependency on schedule.json.
                    VerifyDigest("schedule.json", retained.PublicSha256.ToUpperInvariant());
                }
            }

            journal.VerifySchedule(binding?.Blob ?? manifest.GetProperty("schedule_sha256").GetString()!, pathGuard);
            JsonArray commands = journal.ReadProjection(pathGuard);
            string digest = OrderedCommandJournal.Hash(commands.ToJsonString());
            if (digest != nativeHash.GetString() || commands.Count == 0 || commands.Any(x =>
                    x?["returncode"]?.GetValue<int>() != 0 || x?["timed_out"]?.GetValue<bool>() != false))
            {
                throw new InvalidDataException("Historical native command evidence changed after completion.");
            }

            if (retained is not null)
            {
                string[] scheduled = [.. retained.Entries.Select(item => item.Label)];
                string[] observed =
                [
                    .. commands.OfType<JsonObject>().Select(entry => entry["label"]?.GetValue<string>())
                        .OfType<string>().Where(label => label.StartsWith("time-", StringComparison.Ordinal) ||
                                                         label.StartsWith("stat-", StringComparison.Ordinal))
                ];
                if (!observed.SequenceEqual(scheduled, StringComparer.Ordinal))
                {
                    throw new InvalidDataException(
                        "Completed command journal differs from its historical schedule order.");
                }
            }

            hashes.Add(OrderedCommandJournal.NamespaceName, digest);
        }

        if (!nativeSchedule && (schedule.GetProperty("schemaVersion").GetInt32() != completionVersion ||
                                schedule.GetProperty("protocol").GetString() != "dagflow-historical-schedule/v1" ||
                                !string.Equals(manifest.GetProperty("schedule_sha256").GetString(),
                                    hashes["schedule.json"], StringComparison.OrdinalIgnoreCase) ||
                                manifest.GetProperty("scheduling").GetProperty("identity").GetRawText() !=
                                identity.GetRawText()))
        {
            throw new InvalidDataException("Historical manifest/schedule identity mismatch.");
        }

        uint seed = retained?.Seed ?? identity.GetProperty("seed").GetUInt32();
        string? algorithm = retained?.Algorithm ?? identity.GetProperty("algorithm").GetString();
        string? strategy = retained?.Strategy ?? identity.GetProperty("strategy").GetString();
        string? scope = retained?.Scope ?? identity.GetProperty("scope").GetString();
        string? prng = retained?.PrngVersion ?? schedule.GetProperty("prngVersion").GetString();
        string? set = retained?.MeasurementSetSha256 ?? schedule.GetProperty("measurementSetSha256").GetString();
        string runId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
        ParsedRun run = new()
        {
            Run = new(runId, directory, "dagflow-historical", "dagflow-stress-harness/historical/v1",
                retained?.SourceIdentity ?? identity.GetProperty("sourceIdentity").GetString(),
                Instant(manifest, "started_utc"),
                Instant(manifest, "finished_utc"), "succeeded", null, "")
        };
        JsonElement[] archivedEntries = nativeSchedule ? [] : [.. schedule.GetProperty("entries").EnumerateArray()];
        int entryCount = retained?.Entries.Count ?? archivedEntries.Length;
        HashSet<int> seen = [];
        foreach ((string name, string kind) in new[] { ("timings.jsonl", "time"), ("counters.jsonl", "stat") })
        {
            string path = Path.Combine(directory, name);
            await using FileStream input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using SHA256 sha256 = SHA256.Create();
            await using CryptoStream hashed = new(input, sha256, CryptoStreamMode.Read, leaveOpen: true);
            using StreamReader reader = new(hashed, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false,
                leaveOpen: true);
            try
            {
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    if (line.Length != 0)
                    {
                        ImportRow(line, name, kind);
                    }
                }
            }
            catch (Exception error) when (error is JsonException or InvalidDataException
                                              or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                // Preserve the digest diagnostic for damaged evidence. Rows already parsed
                // belong to the detached run and cannot reach the history transaction.
                await hashed.CopyToAsync(Stream.Null, ct);
                VerifyDigest(name, Convert.ToHexString(sha256.Hash!));
                throw;
            }

            VerifyDigest(name, Convert.ToHexString(sha256.Hash!));
        }

        foreach (string name in names)
        {
            run.Artifacts.Add(new(runId, null, "historical-" + name, Path.Combine(directory, name), hashes[name],
                name == "schedule.json" ? schedule.GetRawText() : null));
        }

        if (binding is not null)
        {
            run.Artifacts.Add(new(runId, null, "historical-schedule",
                HistoricalScheduleDocuments.BlobPath(directory, binding.Blob),
                binding.Blob, null));
        }

        run.Artifacts.Add(new(runId, null, "historical-completion", markerPath, Hash(markerBytes), null));
        run.Run = run.Run with
        {
            SourceHash = Hash(Encoding.UTF8.GetBytes(string.Join("|",
                hashes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value))))
        };
        return seen.Count != entryCount
            ? throw new InvalidDataException("Historical completion has missing measurements.")
            : run;

        async Task<byte[]> ReadVerifiedAsync(string name)
        {
            byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(directory, name), ct);
            VerifyDigest(name, Hash(bytes));
            return bytes;
        }

        void VerifyDigest(string name, string digest)
        {
            if (!string.Equals(digest, completion.GetProperty("sha256").GetProperty(name).GetString(),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Historical evidence changed after completion: " + name);
            }

            hashes.Add(name, digest);
        }

        void ImportRow(string line, string name, string kind)
        {
            ct.ThrowIfCancellationRequested();
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement row = document.RootElement;
            int order = row.GetProperty("schedule_order").GetInt32();
            if (order < 0 || order >= entryCount || !seen.Add(order))
            {
                throw new InvalidDataException("Duplicate or invalid historical measurement order.");
            }

            HistoricalScheduleItem entry;
            string label;
            string block;
            string pair;
            if (retained is not null)
            {
                entry = retained.Entries[order];
                label = entry.Label;
                block = entry.Block;
                pair = entry.Pair;
            }
            else
            {
                JsonElement archived = archivedEntries[order];
                entry = new(archived.GetProperty("kind").GetString()!, archived.GetProperty("trial").GetInt32(),
                    archived.GetProperty("profile").GetString()!, archived.GetProperty("workers").GetInt32(),
                    archived.GetProperty("scenario").GetString()!);
                if (archived.GetProperty("order").GetInt32() != order)
                {
                    throw new InvalidDataException("Historical archived schedule order changed.");
                }

                label = archived.GetProperty("label").GetString()!;
                block = archived.GetProperty("block").GetString()!;
                pair = archived.GetProperty("pair").GetString()!;
            }

            if (entry.Kind != kind || entry.Profile != row.GetProperty("profile").GetString() ||
                entry.Workers != row.GetProperty("workers").GetInt32() ||
                entry.Scenario != row.GetProperty("scenario").GetString() ||
                entry.Trial != row.GetProperty("trial").GetInt32() ||
                block != row.GetProperty("block_id").GetString() || pair != row.GetProperty("pair_id").GetString() ||
                seed != row.GetProperty("seed").GetUInt32() || algorithm != row.GetProperty("prng").GetString() ||
                prng != row.GetProperty("prng_version").GetString() ||
                strategy != row.GetProperty("schedule_strategy").GetString() ||
                scope != row.GetProperty("shuffle_scope").GetString() ||
                set != row.GetProperty("measurement_set_sha256").GetString())
            {
                throw new InvalidDataException("Historical measurement no longer matches its scheduled pair/block.");
            }

            // Variant is deliberately absent: both configurations in a pair share the same recipe.
            string workload = "{" + string.Join(",", WorkloadFields
                .Select(key => "\"" + key + "\":" + row.GetProperty(key).GetRawText())) + "}";
            run.Nodes.Add(new(runId, label, "historical-" + kind, "succeeded", null, null, null, null,
                row.GetProperty("profile").GetString()));
            if (kind == "time")
            {
                foreach (string metric in new[] { "time_us", "min_us", "max_us", "p99_us", "mtasks_s" })
                {
                    if (row.TryGetProperty(metric, out JsonElement value))
                    {
                        Add(metric, metric == "mtasks_s" ? "Mtasks/s" : "us", value);
                    }
                }
            }
            else
            {
                foreach (JsonProperty counter in row.GetProperty("counts").EnumerateObject())
                {
                    Add(counter.Name, "count", counter.Value);
                }
            }

            void Add(string metric, string unit, JsonElement value)
            {
                double number = value.GetDouble();
                if (!double.IsFinite(number))
                {
                    throw new InvalidDataException("Nonfinite historical measurement.");
                }

                run.Measurements.Add(new(runId, label, metric, unit, number, row.GetProperty("profile").GetString(),
                    row.GetProperty("scenario").GetString(), name, "historical-schedule/v1",
                    row.GetProperty("trial").GetInt32(), workload, null));
            }
        }
    }

    internal static async Task<ParsedRun?> ParseNativeAsync(string directory, Action<string>? guard,
        CancellationToken ct)
    {
        (HistoricalNumericalStore store, VerifiedHistoricalCompletion? terminal) =
            await HistoricalNumericalStore.ReadAuthorityAsync(directory, guard, ct);
        if (terminal is null)
        {
            return null;
        }

        HistoricalScheduleEvidence schedule = store.Schedule;
        string runId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
        ParsedRun run = new()
        {
            Run = new(runId, directory, "dagflow-historical", "dagflow-stress-harness/historical/v1",
                schedule.SourceIdentity, Instant(terminal.Admission.StartedUtcTicks),
                Instant(terminal.Completion.FinishedUtcTicks), "succeeded", null,
                terminal.Migration?.SourceHash ?? terminal.Descriptor.Blob.Value)
        };
        run.Artifacts.Add(new(runId, null, "historical-native-completion",
            HistoricalNumericalStore.CatalogPath(directory),
            terminal.Descriptor.Blob.Value, null));

        int next = 0;
        await foreach (HistoricalNumericalObservation observation in store.ReadAsync(ct))
        {
            if (observation.Ordinal != next++)
            {
                throw new InvalidDataException("Native historical ordinals differ from the sealed measurement set.");
            }

            HistoricalScheduleItem item = schedule.Entries[observation.Ordinal];
            string label = item.Label;
            string workload = NativeWorkload(schedule, item);
            run.Nodes.Add(new(runId, label, "historical-" + item.Kind, "succeeded", null, null, null, null,
                item.Profile));
            if (observation.Timing is { } timing)
            {
                Add("time_us", "us", timing.TimeUs, "timings.jsonl");
                Add("min_us", "us", timing.MinUs, "timings.jsonl");
                Add("max_us", "us", timing.MaxUs, "timings.jsonl");
                Add("p99_us", "us", timing.P99Us, "timings.jsonl");
                Add("mtasks_s", "Mtasks/s", timing.MtasksS, "timings.jsonl");
            }
            else
            {
                foreach (HistoricalCounter counter in observation.Counters!)
                {
                    Add(HistoricalCounter.EventName(counter.Kind), "count", counter.Value, "counters.jsonl");
                }
            }

            // Metric origin labels are part of the existing History shape.
            // Their values identify the original protocol, not a file read.
            void Add(string metric, string unit, double? value, string origin)
            {
                if (value is { } number)
                {
                    run.Measurements.Add(new(runId, label, metric, unit, number, item.Profile, item.Scenario,
                        origin, "historical-schedule/v1", item.Trial, workload, null));
                }
            }
        }

        return next == terminal.Completion.ObservationCount
            ? run
            : throw new InvalidDataException("Native historical completion has missing measurements.");
    }

    private static string NativeWorkload(HistoricalScheduleEvidence schedule, HistoricalScheduleItem item) =>
        new JsonObject
        {
            ["seed"] = schedule.Seed,
            ["prng"] = schedule.Algorithm,
            ["prng_version"] = schedule.PrngVersion,
            ["schedule_strategy"] = schedule.Strategy,
            ["shuffle_scope"] = schedule.Scope,
            ["measurement_set_sha256"] = schedule.MeasurementSetSha256,
            ["block_id"] = item.Block,
            ["pair_id"] = item.Pair,
            ["workers"] = item.Workers,
            ["scenario"] = item.Scenario
        }.ToJsonString();

    private static string Instant(long ticks) =>
        new DateTime(ticks, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string Instant(JsonElement manifest, string name) =>
        DateTimeOffset.Parse(manifest.GetProperty(name).GetString()!, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
}