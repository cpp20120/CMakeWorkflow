using System.Diagnostics.CodeAnalysis;
using CMakeWorkflow.Profiling.Analysis;
using LTTngCds;
using LTTngCds.MetadataTables;
using Microsoft.Performance.SDK.Processing;
using Microsoft.Performance.SDK.Runtime;
using Microsoft.Performance.Toolkit.Engine;

namespace CMakeWorkflow.PerfToolkitReader;

internal static class LttngTraceReader
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(LttngObservationCooker))]
    internal static void Run(string path, string response, string? schedulerResponse = null, int? targetPid = null)
    {
        LttngObservationCooker.TargetPid = targetPid;
        LttngObservationCooker.SchedulerEnabled = schedulerResponse is not null;
        PerfPluginDiagnostics diagnostics = new();
        Logger.Factory = _ => diagnostics;
        using PluginSet plugins = PluginSet.Load([AppContext.BaseDirectory], new PerfPluginLoader(
            typeof(LTTngDataSource).Assembly, typeof(LttngObservationCooker).Assembly), diagnostics);
        using DataSourceSet sources = DataSourceSet.Create(plugins);
        if (Directory.Exists(path))
        {
            _ = sources.AddDataSource(new DirectoryDataSource(path), typeof(LTTngDataSource));
        }
        else
        {
            sources.AddFile(path, typeof(LTTngDataSource));
        }

        using Engine engine = Engine.Create(new EngineCreateInfo(sources.AsReadOnly()));
        engine.EnableCooker(LttngObservationCooker.CookerPath);
        engine.EnableTable(TraceStatsTable.TableDescriptor);
        RuntimeExecutionResults results = engine.Process();
        if (diagnostics.Failure is { } failure)
        {
            throw new InvalidDataException(failure);
        }

        ITableResult table = results.BuildTable(TraceStatsTable.TableDescriptor);
        IDataColumn names = Column(table, "3FF65B73-4953-4820-8884-4A6E6FC67D73");
        IDataColumn counts = Column(table, "B2113983-608D-4EF3-AE0B-D56E73F2C404");
        IDataColumn payloads = Column(table, "A804856F-698E-4BE6-8408-36B538D46813");
        (long observed, long first, long last, bool discarded) = results.QueryOutput<(long, long, long, bool)>(
            LttngObservationCooker.OutputPath);
        List<LttngProtocol.EventType> rows = [];
        long sum = 0;
        for (int i = 0; i < table.RowCount; i++)
        {
            string name = (string)names.Project(i);
            long count = checked((long)(ulong)counts.Project(i));
            sum = checked(sum + count);
            if (rows.Count < LttngProtocol.MaximumEventTypes && name.Length <= LttngProtocol.MaximumNameLength)
            {
                rows.Add(new(name, count, (double)payloads.Project(i)));
            }
        }

        if (sum != observed)
        {
            throw new InvalidDataException("LTTng event totals differ between the source cooker and Trace Stats.");
        }

        using BinaryWriter writer = new(new FileStream(response, FileMode.CreateNew, FileAccess.Write));
        LttngProtocol.Write(writer, new(observed, table.RowCount, discarded, first, last, [.. rows]));
        if (schedulerResponse is not null)
        {
            using BinaryWriter scheduler = new(new FileStream(schedulerResponse, FileMode.CreateNew, FileAccess.Write));
            LttngSchedulingProtocol.Write(scheduler,
                results.QueryOutput<LinuxSchedulerReconstruction.Result>(LttngObservationCooker.SchedulerPath));
        }
    }

    private static IDataColumn Column(ITableResult table, string id)
    {
        Guid guid = Guid.Parse(id);
        return table.Columns.Single(column => column.Configuration.Metadata.Guid == guid);
    }
}
