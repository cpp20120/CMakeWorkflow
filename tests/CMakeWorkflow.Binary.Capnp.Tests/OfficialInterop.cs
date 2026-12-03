using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using Capnp.Managed;
using CMakeWorkflow.Contracts.Workflows;

internal static class OfficialInterop
{
    internal static async Task CheckAsync(string cli, string oracle, string directory, WorkflowDocument expected,
        byte[] managedCanonical)
    {
        string fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        string schema = Path.Combine(fixtures, "workflow.capnp");
        string future = Path.Combine(fixtures, "future.capnp");
        string text = await File.ReadAllTextAsync(Path.Combine(fixtures, "fixture.capnp.txt"));
        byte[] original = await RunAsync(cli, Encoding.UTF8.GetBytes(text), "encode", schema, "Workflow");
        byte[] oracleBytes = await CanonicalizeAsync(oracle, directory, original, "canonicalize");
        Check(oracleBytes.AsSpan().SequenceEqual(managedCanonical), "Official C++ did not produce the same bytes.");
        Check(CapnpWire.Canonicalize(CapnpWire.Unframe(original)).AsSpan().SequenceEqual(managedCanonical),
            "The managed canonicalizer disagrees on the reference-encoded input.");
        EqualDocument(expected, WorkflowEncoding.Decode(CapnpWire.Unframe(original)));

        byte[] resegmented = await CanonicalizeAsync(oracle, directory, original, "resegment");
        VerifyResegmented(resegmented, expected, managedCanonical);

        byte[] managedFrame = CapnpWire.Frame(managedCanonical);
        byte[] verified = await CanonicalizeAsync(oracle, directory, managedFrame, "verify");
        Check(verified.AsSpan().SequenceEqual(managedCanonical), "Official C++ changed a verified canonical message.");
        byte[] officialText = await RunAsync(cli, managedFrame, "decode", schema, "Workflow");
        byte[] reencoded = await RunAsync(cli, officialText, "encode", schema, "Workflow");
        EqualDocument(expected, WorkflowEncoding.Decode(CapnpWire.Unframe(reencoded)));

        byte[] futureDefault = await RunAsync(cli, Encoding.UTF8.GetBytes(text), "encode", future, "FutureWorkflow");
        Check(CapnpWire.Canonicalize(CapnpWire.Unframe(futureDefault)).AsSpan().SequenceEqual(managedCanonical),
            "Default-valued future data and pointer fields changed canonical identity.");

        string extendedText = text.Replace("schemaVersion = 2,", "schemaVersion = 2, revision = 9, note = \"future\",",
                StringComparison.Ordinal)
            .Replace("id = \"debug\", buildDirectory", "id = \"debug\", extra = \"extra context\", buildDirectory",
                StringComparison.Ordinal);
        byte[] futurePopulated = await RunAsync(cli, Encoding.UTF8.GetBytes(extendedText), "encode", future, "FutureWorkflow");
        byte[] canonicalFuture = CapnpWire.Canonicalize(CapnpWire.Unframe(futurePopulated));
        byte[] oracleFuture = await CanonicalizeAsync(oracle, directory, CapnpWire.Frame(canonicalFuture), "verify");
        EqualDocument(expected, WorkflowEncoding.Decode(canonicalFuture));
        Check(!canonicalFuture.AsSpan().SequenceEqual(managedCanonical)
              && canonicalFuture.AsSpan().SequenceEqual(oracleFuture), "Unknown fields were lost in canonicalization.");
        string extendedOutput = Encoding.UTF8.GetString(await RunAsync(cli, CapnpWire.Frame(canonicalFuture),
            "decode", future, "FutureWorkflow"));
        Check(extendedOutput.Contains("extra context", StringComparison.Ordinal)
              && extendedOutput.Contains("revision = 9", StringComparison.Ordinal)
              && extendedOutput.Contains("note = \"future\"", StringComparison.Ordinal), "Future fields did not survive.");
        string oldOutput = Encoding.UTF8.GetString(await RunAsync(cli, managedFrame, "decode", future, "FutureWorkflow"));
        Check(oldOutput.Contains("revision = 0", StringComparison.Ordinal), "Future reader did not default old data.");
        await CheckNumericalAsync(cli, oracle, directory, fixtures);
        await CheckHistoricalAuthorityAsync(cli, fixtures);
    }

