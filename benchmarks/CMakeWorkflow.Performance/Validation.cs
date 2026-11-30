using System.Diagnostics;

namespace CMakeWorkflow.Performance;

internal static class Validation
{
    internal static async Task RunAsync(string[] args)
    {
        foreach (Topology topology in Enum.GetValues<Topology>())
        {
            Workload spec = new(topology, 100, Jobs: 4);
            SyntheticDag first = SyntheticDag.Generate(spec);
            SyntheticDag second = SyntheticDag.Generate(spec);
            Require(first.Identity == second.Identity && first.Parents.Length == 100 &&
                first.Parents.Sum(row => row.Length) == first.EdgeCount, "determinism and counts");
            int expected = topology switch
            {
                Topology.Independent => 0,
                Topology.Chain or Topology.FanIn or Topology.FanOut or Topology.Tree => 99,
                Topology.Dense => 4950,
                Topology.Sparse => 300,
                Topology.Diamond or Topology.Layered or Topology.Mixed or Topology.Disconnected or Topology.Selective
                    => first.EdgeCount,
                _ => throw new InvalidDataException("Unknown test topology.")
            };
            Require(first.EdgeCount == expected, "topology edge count");
            int selected = Engine.Plan(first, first.Document(Path.GetTempPath()));
            EngineResult result = await new Engine(first).RunAsync(null, null, CancellationToken.None);
            Require(result.Succeeded == selected && result.Launched == 0, "scheduler completion count");
        }

        Reject<InvalidDataException>(() => SyntheticDag.ValidateGraph([[1], [0]], 2));
        Reject<InvalidDataException>(() => SyntheticDag.ValidateGraph([[], [0, 0]], 2));
        Reject<ArgumentException>(() => SyntheticDag.Generate(new(Topology.Dense, 100_000)));
        Reject<ArgumentException>(() => Options.Parse(["--jobs", "0"]));
        Reject<ArgumentException>(() => Options.Parse(["--cache", "bogus"]));
        Reject<InvalidDataException>(() => Campaign.Validate([]));
        using Process self = Process.GetCurrentProcess();
        ResourceSample sample = ResourceSample.Read(self);
        Require(sample.ResidentBytes > 0 && sample.TotalCpuMs >= 0, "process resources");
        if (!OperatingSystem.IsLinux())
        {
            Require(sample.OpenFileDescriptors is null, "unsupported fd count");
        }

        if (!OperatingSystem.IsWindows())
        {
            Require(sample.Handles is null, "unsupported handle count");
        }

        DirectoryInfo root = Directory.CreateTempSubdirectory("cmwf-p5-test-");
        try
        {
            string output = Path.Combine(root.FullName, "run");
            OptionDirectory.Create(output);
            Reject<IOException>(() => OptionDirectory.Create(output));
            SyntheticDag cancellation = SyntheticDag.Generate(new(Topology.Independent, 10, Jobs: 2,
                DurationMs: 250, CancelAfter: 2));
            EngineResult canceled = await new Engine(cancellation).RunAsync(args.SingleOrDefault(),
                root.FullName, CancellationToken.None);
            Require(canceled.Canceled > 0 && canceled.Launched == (args.Length == 0 ? 0 : 2), "active cancellation");
            if (args.Length == 1)
            {
                SyntheticDag failures = SyntheticDag.Generate(new(Topology.Independent, 10, Jobs: 2,
                    FailEvery: 2, PayloadBytes: 1024, Artifacts: 2, ArtifactBytes: 100));
                EngineResult result = await new Engine(failures).RunAsync(args[0], root.FullName, CancellationToken.None);
                Require(result is { Succeeded: 5, Failed: 5, Launched: 10, PeakActiveProcesses: <= 2 }, "subprocess lifecycle");
            }
        }
        finally { root.Delete(recursive: true); }

        Console.WriteLine("Performance validation passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException("Expected validation refusal: " + typeof(T).Name);
    }
}
