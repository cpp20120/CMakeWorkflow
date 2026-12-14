using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Binary.Capnp;
using System.IO.Compression;
using System.Text.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.Campaigns.WeakMemory;
using CMakeWorkflow.Core;
using System.Security.Cryptography;

if (args is ["--campaign-recovery-tests", string recoveryCli, string recoveryFault])
{
    await CampaignRecoveryTests.RunAsync(recoveryCli, recoveryFault);
    return 0;
}

if (args.Length is 2 or 3 && args[0] == "--native-fuzz-tests")
{
    await FuzzStorageTests.RunProductionAsync(args[1], args.ElementAtOrDefault(2));
    return 0;
}

if (args is ["--mutation-codec-tests"])
{
    MutationEvidenceTests.Codec();
    return 0;
}

if (args is ["--queue-mutation-codec-tests"])
{
    QueueMutationEvidenceTests.Codec();
    return 0;
}

if (args is ["--weak-memory-codec-tests"])
{
    WeakMemoryEvidenceTests.Codec();
    return 0;
}

if (args is ["--corpus-inventory-tests"])
{
    string first = new('a', 64);
    string second = new('b', 64);
    byte[] frame = FuzzCorpusInventory.Encode(new Dictionary<string, string> { ["z"] = second, ["a"] = first });
    byte[] reordered = FuzzCorpusInventory.Encode(new Dictionary<string, string> { ["a"] = first, ["z"] = second });
    string digest = Convert.ToHexStringLower(SHA256.HashData(frame));
    if (!frame.AsSpan().SequenceEqual(reordered) || FuzzCorpusInventory.Decode(frame, digest)["a"] != first)
    {
        throw new InvalidDataException("Corpus inventory depends on input order or lost its entries.");
    }

    await RequireInvalidNativeAsync(() => Task.FromResult(FuzzCorpusInventory.Decode(frame, second).Count));
    await RequireInvalidNativeAsync(() => Task.FromResult(
        FuzzCorpusInventory.Encode(new Dictionary<string, string> { ["../seed"] = first }).Length));
    Console.WriteLine("Fuzz corpus inventory canonicalization and validation passed.");
    return 0;
}

