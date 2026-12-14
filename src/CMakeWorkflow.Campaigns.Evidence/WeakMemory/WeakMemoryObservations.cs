using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;

namespace CMakeWorkflow.Campaigns.WeakMemory;

internal sealed class WeakMemoryObservations
{
    internal string? RelacyRevision { get; set; }
    internal string? CompilerVersion { get; set; }
    internal Dictionary<string, string> Sources { get; } = new(StringComparer.Ordinal);
    internal List<WeakMemoryCheckEvidence> Checks { get; } = [];
    internal WeakMemoryBuildFailure? BuildFailure { get; set; }
    internal string? InfrastructureError { get; set; }

    internal bool HasEvidence => RelacyRevision is not null || CompilerVersion is not null || Sources.Count != 0 ||
                                 Checks.Count != 0 || BuildFailure is not null || InfrastructureError is not null;

    internal WeakMemoryResultEvidence Result(string trial, string definition, string status, string hash) =>
        new(trial, definition, status, hash, RelacyRevision, CompilerVersion,
            [.. Sources.Select(item => new WeakMemorySourceEvidence(item.Key, item.Value))], Checks, BuildFailure,
            InfrastructureError);

    internal byte[] Project(WeakMemoryDefinitionEvidence definition) => Project(definition,
        Result("", "", "", ""));

    internal static byte[] Project(WeakMemoryDefinitionEvidence definition, WeakMemoryResultEvidence result,
        string newLine = "\n")
    {
        using MemoryStream bytes = new();
        using (Utf8JsonWriter writer = new(bytes, new JsonWriterOptions { Indented = true, NewLine = newLine }))
        {
            writer.WriteStartObject();
            writer.WriteString("compiler", definition.Compiler);
            writer.WriteString("search", "per-check");
            writer.WriteNumber("execution_depth_limit", 200);
            writer.WriteStartObject("sources");
            foreach (WeakMemorySourceEvidence source in result.Sources)
            {
                writer.WriteString(source.Path, source.Sha256);
            }

            writer.WriteEndObject();
            writer.WriteStartObject("checks");
            foreach (WeakMemoryCheckEvidence check in result.Checks)
            {
                writer.WriteStartObject(check.Key);
                writer.WriteString("kind", check.Kind);
                writer.WriteBoolean("matched_expectation", check.MatchedExpectation);
                writer.WriteString("status", check.Status);
                writer.WriteStartArray("expected");
                foreach (string value in check.Expected)
                {
                    writer.WriteStringValue(value);
                }

                writer.WriteEndArray();
                writer.WriteNumber("exit_code", check.ExitCode);
                Optional(writer, "executions", check.Executions);
                writer.WriteString("search", check.Search);
                Optional(writer, "context_bound", check.ContextBound);
                Optional(writer, "execution_depth_limit", check.Depth);
                writer.WriteString("adapter", check.Adapter);
                writer.WriteString("output", check.Output);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            if (result.RelacyRevision is not null)
            {
                writer.WriteString("relacy_revision", result.RelacyRevision);
            }

            if (result.CompilerVersion is not null)
            {
                writer.WriteString("compiler_version", result.CompilerVersion);
            }

            if (result.BuildFailure is { } failure)
            {
                writer.WriteStartObject("build_error");
                writer.WriteString("variant", failure.Variant);
                writer.WriteString("output", failure.Output);
                writer.WriteBoolean("timed_out", failure.TimedOut);
                writer.WriteEndObject();
            }

            if (result.InfrastructureError is not null)
            {
                writer.WriteString("infrastructure_error", result.InfrastructureError);
            }

            writer.WriteEndObject();
        }

        bytes.WriteByte((byte)'\n');
        return bytes.ToArray();
    }

    private static void Optional(Utf8JsonWriter writer, string name, int? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }
}