    private static async Task CheckNumericalAsync(string cli, string oracle, string directory, string fixtures)
    {
        string document = new('a', 64);
        string blob = new('b', 64);
        string raw = new('c', 64);
        string input = $$"""
            (version = 1, scheduleDocument = "{{document}}", scheduleBlob = "{{blob}}", observations = [
              (ordinal = 7, rawSha256 = "{{raw}}",
               timing = (timeUs = -0.0, maxUs = 1.7976931348623157e308, p99Us = 4.9406564584124654e-324, present = 2))
            ])
            """;
        string schema = Path.Combine(fixtures, "historicalNumerical.capnp");
        byte[] official = await RunAsync(cli, Encoding.UTF8.GetBytes(input), "encode", schema, "Batch");
        byte[] canonical = await CanonicalizeAsync(oracle, directory, official, "canonicalize-numerical");
        HistoricalNumericalBatch expected = new(document, blob, [new(7, raw, new(-0.0, double.MaxValue, null, double.Epsilon, null), null)]);
        byte[] encoded = expected.Encode();
        Check(CapnpWire.Unframe(encoded).SequenceEqual(canonical), "Historical numerical Float64 wire identity differs from official Cap’n Proto.");
        HistoricalTiming timing = HistoricalNumericalBatch.Decode(CapnpWire.Frame(canonical)).Observations.Single().Timing!;
        Check(double.IsNegative(timing.TimeUs) && timing.TimeUs == 0 && timing.P99Us == double.Epsilon &&
            timing.MaxUs == double.MaxValue && timing.MinUs is null, "Official numerical fixture lost signed zero, range or presence.");
        byte[] future = await RunAsync(cli, Encoding.UTF8.GetBytes(input.Replace("version = 1", "version = 2",
            StringComparison.Ordinal)), "encode", schema, "Batch");
        byte[] futureCanonical = await CanonicalizeAsync(oracle, directory, future, "canonicalize-numerical");
        try
        {
            _ = HistoricalNumericalBatch.Decode(CapnpWire.Frame(futureCanonical));
            throw new InvalidOperationException("Unsupported historical numerical schema version was accepted.");
        }
        catch (InvalidDataException) { }
    }

