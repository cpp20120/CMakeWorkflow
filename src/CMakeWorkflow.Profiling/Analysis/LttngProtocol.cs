namespace CMakeWorkflow.Profiling.Analysis;

internal static class LttngProtocol
{
    internal const string Command = "--ctf-v1";
    internal const string Capability = "ctf-v1";
    internal const int MaximumEventTypes = 2048;
    internal const int MaximumNameLength = 256;
    private const int Magic = 0x31465443;

    internal readonly record struct EventType(string Name, long Count, double PayloadBytes);

    internal sealed record Result(
        long Events,
        int EventTypes,
        bool DiscardObserved,
        long FirstNanoseconds,
        long LastNanoseconds,
        EventType[] Rows);

    internal static void Write(BinaryWriter writer, Result value)
    {
        writer.Write(Magic);
        writer.Write(value.Events);
        writer.Write(value.EventTypes);
        writer.Write(value.DiscardObserved);
        writer.Write(value.FirstNanoseconds);
        writer.Write(value.LastNanoseconds);
        writer.Write(value.Rows.Length);
        foreach (EventType row in value.Rows)
        {
            writer.Write(row.Name);
            writer.Write(row.Count);
            writer.Write(row.PayloadBytes);
        }
    }

    internal static Result Read(BinaryReader reader)
    {
        if (reader.BaseStream.Length > 3 * 1024 * 1024 || reader.ReadInt32() != Magic)
        {
            throw new InvalidDataException("Invalid LTTng worker response.");
        }

        long total = reader.ReadInt64();
        int types = reader.ReadInt32();
        bool loss = reader.ReadBoolean();
        long first = reader.ReadInt64();
        long last = reader.ReadInt64();
        int count = reader.ReadInt32();
        if (types <= 0 || total < types || count < 0 || count > Math.Min(types, MaximumEventTypes) || last < first)
        {
            throw new InvalidDataException("Invalid LTTng summary.");
        }

        EventType[] rows = new EventType[count];
        HashSet<string> names = new(StringComparer.Ordinal);
        long remaining = total;
        for (int i = 0; i < count; i++)
        {
            string name = reader.ReadString();
            long events = reader.ReadInt64();
            double payload = reader.ReadDouble();
            if (name.Length is 0 or > MaximumNameLength || !names.Add(name) || events <= 0 || events > remaining
                || !double.IsFinite(payload) || payload < 0)
            {
                throw new InvalidDataException("Invalid LTTng event type.");
            }

            remaining -= events;
            rows[i] = new(name, events, payload);
        }

        return reader.BaseStream.Position == reader.BaseStream.Length && (count < types || remaining == 0)
            ? new(total, types, loss, first, last, rows)
            : throw new InvalidDataException("Unexpected LTTng result length or count.");
    }
}