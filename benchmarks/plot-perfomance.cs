#:package MatPlotLibNet@1.31.1
#:package MatPlotLibNet.Skia@1.31.1
#:package SkiaSharp.NativeAssets.Linux.NoDependencies@3.*
#:package HarfBuzzSharp.NativeAssets.Linux@8.3.1.5

using System.Globalization;
using System.Text.Json;
using MatPlotLibNet;
using MatPlotLibNet.Models;
using MatPlotLibNet.Models.Series;
using MatPlotLibNet.Skia;
using MatPlotLibNet.Styling;

string? output = null;
string? baseline = null;
List<string> inputs = [];
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--output" && i + 1 < args.Length)
        output = args[++i];
    else if (args[i] == "--resource-baseline" && i + 1 < args.Length)
        baseline = args[++i];
    else if (args[i].StartsWith('-'))
        throw new ArgumentException($"Unknown or incomplete option: {args[i]}");
    else
        inputs.Add(args[i]);
}
if (output is null || inputs.Count == 0)
    throw new ArgumentException("Usage: dotnet run plot-perfomance.cs -- --output plot.png [--resource-baseline DIRECTORY] results.json ...");

List<Sample> selected = [];
foreach (string path in inputs)
{
    using var document = JsonDocument.Parse(File.ReadAllBytes(path));
    var provenance = document.RootElement.GetProperty("provenance").Clone();
    foreach (var row in document.RootElement.GetProperty("results").EnumerateArray())
        selected.Add(new Sample(provenance, row.Clone()));
}
if (selected.Select(s => Machine(s.Provenance)).Distinct().Count() != 1)
    throw new InvalidDataException("Plot each production revision and machine configuration separately.");

FigureSkiaExtensions.Initialize();
var figure = Plt.Create()
    .WithSize(1440, 1056).WithDpi(160)
    .WithTheme(Theme.Seaborn).WithBackground(Colors.White)
    .WithTitle("CMakeWorkflow | Linux performance baseline")
    .ConstrainedLayout();

var engine = selected.Where(s => s.Kind == "engine" && s.Jobs == 4).ToArray();
var engineGroups = engine.GroupBy(s => s.Topology).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
Panel(1, "Graph planning", "DAG nodes", "Median ms", true, true, ax =>
    DrawGroups(ax, engineGroups, g => g.Key, s => s.Nodes, s => s.Elapsed, s => s.Metric == "plan"));
Panel(2, "Scheduler by topology", "DAG nodes", "Median ms", true, true, ax =>
    DrawGroups(ax, engineGroups, g => g.Key, s => s.Nodes, s => s.Elapsed, s => s.Metric == "scheduler"));
Panel(3, "Scheduler managed allocations", "DAG nodes", "Median MiB allocated", true, true, ax =>
    DrawGroups(ax, engineGroups, g => g.Key, s => s.Nodes, s =>
        (Number(s.Detail.GetProperty("managedAfter"), "allocatedBytes") -
         Number(s.Detail.GetProperty("managedBefore"), "allocatedBytes")) / 1048576.0,
        s => s.Metric == "scheduler"));

var host = selected.Where(s => s.Kind == "host" && s.Topology == "Independent" &&
    s.Provenance.GetProperty("hostConfiguration").GetProperty("clients").GetInt32() == 1 &&
    s.Provenance.GetProperty("hostConfiguration").GetProperty("operations").GetInt32() == 1).ToArray();
var hostGroups = host.GroupBy(s => (s.Runtime, s.Cache)).OrderBy(g => g.Key.Runtime, StringComparer.Ordinal)
    .ThenBy(g => g.Key.Cache, StringComparer.Ordinal).ToArray();
Panel(4, "Peak Host RSS during operations", "DAG nodes", "Median sampled peak MiB", true, false, ax =>
    DrawGroups(ax, hostGroups, g => $"{g.Key.Runtime}, {g.Key.Cache}", s => s.Nodes,
        s => Number(s.Detail, "peakObservedHostRssBytes") / 1048576.0));
Panel(5, "Host operation by runtime and cache", "DAG nodes", "Median terminal observed ms", true, true, ax =>
    DrawGroups(ax, hostGroups, g => $"{g.Key.Runtime}, {g.Key.Cache}", s => s.Nodes,
        s => Number(s.Detail.GetProperty("operations")[0], "terminalObservedMs")));

var storage = selected.Where(s => s.Kind == "storage" && s.Metric == "publish_document")
    .GroupBy(s => (s.Cache, s.Filesystem)).OrderBy(g => g.Key.Cache, StringComparer.Ordinal)
    .ThenBy(g => g.Key.Filesystem, StringComparer.Ordinal).ToArray();
