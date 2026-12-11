using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using CMakeWorkflow.Performance;
using Perfolizer.Horology;

if (args is ["--bdn", .. string[] bdnArgs])
{
    return await RunBenchmarksAsync(bdnArgs);
}

if (args is ["--self-test", .. string[] testArgs])
{
    await Validation.RunAsync(testArgs);
    return 0;
}

try
{
    if (args is ["--p1", .. string[] qualification])
    {
        await P1Campaign.RunAsync(qualification);
        return 0;
    }

    if (args is ["--baseline", .. string[] baseline])
    {
        await ResourceBaseline.RunAsync(baseline);
        return 0;
    }

    Options options = Options.Parse(args);
    using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(options.Timeout));
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        deadline.Cancel();
    };

    if (options.Profile == "profiling")
    {
        await Campaign.ProfileAsync(options, args, deadline.Token);
    }
    else
    {
        await Campaign.RunAsync(options, deadline);
    }

    return 0;
}
catch (OperationCanceledException)
{
    await Console.Error.WriteLineAsync("Campaign canceled or measurement budget exceeded.");
    return 2;
}
catch (ArgumentException error)
{
    return await CampaignFailureAsync(error);
}
catch (IOException error)
{
    return await CampaignFailureAsync(error);
}
catch (InvalidDataException error)
{
    return await CampaignFailureAsync(error);
}
catch (InvalidOperationException error)
{
    return await CampaignFailureAsync(error);
}
catch (FormatException error)
{
    return await CampaignFailureAsync(error);
}
catch (System.ComponentModel.Win32Exception error)
{
    return await CampaignFailureAsync(error);
}

static async Task<int> CampaignFailureAsync(Exception error)
{
    await Console.Error.WriteLineAsync(error.Message);
    return 1;
}

static async Task<int> RunBenchmarksAsync(string[] args)
{
    const string inProcessFlag = "--in-process";
    bool inProcess = args.Contains(inProcessFlag, StringComparer.Ordinal);
    Job job = Job.Default.WithLaunchCount(1).WithWarmupCount(4).WithIterationCount(9)
        .WithIterationTime(TimeInterval.FromMilliseconds(150));
    if (inProcess)
    {
        job = job.WithToolchain(InProcessEmitToolchain.Instance);
        args = [.. args.Where(arg => arg != inProcessFlag)];
    }

    string artifacts = Path.GetFullPath(Path.Combine("out", "performance", "bdn", Guid.NewGuid().ToString("N")));
    OptionDirectory.Create(artifacts);
    ManualConfig config = DefaultConfig.Instance.WithArtifactsPath(artifacts).AddJob(job).AddExporter(JsonExporter.Full)
        .WithBuildTimeout(TimeSpan.FromMinutes(8));
    Options options = Options.Parse(["--profile", "standard", "--iterations", "9", "--warmup", "4"]);
    await Campaign.WriteJsonAsync(Path.Combine(artifacts, "provenance.json"),
        new { environment = await Measurement.ProvenanceAsync(options, CancellationToken.None), inProcess }, CancellationToken.None);
    BenchmarkDotNet.Reports.Summary[] summaries = [.. BenchmarkSwitcher.FromAssembly(typeof(EngineBenchmarks).Assembly).Run(args, config)];
    return summaries.Length != 0 && summaries.All(summary => summary.Reports.Length != 0 &&
        summary.Reports.All(report => report.Success && report.ResultStatistics is not null)) ? 0 : 1;
}
