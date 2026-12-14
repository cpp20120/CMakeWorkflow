using System.Text;

namespace CMakeWorkflow.Profiling.Analysis;

// Private, transient worker handoff. The publish layout shares this codec as source,
// so neither project needs a reference to the other or a durable schema change.
internal static class TraceProcessingProtocol
{
    internal const string Command = "--traceprocessing-cpu-v1";
    internal const string Capability = "traceprocessing-cpu-v1";
    internal const string EngineVersion = "1.12.10";
    internal const int MaximumSamples = 50_000;
    internal const int MaximumFrames = 96;
    internal const long MaximumBytes = 32 * 1024 * 1024;
    private const int Magic = 0x31505443; // CTP1
    private const int MaximumTextCharacters = 512;

    internal enum Availability : byte
    {
        Available,
        MissingSamples,
        TargetNotFound,
        AmbiguousTarget
    }

    internal readonly record struct Header(
        Availability Status,
        long LostEvents,
        long LostBuffers,
        int SampleGaps,
        long TraceStartUtcTicks,
        long TraceEndUtcTicks,
        long ProcessStartUtcTicks,
        long ProcessEndUtcTicks,
        string ImageName);

    internal readonly record struct Frame(long Address, string? Module);

    internal readonly record struct Sample(
        long UtcTicks,
        long TraceNanoseconds,
        int ThreadId,
        long ThreadStartUtcTicks,
        long ThreadEndUtcTicks,
        int Cpu,
        long InstructionPointer,
        string? Module,
        int TruncatedFrames,
        IReadOnlyList<Frame> Frames);

    internal static void WriteHeader(BinaryWriter writer, Header header)
    {
        writer.Write(Magic);
        writer.Write((byte)header.Status);
        writer.Write(header.LostEvents);
        writer.Write(header.LostBuffers);
        writer.Write(header.SampleGaps);
        writer.Write(header.TraceStartUtcTicks);
        writer.Write(header.TraceEndUtcTicks);
        writer.Write(header.ProcessStartUtcTicks);
        writer.Write(header.ProcessEndUtcTicks);
        WriteText(writer, header.ImageName);
    }

    internal static Header ReadHeader(BinaryReader reader, long additionalBytes = 0)
    {
        if (reader.BaseStream.Length > (MaximumBytes + additionalBytes) || reader.ReadInt32() != Magic)
        {
            throw new InvalidDataException("Invalid TraceProcessing v1 response header.");
        }

        Availability status = (Availability)reader.ReadByte();
        long events = reader.ReadInt64();
        long buffers = reader.ReadInt64();
        int gaps = reader.ReadInt32();
        return Enum.IsDefined(status) && events >= 0 && buffers >= 0 && gaps >= 0
            ? new(status, events, buffers, gaps, reader.ReadInt64(), reader.ReadInt64(),
                reader.ReadInt64(), reader.ReadInt64(), ReadText(reader))
            : throw new InvalidDataException("Invalid TraceProcessing trace quality.");
    }

    internal static void WriteSample(BinaryWriter writer, Sample sample)
    {
        writer.Write(sample.UtcTicks);
        writer.Write(sample.TraceNanoseconds);
        writer.Write(sample.ThreadId);
        writer.Write(sample.ThreadStartUtcTicks);
        writer.Write(sample.ThreadEndUtcTicks);
        writer.Write(sample.Cpu);
        writer.Write(sample.InstructionPointer);
        WriteText(writer, sample.Module);
        writer.Write(sample.TruncatedFrames);
        writer.Write((byte)sample.Frames.Count);
        foreach (Frame frame in sample.Frames)
        {
            writer.Write(frame.Address);
            WriteText(writer, frame.Module);
        }
    }

    internal static Sample ReadSample(BinaryReader reader)
    {
        long utc = reader.ReadInt64();
        long time = reader.ReadInt64();
        int thread = reader.ReadInt32();
        long start = reader.ReadInt64();
        long end = reader.ReadInt64();
        int cpu = reader.ReadInt32();
        long ip = reader.ReadInt64();
        string module = ReadText(reader);
        int truncated = reader.ReadInt32();
        int count = reader.ReadByte();
        if (count > MaximumFrames || truncated < 0)
        {
            throw new InvalidDataException("Invalid TraceProcessing frame count.");
        }

        Frame[] frames = new Frame[count];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = new(reader.ReadInt64(), ReadText(reader));
        }

        return new(utc, time, thread, start, end, cpu, ip, module, truncated, frames);
    }

    private static void WriteText(BinaryWriter writer, string? value)
    {
        value ??= "";
        writer.Write(value[..Math.Min(value.Length, MaximumTextCharacters)]);
    }

    private static string ReadText(BinaryReader reader)
    {
        int length = reader.Read7BitEncodedInt();
        if (length is < 0 or > MaximumTextCharacters * 3)
        {
            throw new InvalidDataException("Invalid TraceProcessing text length.");
        }

        byte[] bytes = reader.ReadBytes(length);
        return bytes.Length == length
            ? Encoding.UTF8.GetString(bytes)
            : throw new EndOfStreamException("Truncated TraceProcessing text.");
    }
}