Panel(6, "Durable Document Store publication", "DAG nodes", "Median ms", true, true, ax =>
    DrawGroups(ax, storage, g => $"{g.Key.Cache}, {g.Key.Filesystem}", s => s.Nodes, s => s.Elapsed));

var process = selected.Where(s => s.Kind == "process" && s.Topology == "Independent").ToArray();
if (baseline is null)
{
    Panel(7, "Worker throughput by concurrency", "Configured simultaneous jobs", "Median processes/s", false, false, ax =>
        DrawGroups(ax, process.GroupBy(s => s.Nodes).OrderBy(g => g.Key),
            g => $"{g.Key.ToString("N0", CultureInfo.InvariantCulture)} processes", s => s.Jobs, s => s.Throughput));
    Panel(8, "Real subprocess throughput", "Total processes", "Median processes/s", true, false, ax =>
        DrawGroups(ax, process.GroupBy(s => s.Jobs).OrderBy(g => g.Key),
            g => $"{g.Key} jobs", s => s.Nodes, s => s.Throughput));
}
else
{
    using var rpc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(baseline, "host", "rpc.json")));
    using var idle = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(baseline, "host", "host.json")));
    JsonElement[] rpcRows = [.. rpc.RootElement.EnumerateArray()
        .Where(e => e.GetProperty("operation").GetString() == "operations-list").Select(e => e.Clone())];
    JsonElement[] memoryRows = [.. idle.RootElement.EnumerateArray()
        .Where(e => e.GetProperty("state").GetString() == "idle-with-registered-workspaces").Select(e => e.Clone())];
    Panel(7, "RPC operations-list throughput", "Connected clients", "Requests/s", false, false, ax =>
        DrawBaseline(ax, rpcRows, e => e.GetProperty("throughput").GetDouble()));
    Panel(8, "Host memory as catalog grows", "Registered workspaces", "Host RSS MiB", true, false, ax =>
        DrawBaseline(ax, memoryRows,
            e => e.GetProperty("snapshots").EnumerateArray().Last().GetProperty("resource").GetProperty("residentBytes").GetDouble() / 1048576));
}

var fresh = host.Where(s => s.Cache == "fresh" && s.Nodes == 10).GroupBy(s => s.Runtime)
    .OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
string[]? labels = null;
double[]? usage = null;
double[]? listener = null;
if (baseline is not null)
{
    using JsonDocument commands = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(baseline, "cli", "cli.json")));
    using JsonDocument states = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(baseline, "host", "host.json")));
    string[] runtimes = ["framework-dependent", "nativeaot"];
    labels = ["Framework-dependent", "NativeAOT"];
    usage = [.. runtimes.Select(runtime => Median(commands.RootElement.EnumerateArray()
        .Where(e => e.GetProperty("runtime").GetString() == runtime && e.GetProperty("name").GetString() == "help")
        .Select(e => e.GetProperty("sample").GetProperty("wallMs").GetDouble())))];
    listener = [.. runtimes.Select(runtime => states.RootElement.EnumerateArray()
        .Single(e => e.GetProperty("runtime").GetString() == runtime && e.GetProperty("state").GetString() == "endpoint-ready")
        .GetProperty("milliseconds").GetDouble())];
}
figure.AddSubPlot(3, 3, 9, ax =>
{
    ax.WithTitle("Fresh process startup").SetYLabel("Milliseconds").WithGrid(g => g with { Visible = true, Alpha = .25 });
    if (labels is not null)
    {
        ax.GroupedBar(labels, [new BarGroup("CLI usage", usage!), new BarGroup("Host listening", listener!)])
            .WithLegend(l => l with { FontSize = 8 });
        return;
    }

    if (fresh.Length == 0)
    {
        ax.WithTitle("Fresh process startup — Measurement unavailable");
        return;
    }
    ax.GroupedBar(fresh.Select(g => g.Key).ToArray(),
    [
        new BarGroup("CLI catalog", fresh.Select(g => Median(g.Select(s => Number(s.Detail, "cliMs")!.Value))).ToArray()),
        new BarGroup("Host listening", fresh.Select(g => Median(g.Select(s => Number(s.Detail, "startupMs")!.Value))).ToArray())
    ]).WithLegend(l => l with { FontSize = 8 });
});
figure.Save(output);

