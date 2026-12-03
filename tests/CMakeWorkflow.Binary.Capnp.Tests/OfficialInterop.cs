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