    private static async Task CheckHistoricalAuthorityAsync(string cli, string fixtures)
    {
        string a = new('a', 64);
        string b = new('b', 64);
        string c = new('c', 64);
        string d = new('d', 64);
        string e = new('e', 64);
        string f = new('f', 64);
        string one = new('1', 64);
        string two = new('2', 64);
        HistoricalDocumentReference schedule = new(a, b);
        HistoricalDocumentReference admissionId = new(c, d);
        HistoricalDocumentReference sealId = new(e, f);
        HistoricalDocumentReference resultId = new(one, two);
        string authority = Path.Combine(fixtures, "historicalAuthority.capnp");
        string scheduleText = $"(document = \"{a}\", blob = \"{b}\")";
        string admissionRef = $"(document = \"{c}\", blob = \"{d}\")";
        string sealRef = $"(document = \"{e}\", blob = \"{f}\")";

        HistoricalAdmissionEvidence admission = new(schedule, c, d, e, [new("fixture.cpp", f)], 123456, "fixture",
            "build", "mimalloc", false, true, ["cycles:u", "instructions:u", "branches:u", "branch-misses:u",
                "cache-references:u", "cache-misses:u", "page-faults"], "cycles:u", "dwarf,16384", "saved order");
        string admissionText = $$"""
            (version = 1, schedule = {{scheduleText}}, schedulePublicSha256 = "{{c}}",
             measurementSetSha256 = "{{d}}", sourceIdentity = "{{e}}", sourceFiles = [(path = "fixture.cpp", sha256 = "{{f}}")],
             startedUtcTicks = 123456, journalVersion = 2, sourceDescription = "fixture", buildDescription = "build",
             allocator = "mimalloc", frequencyLocked = true,
             counterEvents = ["cycles:u", "instructions:u", "branches:u", "branch-misses:u",
                              "cache-references:u", "cache-misses:u", "page-faults"],
             recordEvent = "cycles:u", callGraph = "dwarf,16384", ordering = "saved order")
            """;
        await VerifyFixtureAsync(authority, "Admission", admissionText, admission.Encode(),
            frame => HistoricalAdmissionEvidence.Decode(frame).Encode());

        HistoricalResultEvidence result = new(admissionId, sealId, "CPU", "compiler", "perf",
            [new("o3", true, new("build/o3-fp/bench", a)), new("o3", false, new("build/o3/bench", b))],
            "weighted", [new("fixture", true, 20000), new("fixture", false, 10000)], new("flags", "fp", "supplemental"));
        string resultText = $$"""
            (version = 1, admission = {{admissionRef}}, seal = {{sealRef}}, cpu = "CPU", compiler = "compiler", perf = "perf",
             executables = [(profile = "o3", file = (path = "build/o3/bench", sha256 = "{{b}}")),
                            (profile = "o3", framePointers = true, file = (path = "build/o3-fp/bench", sha256 = "{{a}}"))],
             samplingDescription = "weighted", periods = [(label = "fixture", period = 10000),
                                                          (label = "fixture", framePointers = true, period = 20000)],
             framePointers = (flags = "flags", callGraph = "fp", purpose = "supplemental"))
            """;
        await VerifyFixtureAsync(authority, "Result", resultText, result.Encode(),
            frame => HistoricalResultEvidence.Decode(frame).Encode());

        HistoricalCompletionEvidence completion = new(admissionId, schedule, sealId, resultId, a, b, 48000, 234567);
        string completionText = $$"""
            (version = 1, admission = {{admissionRef}}, schedule = {{scheduleText}}, seal = {{sealRef}},
             result = (document = "{{one}}", blob = "{{two}}"), journalSha256 = "{{a}}", measurementSetSha256 = "{{b}}",
             observationCount = 48000, finishedUtcTicks = 234567, status = succeeded)
            """;
        await VerifyFixtureAsync(authority, "Completion", completionText, completion.Encode(),
            frame => HistoricalCompletionEvidence.Decode(frame).Encode());

        HistoricalMeasurementSeal seal = new(a, b, c, d, [new(e, f, one, 128)], [0, 0]);
        string sealText = $$"""
            (version = 1, scheduleDocument = "{{a}}", scheduleBlob = "{{b}}", measurementSetSha256 = "{{c}}",
             journalSha256 = "{{d}}", expectedObservations = 2, batches = [(document = "{{e}}", blob = "{{f}}",
             canonical = "{{one}}", storedLength = 128)], ordinalBatchIndices = [0, 0])
            """;
        await VerifyFixtureAsync(Path.Combine(fixtures, "historicalSeal.capnp"), "Seal", sealText, seal.Encode(),
            frame => HistoricalMeasurementSeal.Decode(frame).Encode());

        string series = Path.Combine(fixtures, "historicalSeries.capnp");
        HistoricalSeriesAdmission seriesAdmission = new("/archive", "pcg64", "balanced-blocks", "block", 3, 5, 2, [42, 1337]);
        await VerifyFixtureAsync(series, "Admission", """
            (version = 1, sourceDirectory = "/archive", algorithm = "pcg64",
             strategy = "balanced-blocks", scope = "block", timingTrials = 3, statTrials = 5, jobs = 2,
             seeds = [42, 1337])
            """, seriesAdmission.Encode(), frame => HistoricalSeriesAdmission.Decode(frame).Encode());
        HistoricalSeriesCompletion seriesCompletion = new(admissionId, a, [new(42, sealId), new(1337, resultId)]);
        await VerifyFixtureAsync(series, "Completion", $$"""
            (version = 1, admissionDocument = "{{c}}", admissionBlob = "{{d}}", sourceIdentity = "{{a}}",
             children = [(seed = 42, document = "{{e}}", blob = "{{f}}"), (seed = 1337, document = "{{one}}", blob = "{{two}}")])
            """, seriesCompletion.Encode(), frame => HistoricalSeriesCompletion.Decode(frame).Encode());
        HistoricalMigrationEvidence migration = new(a, b.ToUpperInvariant(), c, admissionId, "/backup");
        await VerifyFixtureAsync(series, "Migration", $$"""
            (version = 1, approval = "{{a}}", sourceHash = "{{b.ToUpperInvariant()}}", legacyCompletion = "{{c}}",
             admissionDocument = "{{c}}", admissionBlob = "{{d}}", backup = "/backup")
            """, migration.Encode(), frame => HistoricalMigrationEvidence.Decode(frame).Encode());

        async Task VerifyFixtureAsync(string schema, string type, string text, byte[] managed, Func<byte[], byte[]> decode)
        {
            byte[] canonical = await RunAsync(cli, Encoding.UTF8.GetBytes(text), "convert", "text:canonical", schema, type);
            Check(CapnpWire.Unframe(managed).SequenceEqual(canonical), "Historical " + type + " differs from the official canonical frame.");
            Check(decode(CapnpWire.Frame(canonical)).AsSpan().SequenceEqual(managed), "Historical " + type + " decode changed canonical bytes.");
            byte[] future = await RunAsync(cli, Encoding.UTF8.GetBytes(text.Replace("version = 1", "version = 2",
                StringComparison.Ordinal)), "convert", "text:canonical", schema, type);
            try
            {
                _ = decode(CapnpWire.Frame(future));
                throw new InvalidOperationException("Accepted an unsupported historical " + type + " version.");
            }
            catch (InvalidDataException) { }
        }
    }