void Panel(int index, string title, string xlabel, string ylabel, bool logx, bool logy, Func<AxesBuilder, bool> draw)
{
    figure.AddSubPlot(3, 3, index, ax =>
    {
        ax.WithTitle(title).SetXLabel(xlabel).SetYLabel(ylabel)
            .WithGrid(g => g with { Visible = true, Alpha = .25 });
        if (draw(ax))
        {
            if (logx) ax.SetXScale(AxisScale.Log);
            if (logy) ax.SetYScale(AxisScale.Log);
            ax.WithLegend(l => l with { FontSize = 8 });
        }
        else ax.WithTitle(title + " — Measurement unavailable");
    });
}

static bool DrawGroups<TKey>(AxesBuilder ax, IEnumerable<IGrouping<TKey, Sample>> groups,
    Func<IGrouping<TKey, Sample>, string> label, Func<Sample, int> key, Func<Sample, double?> measure,
    Func<Sample, bool>? filter = null)
{
    bool any = false;
    foreach (var group in groups)
    {
        var points = group.Where(s => filter is null || filter(s))
            .Select(s => (X: key(s), Y: measure(s)))
            .Where(p => p.Y.HasValue)
            .GroupBy(p => p.X).OrderBy(g => g.Key)
            .Select(g => (X: (double)g.Key, Y: Median(g.Select(p => p.Y!.Value)))).ToArray();
        if (points.Length == 0) continue;
        ax.Plot(points.Select(p => p.X).ToArray(), points.Select(p => p.Y).ToArray(),
            s => { s.Label = label(group); s.Marker = MarkerStyle.Circle; });
        any = true;
    }
    return any;
}

static bool DrawBaseline(AxesBuilder axis, IEnumerable<JsonElement> items, Func<JsonElement, double> metric)
{
    var lines = items.GroupBy(item => item.GetProperty("runtime").GetString()).ToArray();
    foreach (var line in lines)
    {
        JsonElement[] points = line.OrderBy(item => item.GetProperty("count").GetInt32()).ToArray();
        axis.Plot(points.Select(item => item.GetProperty("count").GetDouble()).ToArray(), points.Select(metric).ToArray(),
            style => { style.Label = line.Key == "nativeaot" ? "NativeAOT" : "Framework-dependent"; style.Marker = MarkerStyle.Circle; });
    }

    return lines.Length > 0;
}

static double Median(IEnumerable<double> values)
{
    double[] sorted = values.Order().ToArray();
    if (sorted.Length == 0) throw new InvalidDataException("Cannot compute an empty median.");
    int mid = sorted.Length / 2;
    return sorted.Length % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2 : sorted[mid];
}

static (string Commit, string Os, string Kernel, string Cpu) Machine(JsonElement p)
{
    using var cpu = JsonDocument.Parse(p.GetProperty("cpu").GetString()!);
    string[] fields = ["Model name:", "CPU(s):", "Thread(s) per core:", "Core(s) per socket:", "Socket(s):"];
    var topology = cpu.RootElement.GetProperty("lscpu").EnumerateArray()
        .Where(e => fields.Contains(e.GetProperty("field").GetString()))
        .Select(e => e.GetProperty("field").GetString() + " " + e.GetProperty("data").GetString());
    return (p.GetProperty("commit").GetString()!, p.GetProperty("os").GetString()!,
        p.GetProperty("kernel").GetString()!, string.Join('\n', topology));
}

static double? Number(JsonElement e, string name)
{
    var value = e.GetProperty(name);
    return value.ValueKind == JsonValueKind.Null ? null : value.GetDouble();
}

sealed record Sample(JsonElement Provenance, JsonElement Row)
{
    public string Kind => Row.GetProperty("kind").GetString()!;
    public string Metric => Row.GetProperty("metric").GetString()!;
    public JsonElement Workload => Row.GetProperty("workload");
    public JsonElement Detail => Row.GetProperty("detail");
    public string Topology => Workload.GetProperty("topology").GetString()!;
    public int Nodes => Workload.GetProperty("nodes").GetInt32();
    public int Jobs => Workload.GetProperty("jobs").GetInt32();
    public double Elapsed => Row.GetProperty("milliseconds").GetDouble();
    public double? Throughput => Row.GetProperty("unitsPerSecond") is var v && v.ValueKind != JsonValueKind.Null ? v.GetDouble() : null;
    public string Runtime => Provenance.GetProperty("hostMode").GetString()!;
    public string Cache => Provenance.GetProperty("cache").GetProperty("application").GetString()!;
    public string Filesystem => Provenance.TryGetProperty("scratchFilesystem", out var fs) && fs.GetString() is { Length: > 0 } name
        ? name : "unrecorded filesystem";
}
