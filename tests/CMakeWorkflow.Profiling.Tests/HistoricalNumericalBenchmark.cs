using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Profiling.Historical;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Profiling.Tests;

// End-to-end filesystem comparison. The estimated production rewrite total is
// the sum of the actual encoded line lengths on each successive prefix.
internal static class HistoricalNumericalBenchmark
{
    internal static async Task RunAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-numerical-bench-");
        try
        {
            foreach (int trials in new[] { 1, 10, 1000 })
            {
                string run = Directory
                    .CreateDirectory(Path.Combine(temp.FullName, trials.ToString(CultureInfo.InvariantCulture)))
                    .FullName;
                await MeasureAsync(run, trials);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task MeasureAsync(string run, int trials)
    {
        HistoricalScheduleEvidence schedule = await HistoricalNumericalTests.AdmitAsync(run, trials, 42, default);
        HistoricalNumericalStore store = await HistoricalNumericalStore.OpenAsync(run, true, default);
        HistoricalNumericalObservation[] rows = [.. schedule.Entries.Select(HistoricalNumericalTests.Observation)];
        int target = rows.Length - 1;
        string timePath = Path.Combine(run, "timings.jsonl");
        string statPath = Path.Combine(run, "counters.jsonl");
        long logicalPayload = 0;
        long rewritePayload = 0;
        long[] prefixBytes = new long[2];
        List<string>[] prefixes = [[], []];
        int batchCount = 0;

        Console.WriteLine(FormattableString.Invariant($"observations={rows.Length}"));
        await MeasureOperationAsync("jsonl-write", async () =>
        {
            await using StreamWriter timings = File.CreateText(timePath);
            await using StreamWriter counters = File.CreateText(statPath);
            foreach (HistoricalNumericalObservation row in rows)
            {
                int kind = row.Timing is null ? 1 : 0;
                string line = HistoricalNumericalProjection.Row(schedule, row).ToJsonString() + "\n";
                prefixBytes[kind] += Encoding.UTF8.GetByteCount(line);
                rewritePayload += prefixBytes[kind];
                prefixes[kind].Add(line);
                await (kind == 0 ? timings : counters).WriteAsync(line);
            }
        });

        if (rows.Length <= 480)
        {
            await MeasureOperationAsync("jsonl-production-rewrites", async () =>
            {
                string[] files = [timePath, statPath];
                for (int kind = 0; kind < files.Length; kind++)
                {
                    StringBuilder prefix = new();
                    foreach (string line in prefixes[kind])
                    {
                        _ = prefix.Append(line);
                        await File.WriteAllTextAsync(files[kind], prefix.ToString());
                    }
                }
            });
        }
        else
        {
            await MeasureOperationAsync("jsonl-one-final-prefix-rewrite", () =>
                File.WriteAllTextAsync(statPath, string.Concat(prefixes[1])));
        }

        await MeasureOperationAsync("native-append", async () =>
        {
            foreach (HistoricalNumericalObservation[] batch in rows.Chunk(HistoricalNumericalBatch.MaxObservations))
            {
                DocumentDescriptor descriptor = await store.AppendAsync(batch, default);
                logicalPayload += descriptor.StoredLength;
                batchCount++;
            }
        });

        await MeasureOperationAsync("jsonl-full", async () =>
        {
            int read = 0;
            foreach (string file in new[] { timePath, statPath })
            {
                await foreach (string line in File.ReadLinesAsync(file))
                {
                    _ = JsonNode.Parse(line);
                    read++;
                }
            }

            HistoricalNumericalTests.Check(read == rows.Length, "JSONL full read missed observations.");
        });
        await MeasureOperationAsync("native-full", async () =>
            HistoricalNumericalTests.Check(await store.IsCompleteAsync(default),
                "Native full read missed observations."));

        await MeasureOperationAsync("jsonl-point-20", async () =>
        {
            string file = rows[target].Timing is null ? statPath : timePath;
            for (int repetition = 0; repetition < 20; repetition++)
            {
                int found = -1;
                await foreach (string line in File.ReadLinesAsync(file))
                {
                    found = JsonNode.Parse(line)!["schedule_order"]!.GetValue<int>();
                    if (found == target)
                    {
                        break;
                    }
                }

                HistoricalNumericalTests.Check(found == target, "JSONL point read missed the ordinal.");
            }
        });
        await MeasureOperationAsync("native-point-20", async () =>
        {
            for (int repetition = 0; repetition < 20; repetition++)
            {
                HistoricalNumericalTests.Check(
                    await store.FindAsync(target, schedule.Entries[target].Kind, default) is not null,
                    "Native point read missed the ordinal.");
            }
        });
        long retained = Directory
            .EnumerateFiles(Path.Combine(run, "historical.numerical"), "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
        using Process process = Process.GetCurrentProcess();
        Console.WriteLine(FormattableString.Invariant(
            $"jsonl_bytes={prefixBytes.Sum()} jsonl_rewrite_logical_bytes={rewritePayload} native_batch_bytes={logicalPayload} native_retained_bytes={retained} batches={batchCount} process_peak_bytes={process.PeakWorkingSet64}"));
    }

    private static async Task MeasureOperationAsync(string name, Func<Task> operation)
    {
        long initial = GC.GetTotalAllocatedBytes(precise: true);
        Stopwatch elapsed = Stopwatch.StartNew();
        await operation();
        Console.WriteLine(FormattableString.Invariant(
            $"{name}: ms={elapsed.Elapsed.TotalMilliseconds:F3} allocated_bytes={GC.GetTotalAllocatedBytes(precise: true) - initial}"));
    }
}