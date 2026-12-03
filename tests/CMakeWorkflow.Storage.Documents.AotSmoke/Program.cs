using System.Security.Cryptography;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents;

DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-document-aot-");
try
{
    string root = Path.Combine(temp.FullName, "documents");
    DocumentStore store = await DocumentStore.OpenStoreAsync(root);
    WorkflowDocument workflow = new()
    {
        SchemaVersion = 2,
        Contexts = { ["native"] = new() { BuildDirectory = "build" } },
        Nodes =
        [
            new() { Id = "compile", Kind = "build", Context = "native", Target = "tool" },
            new() { Id = "run", Kind = "run", From = "compile", DependsOn = ["compile"] }
        ]
    };
    DocumentDescriptor descriptor = await store.PublishRetainedAsync(workflow, "head");
    byte[] json;
    using (DocumentSession mapped = await store.OpenAsync(descriptor.Id, DocumentAccess.Mapped))
    using (DocumentSession buffered = await store.OpenAsync(descriptor.Id))
    {
        if (!mapped.Verification.Graph || !buffered.Verification.CanonicalSegment
            || !mapped.InspectWorkflow(static view => view.GetNodeIdUtf8(0).SequenceEqual("compile"u8))
            || buffered.Materialize().Nodes[1].From != "compile")
        {
            throw new InvalidDataException("NativeAOT document verification or inspection failed.");
        }

        json = buffered.ExportJsonProjection();
    }

    string external = Path.Combine(temp.FullName, "external.json");
    await File.WriteAllBytesAsync(external, json);
    MigrationResult migration = await store.RehearseMigrationAsync(external,
        new(Convert.ToHexStringLower(SHA256.HashData(json))));
    DocumentStore reopened = await DocumentStore.OpenStoreAsync(root);
    if (migration.Binary != descriptor || await reopened.ResolveReferenceAsync("head") != descriptor
        || await reopened.FindEquivalenceAsync(migration.Legacy.Id, descriptor.Id) != migration.NormalizedProjectionSha256
        || !await reopened.RemoveReferenceAsync("head") || (await reopened.CollectAsync()).BlobsRemoved != 2)
    {
        throw new InvalidDataException("NativeAOT catalog reopen, migration or collection failed.");
    }

    Console.WriteLine($"Document store NativeAOT passed. logical={descriptor.Id} blob={descriptor.Blob} canonical={descriptor.Canonical}");
    HistoricalScheduleEvidence schedule = new(new string('a', 64), new string('b', 64), "fixture", "v1", 1,
        "sequential", "block", new string('c', 64), "0", 1, 1, 1, 30,
        [new("time", 0, "o3", 1, "idle-burst")]);
    OrderedCommandJournal journal = new(temp.FullName);
    journal.Initialize();
    journal.BindHistoricalSchedule(await HistoricalScheduleDocuments.PublishAsync(temp.FullName, schedule, default), previous: null);
    HistoricalNumericalStore writer = await HistoricalNumericalStore.OpenAsync(temp.FullName, true, default);
    _ = await writer.AppendAsync([new(0, new string('d', 64), new(-0.0, double.MaxValue, null, double.Epsilon, null), null)], default);
    HistoricalNumericalStore reader = await HistoricalNumericalStore.OpenAsync(temp.FullName, false, default);
    HistoricalTiming? timing = (await reader.FindAsync(0, "time", default))?.Timing;
    if (timing is not { TimeUs: 0, P99Us: double.Epsilon, MaxUs: double.MaxValue, MinUs: null } ||
        !double.IsNegative(timing.TimeUs) || !await reader.IsCompleteAsync(default))
    {
        throw new InvalidDataException("NativeAOT historical numerical publication or lookup failed.");
    }
    Console.WriteLine("Historical numerical NativeAOT batch publication, reopen and indexed lookup passed.");
}
finally
{
    temp.Delete(recursive: true);
}
