using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;

namespace CMakeWorkflow.Campaigns.Mutation;

internal sealed class MutationObservations
{
    internal List<MutationBaselineEvidence> Baseline { get; } = [];
    internal List<MutationObservationEvidence> Mutants { get; } = [];

    internal byte[] Project(MutationDefinitionEvidence definition)
    {
        using MemoryStream bytes = new();
        using (Utf8JsonWriter writer = new(bytes, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("compiler", definition.Compiler);
            writer.WriteString("seed", definition.Seed);
            writer.WriteNumber("cases", definition.Cases);
            writer.WriteNumber("steps", definition.Steps);
            writer.WriteStartObject("baseline");
            foreach (MutationBaselineEvidence entry in Baseline)
            {
                writer.WriteStartObject(entry.Name);
                writer.WriteString("status", entry.Status);
                writer.WriteString("output", entry.Output);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteStartObject("mutants");
            foreach (MutationObservationEvidence entry in Mutants)
            {
                writer.WriteStartObject(entry.Name);
                writer.WriteString("status", entry.Status);
                writer.WriteString("model", entry.Model);
                writer.WriteString("source", entry.Source);
                writer.WriteNumber("seconds", entry.Seconds);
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