using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;

namespace CMakeWorkflow.Campaigns.Mutation;

internal sealed class QueueMutationObservations
{
    internal List<QueueMutationObservationEvidence> Results { get; } = [];
    internal QueueMutationCompileFailureEvidence? CompileFailure { get; set; }

    internal static byte[] Project(QueueMutationDefinitionEvidence definition,
        IReadOnlyList<QueueMutationObservationEvidence> results,
        string newLine = "\n")
    {
        using MemoryStream bytes = new();
        using (Utf8JsonWriter writer = new(bytes, new JsonWriterOptions { Indented = true, NewLine = newLine }))
        {
            writer.WriteStartObject();
            writer.WriteString("compiler", definition.Compiler);
            writer.WriteString("seed", definition.Seed);
            writer.WriteNumber("cases", definition.Cases);
            writer.WriteNumber("steps", definition.Steps);
            writer.WriteStartObject("results");
            foreach (QueueMutationObservationEvidence entry in results)
            {
                writer.WriteStartObject(entry.Name);
                writer.WriteString("status", entry.Status);
                writer.WriteString("output", entry.Output);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        bytes.WriteByte((byte)'\n');
        return bytes.ToArray();
    }
}