    private static void VerifyResegmented(byte[] frame, WorkflowDocument expected, byte[] managedCanonical)
    {
        MessageReader segmented = FrameCodec.Read(frame);
        Check(segmented.SegmentCount > 1, "The official workflow fixture was not resegmented.");
        EqualDocument(expected, WorkflowEncoding.Decode(segmented));
        Check(CanonicalMessage.CreateSegment(segmented).AsSpan().SequenceEqual(managedCanonical),
            "Resegmented workflow canonical identity changed.");
    }

    private static async Task<byte[]> CanonicalizeAsync(string oracle, string directory, byte[] frame, string mode)
    {
        string input = Path.Combine(directory, "interop-frame.bin");
        string output = Path.Combine(directory, "interop-canonical.bin");
        await File.WriteAllBytesAsync(input, frame);
        _ = await RunAsync(oracle, [], mode, input, output);
        return await File.ReadAllBytesAsync(output);
    }

    private static async Task<byte[]> RunAsync(string executable, byte[] input, params string[] arguments)
    {
        ProcessStartInfo start = new(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start oracle.");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using CancellationTokenRegistration terminate = timeout.Token.Register(() =>
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        });
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        Task<byte[]> read = ReadOutputAsync(process.StandardOutput.BaseStream, timeout.Token);
        await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
        process.StandardInput.Close();
        await Task.WhenAll(read, process.WaitForExitAsync(timeout.Token));
        string errorText = await error;
        Check(process.ExitCode == 0, $"{Path.GetFileName(executable)} returned {process.ExitCode}. {errorText}");
        return await read;
    }

    private static async Task<byte[]> ReadOutputAsync(Stream source, CancellationToken cancellationToken)
    {
        using MemoryStream output = new();
        await source.CopyToAsync(output, cancellationToken);
        return output.ToArray();
    }

    private static void EqualDocument(WorkflowDocument expected, WorkflowDocument actual) =>
        Check(JsonSerializer.Serialize(expected, WorkflowDefinitionJson.Default.WorkflowDocument)
              == JsonSerializer.Serialize(actual, WorkflowDefinitionJson.Default.WorkflowDocument),
            "Official and managed decoders disagree on workflow content.");

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
