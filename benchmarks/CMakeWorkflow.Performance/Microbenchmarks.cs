using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;
using Capnp.Managed;
using Binding = Capnp.Generated.ProductionWorkflow;

namespace CMakeWorkflow.Performance;

[MemoryDiagnoser]
[SuppressMessage("Maintainability", "CA1515", Justification = "BenchmarkDotNet derives from this class in a separately compiled benchmark host.")]
public class EngineBenchmarks
{
    private SyntheticDag graph = null!;
    private WorkflowDocument document = null!;
    private Engine engine = null!;

    [Params(10, 100, 1000)]
    public int Nodes { get; set; }

    [Params("Independent", "Chain", "Sparse", "Selective")]
    public string Shape { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        graph = SyntheticDag.Generate(new(Enum.Parse<Topology>(Shape), Nodes, Jobs: 4));
        document = graph.Document(Path.GetTempPath());
        engine = new(graph);
        Console.WriteLine($"workload={graph.Identity} seed={graph.Spec.Seed} edges={graph.EdgeCount}");
    }

    [Benchmark]
    public int ValidateAndPlan() => Engine.Plan(graph, document);

    [Benchmark]
    public async Task<int> Schedule() => (await engine.RunAsync(null, null, CancellationToken.None)).Succeeded;
}

[MemoryDiagnoser]
[SuppressMessage("Maintainability", "CA1515", Justification = "BenchmarkDotNet derives from this class in a separately compiled benchmark host.")]
public class StorageBenchmarks : IDisposable
{
    private DirectoryInfo directory = null!;
    private WorkflowDocument document = null!;
    private byte[] segment = null!;
    private byte[] canonical = null!;
    private NativeExecutionCheckpoint checkpoint = null!;
    private byte[] checkpointFrame = null!;
    private DocumentStore store = null!;
    private DocumentDescriptor descriptor = null!;
    private SqliteConnection connection = null!;

    [Params(10, 100, 1000)]
    public int Nodes { get; set; }

    [GlobalSetup]
    public async Task SetupAsync()
    {
        SyntheticDag graph = SyntheticDag.Generate(new(Topology.Sparse, Nodes));
        directory = Directory.CreateTempSubdirectory("cmwf-p5-store-");
        document = graph.Document(Path.GetTempPath());
        segment = ProductionWorkflowCodec.Encode(document);
        canonical = CapnpWire.Canonicalize(segment);
        string digest = CapnpWire.HashCanonical(canonical);
        WorkflowReport report = new()
        {
            Workflow = Path.Combine(directory.FullName, "workflow.capnp"),
            ManifestHash = digest,
            Nodes = [.. document.Nodes.Select(node => new NodeResult
            {
                Id = node.Id, Kind = node.Kind, Dependencies = node.DependsOn, BuildDirectory = directory.FullName
            })]
        };
        checkpoint = new("benchmark", digest[..32], digest, digest, digest, digest, directory.FullName, 1, 0, report);
        checkpointFrame = EncodeCheckpoint();
        if (DecodeCheckpoint() != Nodes)
        {
            throw new InvalidDataException("The production checkpoint codec changed the node count.");
        }
        store = await DocumentStore.OpenProductionStoreAsync(Path.Combine(directory.FullName, "documents"));
        descriptor = await store.PublishAsync(document);
        connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory.FullName, "commit.sqlite"),
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; CREATE TABLE measurements (value INTEGER); INSERT INTO measurements VALUES(0);";
        _ = await command.ExecuteNonQueryAsync();
        Console.WriteLine($"workload={graph.Identity} seed={graph.Spec.Seed} edges={graph.EdgeCount}");
    }

    [GlobalCleanup]
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            connection?.Dispose();
            SqliteConnection.ClearAllPools();
            directory?.Delete(recursive: true);
        }
    }

    [Benchmark]
    public byte[] EncodeProduction() => ProductionWorkflowCodec.Encode(document);

    [Benchmark]
    public byte[] Canonicalize() => CapnpWire.Canonicalize(segment);

    [Benchmark]
    public WorkflowDocument DecodeProduction() => ProductionWorkflowCodec.Decode(canonical);

    [Benchmark]
    public byte[] EncodeCheckpoint() => NativeExecutionReportCodec.EncodeCheckpoint(checkpoint);

    [Benchmark]
    public int DecodeCheckpoint() => NativeExecutionReportCodec.DecodeCheckpoint(checkpointFrame).Report.Nodes.Count;

    [Benchmark]
    public string HashCanonical() => CapnpWire.HashCanonical(canonical);

    [Benchmark]
    public Task<DocumentDescriptor?> LookupDocumentAsync() => store.FindAsync(descriptor.Id);

    [Benchmark]
    public Task<DocumentDescriptor> DeduplicateDocumentAsync() => store.PublishAsync(document);

    [Benchmark]
    public async Task<int> OpenAndInspectAsync()
    {
        using DocumentSession session = await store.OpenAsync(descriptor.Id);
        return session.InspectWire(StorageBenchmarks.MiddleIdLength);
    }

    internal static int MiddleIdLength(MessageReader message)
    {
        Binding.Manifest.NodesListReader nodes = Binding.Manifest.ReadRoot(message).Nodes;
        return nodes[nodes.Count / 2].IdUtf8.Length;
    }

    [Benchmark]
    public long SqliteWriteAndCommit()
    {
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE measurements SET value=value+1;";
        int updated = command.ExecuteNonQuery();
        transaction.Commit();
        return updated;
    }
}
