using System.IO.Compression;

namespace CMakeWorkflow.Performance;

internal static partial class ResourceBaseline
{
    private static async Task PerfRecordAsync(string output, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new ArgumentException("Local perf capture requires Linux.");
        }

        string root = Path.Combine(output, "scratch");
        string source = Path.GetFullPath("tests/infrastructure/profile-live");
        await VerifyAsync("cmake", ["-G", "Ninja", "-S", source, "-B", root, "-DCMAKE_BUILD_TYPE=RelWithDebInfo"], root, ct);
        await VerifyAsync("cmake", ["--build", root, "--target", "profile-target"], root, ct);
        string executable = Path.Combine(root, "profile-target");
        List<object> samples = [];
        for (int round = -Warmup; round < Repeats; round++)
        {
            string path = Path.Combine(root, FormattableString.Invariant($"round-{round}.perf.data"));
            int[] order = round % 2 == 0 ? [0, 1] : [1, 0];
            foreach (int record in order)
            {
                CommandSample sample = record == 0 ? await MeasureCommandAsync(executable, [], root, ct)
                    : await MeasureCommandAsync("perf",
                        ["record", "-e", "cpu-clock:u", "-F", "49", "--no-buildid-cache", "-o", path, "--", executable],
                        root, ct);
                if (round >= 0)
                {
                    samples.Add(new
                    {
                        round,
                        capture = record != 0,
                        sample,
                        rawBytes = record != 0 && sample.ExitStatus == 0 ? new FileInfo(path).Length : (long?)null
                    });
                }
            }
        }

        await Campaign.WriteJsonAsync(Path.Combine(output, "perf-record.json"), samples, ct);
    }

    private static async Task ProfilingAsync(IReadOnlyList<(string Name, string Path)> variants, string output, CancellationToken ct)
    {
        string root = Path.Combine(output, "scratch");
        string fixtures = Path.GetFullPath("tests/fixtures/profile-formats");
        List<(string Format, string Path)> traces =
        [
            ("lttng", Path.Combine(fixtures, "lttng-kernel-packet.ctf")),
            ("lttng", Path.Combine(fixtures, "lttng-kernel-loss-packet.ctf"))
        ];
        foreach (string name in new[] { "perfetto-loss", "perfetto-sampling" })
        {
            string file = Path.Combine(root, name + ".pftrace");
            await using FileStream compressed = File.OpenRead(Path.Combine(fixtures, name + ".pftrace.gz"));
            await using GZipStream gzip = new(compressed, CompressionMode.Decompress);
            await using FileStream target = File.Create(file);
            await gzip.CopyToAsync(target, ct);
            traces.Add(("perfetto", file));
        }
        foreach ((string environment, string format) in new[] { ("CMW_BASELINE_CTF_LARGE", "lttng"), ("CMW_BASELINE_PERFETTO_LARGE", "perfetto") })
        {
            if (Environment.GetEnvironmentVariable(environment) is { Length: > 0 } path)
            {
                traces.Add((format, Path.GetFullPath(path)));
            }
        }

        List<object> samples = [];
        for (int round = -1; round < 3; round++)
        {
            foreach ((string format, string path) in traces)
            {
                foreach ((string runtime, string cli) in round % 2 == 0 ? variants : variants.Reverse())
                {
                    string bin = Path.GetDirectoryName(cli)!;
                    string run = Path.Combine(root, FormattableString.Invariant($"{runtime}-{Path.GetFileNameWithoutExtension(path)}-{round}"));
                    string tool = format == "lttng"
                        ? Path.Combine(bin, "perf-toolkit-reader", "CMakeWorkflow.PerfToolkitReader")
                        : Path.Combine(bin, "perfetto", "trace_processor_shell");
                    if (!File.Exists(tool))
                    {
                        samples.Add(new { runtime, format, path, round, unavailable = tool });
                        continue;
                    }

                    CommandSample decoderStartup = await MeasureCommandAsync(tool, format == "lttng"
                        ? ["--capabilities", "ctf-scheduler-v1"] : ["--version"], root, ct);
                    string[] decode = format == "lttng"
                        ? ["--ctf-scheduler-v1", path, run + ".ctf.bin", run + ".scheduler.bin", "0"]
                        : ["-Q", "SELECT count(*) FROM sched;", path];
                    CommandSample decoder = await MeasureCommandAsync(tool, decode, root, ct);
                    CommandSample analysis = await MeasureCommandAsync(cli, ["profile", "import", format, path, run], root, ct);
                    CommandSample? ingest = analysis.ExitStatus == 0
                        ? await MeasureCommandAsync(cli, ["history", "import", run, "--db", run + ".sqlite", "--json"], root, ct) : null;
                    long? artifactBytes = analysis.ExitStatus == 0
                        ? Directory.EnumerateFiles(Path.Combine(run, "traces", "normalized"), "*", SearchOption.AllDirectories)
                            .Sum(file => new FileInfo(file).Length) + new FileInfo(Path.Combine(run, "analysis.json")).Length
                        : null;
                    if (round >= 0)
                    {
                        long inputBytes = new FileInfo(path).Length;
                        samples.Add(new
                        {
                            runtime,
                            format,
                            trace = Path.GetFileName(path),
                            round,
                            inputBytes,
                            decoderStartup,
                            decoder,
                            analysis,
                            ingest,
                            artifactBytes,
                            scenario = format == "lttng"
                                ? "isolated scheduler worker response" : "processor import plus sched row count",
                            decodeMiBPerSecond = decoder.ExitStatus == 0 ? inputBytes * 1000 / (1_048_576 * decoder.WallMs) : (double?)null
                        });
                    }
                }
            }
            await Campaign.WriteJsonAsync(Path.Combine(output, "profiling.json"), samples, ct);
        }
    }
}
