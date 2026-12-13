using System.Globalization;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Campaigns.WeakMemory;

internal static class WeakMemoryHistoricalReport
{
    internal static (EncodedDocument Definition, EncodedDocument Result) Convert(Dictionary<string, string?> options,
        CampaignTerminalEvidence terminal, string trial, byte[] report)
    {
        if (!options.TryGetValue("mutant", out string? mutant) || !int.TryParse(Required(options, "timeoutSeconds"),
                NumberStyles.None,
                CultureInfo.InvariantCulture, out int timeout))
        {
            throw new InvalidDataException("Invalid historical weak-memory admission.");
        }

        WeakMemoryDefinitionEvidence definition = new(Required(options, "source"), Required(options, "protocol"),
            Required(options, "relacy"), Required(options, "compiler"), timeout, mutant, []);
        EncodedDocument admitted =
            WorkflowDocuments.ImportCampaignEvidence(definition.Encode(), DocumentCodec.WeakMemoryDefinitionCapnp);
        using JsonDocument document = JsonDocument.Parse(report);
        JsonElement root = document.RootElement;
        RequireFields(root, ["compiler", "search", "execution_depth_limit", "sources", "checks"],
            ["relacy_revision", "compiler_version", "build_error", "infrastructure_error"]);
        if (Text(root, "compiler") != definition.Compiler || Text(root, "search") != "per-check" ||
            root.GetProperty("execution_depth_limit").GetInt32() != 200)
        {
            throw new InvalidDataException("Historical weak-memory policy differs from admitted options.");
        }

        WeakMemoryObservations observations = new()
        {
            RelacyRevision = OptionalText(root, "relacy_revision"),
            CompilerVersion = OptionalText(root, "compiler_version"),
            InfrastructureError = OptionalText(root, "infrastructure_error")
        };
        foreach (JsonProperty property in root.GetProperty("sources").EnumerateObject())
        {
            if (!observations.Sources.TryAdd(property.Name, property.Value.GetString() ?? ""))
            {
                throw new InvalidDataException("Duplicate historical weak-memory source.");
            }
        }

        foreach (JsonProperty property in root.GetProperty("checks").EnumerateObject())
        {
            JsonElement value = property.Value;
            RequireFields(value, [
                "kind", "matched_expectation", "status", "expected", "exit_code", "executions", "search",
                "context_bound", "execution_depth_limit", "adapter", "output"
            ], []);
            string[] expected =
            [
                .. value.GetProperty("expected").EnumerateArray().Select(item => item.GetString() ??
                    throw new InvalidDataException("Missing historical weak-memory expectation."))
            ];
            observations.Checks.Add(new(property.Name, Text(value, "kind"),
                value.GetProperty("matched_expectation").GetBoolean(),
                Text(value, "status"), expected, value.GetProperty("exit_code").GetInt32(),
                OptionalInt(value, "executions"),
                value.GetProperty("search").GetString(), OptionalInt(value, "context_bound"),
                OptionalInt(value, "execution_depth_limit"),
                Text(value, "adapter"), Text(value, "output"), null));
        }

        if (root.TryGetProperty("build_error", out JsonElement failure))
        {
            RequireFields(failure, ["variant", "output", "timed_out"], []);
            observations.BuildFailure = new(Text(failure, "variant"), Text(failure, "output"),
                failure.GetProperty("timed_out").GetBoolean());
        }

        WeakMemoryResultEvidence result =
            observations.Result(trial, admitted.Descriptor.Id.Value, terminal.Status, terminal.ReportSha256);
        WeakMemoryNativeDocuments.VerifySelection(definition, result);
        return (admitted,
            WorkflowDocuments.ImportCampaignEvidence(result.Encode(), DocumentCodec.WeakMemoryResultCapnp));
    }

    private static string Required(Dictionary<string, string?> options, string key) =>
        options.GetValueOrDefault(key) ??
        throw new InvalidDataException("Missing historical weak-memory option: " + key);

    private static string Text(JsonElement value, string name) => value.GetProperty(name).GetString() ??
                                                                  throw new InvalidDataException(
                                                                      "Missing historical weak-memory text: " + name);

    private static string? OptionalText(JsonElement value, string name) =>
        value.TryGetProperty(name, out JsonElement item)
            ? item.GetString()
            : null;

    private static int? OptionalInt(JsonElement value, string name) =>
        value.GetProperty(name) is { ValueKind: JsonValueKind.Null }
            ? null
            : value.GetProperty(name).GetInt32();

    private static void RequireFields(JsonElement value, ReadOnlySpan<string> required, ReadOnlySpan<string> optional)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (JsonProperty field in value.EnumerateObject())
        {
            if (!names.Add(field.Name) || (!required.Contains(field.Name) && !optional.Contains(field.Name)))
            {
                throw new InvalidDataException("Unexpected historical weak-memory field: " + field.Name);
            }
        }

        foreach (string field in required)
        {
            if (!names.Contains(field))
            {
                throw new InvalidDataException("Missing historical weak-memory field: " + field);
            }
        }
    }
}