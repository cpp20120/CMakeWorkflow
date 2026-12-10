using System.Diagnostics;
using CMakeWorkflow.PerfToolkitReader;
using CMakeWorkflow.Profiling.Analysis;
using Microsoft.Performance.SDK.Processing;
using Microsoft.Performance.SDK.Runtime;
using Microsoft.Performance.Toolkit.Engine;
using Microsoft.Performance.Toolkit.Plugins.PerfDataExtension;

if (args is ["--capabilities"])
{
    Console.WriteLine(PerfToolkitProtocol.Capability);
    return 0;
}

if (args is ["--capabilities", PerfToolkitProtocol.AnalysisCapability])
{
    Console.WriteLine(PerfToolkitProtocol.AnalysisCapability);
    return 0;
}

if (args is ["--capabilities", LttngProtocol.Capability or LttngSchedulingProtocol.Capability])
{
    Console.WriteLine(args[1]);
    return 0;
}

if (args is [LttngProtocol.Command, _, _] or [LttngSchedulingProtocol.Command, _, _, _, _])
{
    try
    {
        int? target = args.Length == 5 && int.TryParse(args[4], out int pid) && pid > 0 ? pid : null;
        LttngTraceReader.Run(Path.GetFullPath(args[1]), args[2], args.Length == 5 ? args[3] : null, target);
        return 0;
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
        Console.Error.WriteLine($"LTTng: {error.GetType().Name}: {error.Message}");
        return 1;
    }
}

if (args is not [PerfToolkitProtocol.Command or PerfToolkitProtocol.AnalysisCommand, string tracePath, string responsePath])
{
    Console.Error.WriteLine("Usage: CMakeWorkflow.PerfToolkitReader --perfdata-v1|--perfdata-v2|--ctf-v1 TRACE RESPONSE.bin");
    return 2;
}

try
{
    Stopwatch timer = Stopwatch.StartNew();
    string trace = Path.GetFullPath(tracePath);
    PerfBinaryAnalysis? analysis = args[0] == PerfToolkitProtocol.AnalysisCommand ? PerfBinaryAnalysis.Decode(trace) : null;
    PerfPluginDiagnostics diagnostics = new();
    Logger.Factory = _ => diagnostics;
    using PluginSet plugins = PluginSet.Load([AppContext.BaseDirectory],
        new PerfPluginLoader(typeof(PerfDataProcessingSource).Assembly), diagnostics);
    using DataSourceSet sources = DataSourceSet.Create(plugins);
    sources.AddFile(trace);
    using Engine engine = Engine.Create(new EngineCreateInfo(sources.AsReadOnly()));
    engine.EnableCooker(PerfDataGenericSourceCooker.DataCookerPath);
    engine.EnableTable(PerfDataGenericEventsTable.TableDescriptor);
    RuntimeExecutionResults results = engine.Process();
    ITableResult table = results.BuildTable(PerfDataGenericEventsTable.TableDescriptor);
    if (diagnostics.Failure is { } failure && analysis is not { ReachedEndOfFile: false })
    {
        throw new InvalidDataException(failure);
    }

    analysis?.ReadCookedEvents(results.QueryOutput<ProcessedEventData<(PerfDataEvent, PerfDataFileInfo)>>(
        PerfDataGenericSourceCooker.EventsOutputPath));
    using Process process = Process.GetCurrentProcess();
    using BinaryWriter response = new(new FileStream(responsePath, FileMode.CreateNew, FileAccess.Write));
    PerfToolkitProtocol.Result generic = new(table.RowCount, timer.ElapsedMilliseconds, process.PeakWorkingSet64);
    if (analysis is null)
    {
        PerfToolkitProtocol.Write(response, generic);
    }
    else
    {
        PerfToolkitProtocol.WriteAnalysis(response, analysis.ToResult(generic));
    }
    Console.WriteLine(FormattableString.Invariant(
        $"generic_event_rows={table.RowCount} elapsed_ms={timer.ElapsedMilliseconds} peak_rss_bytes={process.PeakWorkingSet64}"));
    return 0;
}
catch (Exception error) when (error is not OutOfMemoryException)
{
    Console.Error.WriteLine($"Perf Toolkit: {error.GetType().Name}: {error.Message}");
    return 1;
}