string root = Path.Combine(Path.GetTempPath(), "cmake-workflow-campaign-test-" + Guid.NewGuid().ToString("N"));
try
{
    _ = await FuzzSeedCampaign.RunAsync("ranges", root, CancellationToken.None);
    string layer = Path.Combine(root, "ranges");
    if (Directory.GetFiles(layer).Length != 364)
    {
        throw new System.Diagnostics.UnreachableException("Ranges seed count changed.");
    }

    byte[] boundary = await File.ReadAllBytesAsync(Path.Combine(layer, "boundary-0-0-0-0"));
    if (!boundary.AsSpan().SequenceEqual(new byte[] { 3, 6, 0, 0, 0, 0, 4, 63, 0, 1, 1, 1, 8, 1 }))
    {
        throw new System.Diagnostics.UnreachableException("Ranges seed byte layout changed.");
    }

    _ = await FuzzSeedCampaign.RunAsync("ranges", root, CancellationToken.None);
    if (Directory.GetFiles(layer).Length != 364)
    {
        throw new System.Diagnostics.UnreachableException("Seed command is not idempotent.");
    }

    await File.WriteAllBytesAsync(Path.Combine(layer, "boundary-0-0-0-0"), [0]);
    try
    {
        _ = await FuzzSeedCampaign.RunAsync("ranges", root, CancellationToken.None);
        throw new System.Diagnostics.UnreachableException("Changed seed was silently overwritten.");
    }
    catch (IOException)
    {
    }

    Assembly assembly = typeof(FuzzSeedCampaign).Assembly;
    using (Stream catalog = assembly.GetManifestResourceStream("CMakeWorkflow.Campaigns.Mutation.mutants.json")
                            ?? throw new System.Diagnostics.UnreachableException(
                                "Mutation catalog missing from assembly."))
    using (JsonDocument document = await JsonDocument.ParseAsync(catalog))
    {
        if (!document.RootElement.GetProperty("mutants").TryGetProperty("graph-drop-last-token", out _))
        {
            throw new System.Diagnostics.UnreachableException("Graph mutation missing from catalog.");
        }
    }

    using (Stream catalog = typeof(Program).Assembly.GetManifestResourceStream(
                                "CMakeWorkflow.Campaigns.Tests.weak-memory-catalog.json.gz")
                            ?? throw new System.Diagnostics.UnreachableException(
                                "Weak-memory catalog missing from assembly."))
    using (GZipStream compressed = new(catalog, CompressionMode.Decompress))
    using (JsonDocument document = await JsonDocument.ParseAsync(compressed))
    {
        JsonElement protocols = document.RootElement.GetProperty("protocols");
        if (protocols.EnumerateObject().Count() != 5 ||
            !protocols.GetProperty("shutdown").GetProperty("variants").EnumerateArray()
                .Any(x => x.GetProperty("name").GetString() == "baseline"))
        {
            throw new System.Diagnostics.UnreachableException("Weak-memory catalog is incomplete.");
        }

        if (Environment.GetEnvironmentVariable("DAGFLOW_SOURCE_DIR") is { } sourceRoot)
        {
            SourceCases cases = new(sourceRoot);
            foreach (JsonProperty protocol in protocols.EnumerateObject())
            {
                IReadOnlyList<RelacyVariant> generated = cases.Generate(protocol.Name);
                JsonElement[] expected = [.. protocol.Value.GetProperty("variants").EnumerateArray()];
                if (generated.Count != expected.Length)
                {
                    throw new System.Diagnostics.UnreachableException("Source-derived variant count changed: " +
                                                                      protocol.Name);
                }

                for (int i = 0; i < generated.Count; i++)
                {
                    if (generated[i].Name != expected[i].GetProperty("name").GetString()
                        || generated[i].Header != expected[i].GetProperty("header").GetString())
                    {
                        string actual = generated[i].Header;
                        string frozen = expected[i].GetProperty("header").GetString()!;
                        int first = Enumerable.Range(0, Math.Min(actual.Length, frozen.Length))
                            .FirstOrDefault(index => actual[index] != frozen[index], -1);
                        throw new System.Diagnostics.UnreachableException(
                            "Source-derived adapter differs from frozen catalog: "
                            + protocol.Name + "/" + generated[i].Name + " at " + first
                            + " actual=" +
                            actual[Math.Max(0, first - 35)..Math.Min(actual.Length, first + 60)]
                            + " frozen=" +
                            frozen[Math.Max(0, first - 35)..Math.Min(frozen.Length, first + 60)]);
                    }

                    JsonElement[] expectedSuites = [.. expected[i].GetProperty("suites").EnumerateArray()];
                    if (generated[i].Suites.Length != expectedSuites.Length)
                    {
                        throw new System.Diagnostics.UnreachableException("Source-derived suite count changed: " +
                                                                          protocol.Name);
                    }

                    for (int suite = 0; suite < expectedSuites.Length; suite++)
                    {
                        if (generated[i].Suites[suite].Name != expectedSuites[suite].GetProperty("name").GetString()
                            || !generated[i].Suites[suite].Expected.SequenceEqual(
                                expectedSuites[suite].GetProperty("expected").EnumerateArray()
                                    .Select(x => x.GetString()!)))
                        {
                            throw new System.Diagnostics.UnreachableException("Source-derived expectation changed: "
                                                                              + protocol.Name + "/" +
                                                                              generated[i].Name);
                        }
                    }
                }
            }
        }
    }

    string run = Path.Combine(root, "run");
    string runCorpus = Path.Combine(run, "corpus");
    string merged = Path.Combine(root, "merged");
    _ = Directory.CreateDirectory(runCorpus);
    await File.WriteAllTextAsync(Path.Combine(runCorpus, "seed"), "seed");
    await File.WriteAllTextAsync(Path.Combine(runCorpus, "new"), "mutation");
    await File.WriteAllTextAsync(Path.Combine(run, "report.json"),
        /*lang=json,strict*/
        """{"Status":"succeeded","BuildDirectory":"/unused","Target":"dagflow_fuzz_ranges"}""");
    JsonObject inventory = new()
    {
        ["seed"] = await CommandExecution.Sha256Async(Path.Combine(runCorpus, "seed"), CancellationToken.None),
        ["new"] = await CommandExecution.Sha256Async(Path.Combine(runCorpus, "new"), CancellationToken.None)
    };
    await File.WriteAllTextAsync(Path.Combine(run, "final-corpus.json"), inventory.ToJsonString());
    _ = Directory.CreateDirectory(merged);
    await File.WriteAllTextAsync(Path.Combine(merged, "new"), "existing content");
    if (await FuzzRunCampaign.MergeAsync(run, merged, CancellationToken.None) != 0
        || Directory.GetFiles(merged).Length != 3
        || await File.ReadAllTextAsync(Path.Combine(merged, "new")) != "existing content")
    {
        throw new System.Diagnostics.UnreachableException("Fuzz corpus merge failed.");
    }

    _ = await FuzzRunCampaign.MergeAsync(run, merged, CancellationToken.None);
    if (Directory.GetFiles(merged).Length != 3)
    {
        throw new System.Diagnostics.UnreachableException("Fuzz corpus merge was not idempotent.");
    }

    await File.WriteAllTextAsync(Path.Combine(runCorpus, "new"), "changed after run");
    try
    {
        _ = await FuzzRunCampaign.MergeAsync(run, merged, CancellationToken.None);
        throw new System.Diagnostics.UnreachableException("Changed fuzz corpus was merged.");
    }
    catch (IOException)
    {
    }

    // The legacy fixture above must remain readable. A native run binds the exact report
    // and inventory bytes, so changing both the corpus and its inventory is not sufficient.
    string nativeRun = Path.Combine(root, "native-fuzz");
    string nativeCorpus = Directory.CreateDirectory(Path.Combine(nativeRun, "corpus")).FullName;
    string nativeRoot = Directory.CreateDirectory(Path.Combine(nativeRun,
        CampaignTerminalEvidence.DirectoryName)).FullName;
    string nativeAuthority = Path.Combine(nativeRoot, CampaignTerminalEvidence.FileName);
    string nativeReport = Path.Combine(nativeRun, "report.json");
    string nativeInventory = Path.Combine(nativeRun, "final-corpus.json");
    string nativeInput = Path.Combine(nativeCorpus, "seed");
    await File.WriteAllTextAsync(nativeInput, "original");
    JsonObject nativeInventoryObject = new()
    {
        ["seed"] = await CommandExecution.Sha256Async(nativeInput, CancellationToken.None)
    };
    await File.WriteAllTextAsync(nativeInventory, nativeInventoryObject.ToJsonString());
    DateTimeOffset now = DateTimeOffset.UtcNow;
    FuzzRunReport nativeResult = new()
    {
        SchemaVersion = 1,
        Layer = "ranges",
        Backend = "libfuzzer",
        BuildDirectory = root,
        Target = "dagflow_fuzz_ranges",
        Status = "succeeded",
        StartedAt = now,
        FinishedAt = now,
        FinalInputs = 1,
        FinalCorpusSha256 = await CommandExecution.Sha256Async(nativeInventory, CancellationToken.None),
        CampaignExitCode = 0
    };
    await FuzzRunCampaign.StageCorpusAsync(nativeRun, nativeResult,
        new Dictionary<string, string> { ["seed"] = nativeInventoryObject["seed"]!.GetValue<string>() },
        null, CancellationToken.None);
    await FuzzRunCampaign.PublishReportAsync(nativeRun, nativeResult);
    string typedInventory = FuzzRunDocuments.BlobPath(nativeRun, nativeResult.NativeCorpusInventorySha256!);
    File.Delete(nativeInventory);
    byte[] originalReport = await File.ReadAllBytesAsync(nativeReport);
    File.Delete(nativeReport);
    string nativeMerged = Path.Combine(root, "native-merged");
    if (await FuzzRunCampaign.MergeAsync(nativeRun, nativeMerged, CancellationToken.None) != 0 ||
        Directory.GetFiles(nativeMerged).Length != 1)
    {
        throw new System.Diagnostics.UnreachableException("Native fuzz corpus merge failed.");
    }

    byte[] originalAuthority = await File.ReadAllBytesAsync(nativeAuthority);
    CampaignTerminalEvidence retained = CampaignTerminalEvidence.Decode(originalAuthority);
    string typedResult = FuzzRunDocuments.BlobPath(nativeRun, retained.ResultBlobId!);
    FuzzRunReport decodedReport = await FuzzRunCampaign.ReadReportAsync(nativeRun, null, CancellationToken.None);
    if (decodedReport.CampaignExitCode != 0 || decodedReport.Error is not null)
    {
        throw new InvalidDataException("Native fuzz fixture lost zero or absent values.");
    }

    byte[] originalTypedResult = await File.ReadAllBytesAsync(typedResult);
    await File.AppendAllTextAsync(typedResult, " ");
    await RequireInvalidNativeAsync(() => FuzzRunCampaign.MergeAsync(nativeRun, nativeMerged, CancellationToken.None));
    await RequireInvalidNativeAsync(() => FuzzRunCampaign.TriageAsync(nativeRun, CancellationToken.None));
    await File.WriteAllBytesAsync(typedResult, originalTypedResult);
    byte[] originalInventory = await File.ReadAllBytesAsync(typedInventory);
    await File.WriteAllTextAsync(nativeInput, "changed");
    await File.WriteAllBytesAsync(typedInventory, FuzzCorpusInventory.Encode(
        new Dictionary<string, string>
        { ["seed"] = await CommandExecution.Sha256Async(nativeInput, CancellationToken.None) }));
    await RequireInvalidNativeAsync(() => FuzzRunCampaign.MergeAsync(nativeRun, nativeMerged, CancellationToken.None));
    File.Delete(typedInventory);
    try
    {
        _ = await FuzzRunCampaign.MergeAsync(nativeRun, nativeMerged, CancellationToken.None);
        throw new System.Diagnostics.UnreachableException("Missing native corpus blob accepted.");
    }
    catch (FileNotFoundException)
    {
    }

    await File.WriteAllBytesAsync(typedInventory, originalInventory);
    File.Delete(nativeAuthority);
    try
    {
        _ = await FuzzRunCampaign.ReadReportAsync(nativeRun, null, CancellationToken.None);
        throw new System.Diagnostics.UnreachableException("Missing native fuzz completion accepted.");
    }
    catch (FileNotFoundException)
    {
    }

    await File.WriteAllBytesAsync(nativeAuthority, originalAuthority);
    Directory.Delete(nativeRoot, recursive: true);
    await File.WriteAllBytesAsync(nativeReport, originalReport);
    await RequireInvalidNativeAsync(() => FuzzRunCampaign.MergeAsync(nativeRun, nativeMerged, CancellationToken.None));

    await FuzzStorageTests.VerifyHistoricalMigrationAsync(root);
    await FuzzCorpusCasTests.RunAsync(root);
    await MutationEvidenceTests.RunAsync(root);
    await QueueMutationEvidenceTests.RunAsync(root);
    await WeakMemoryEvidenceTests.RunAsync(root);

    // A failed subprocess is a recorded observation, not an unknown outcome.
    string trialRun = Directory.CreateDirectory(Path.Combine(root, "trial-evidence")).FullName;
    Guid trialId = Guid.NewGuid();
    CampaignTrialEvidence trials = CampaignTrialEvidence.Begin(trialRun, "mutation", "report.json",
        new Dictionary<string, string?> { ["suite"] = "fixture", ["optional"] = null }, trialId: trialId);
    CommandResult negative = await trials.RunAsync("cmake", ["-E", "false"], trialRun,
        TimeSpan.FromSeconds(30), null, CancellationToken.None);
    CommandResult positive = await trials.RunAsync("cmake", ["-E", "echo", "observed"], trialRun,
        TimeSpan.FromSeconds(30), null, CancellationToken.None);
    if (negative.ExitCode == 0 || positive.ExitCode != 0)
    {
        throw new System.Diagnostics.UnreachableException("Unexpected trial fixture outcome.");
    }

    CampaignTerminalEvidence terminal = await trials.SealAsync(new("mutation", "report.json",
        new string('a', 64), now, DateTimeOffset.UtcNow, "succeeded"));
    terminal = CampaignTerminalEvidence.Decode(terminal.Encode());
    if (terminal.TrialJournal != trialId.ToString("N"))
    {
        throw new System.Diagnostics.UnreachableException("Reserved campaign identity changed during admission.");
    }

    await CampaignTrialEvidence.VerifyAsync(trialRun, terminal, null, CancellationToken.None);
    string trialDirectory = Path.Combine(trialRun, CampaignTerminalEvidence.DirectoryName, terminal.TrialJournal!);
    string trialLog = Path.Combine(trialDirectory, "logs", "trial-00000002.stdout");
    await File.AppendAllTextAsync(trialLog, "tampered");
    try
    {
        await CampaignTrialEvidence.VerifyAsync(trialRun, terminal, null, CancellationToken.None);
        throw new System.Diagnostics.UnreachableException("Changed campaign trial output accepted.");
    }
    catch (InvalidDataException)
    {
    }

    Console.WriteLine("Campaign checks passed.");
    return 0;
}
finally
{
    if (Directory.Exists(root))
    {
        Directory.Delete(root, recursive: true);
    }
}

static async Task RequireInvalidNativeAsync(Func<Task<int>> action)
{
    try
    {
        _ = await action();
        throw new System.Diagnostics.UnreachableException("Changed native fuzz evidence accepted.");
    }
    catch (InvalidDataException)
    {
    }
}