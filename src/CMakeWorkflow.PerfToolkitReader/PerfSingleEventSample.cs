using System.Numerics;
using Microsoft.LinuxTracepoints.Decode;
using static Microsoft.LinuxTracepoints.Decode.PerfEventAttrSampleType;

namespace CMakeWorkflow.PerfToolkitReader;

// Linux omits PERF_SAMPLE_ID in ordinary single-event files. The Microsoft decoder
// exposes the descriptor and record bytes, but GetSampleEventInfo requires an ID.
internal static class PerfSingleEventSample
{
    private const PerfEventAttrSampleType FixedFields = IP | Tid | Time | Addr | StreamId | Cpu | Period;
    private const PerfEventAttrSampleType SupportedFields = FixedFields | Callchain | RegsUser | StackUser;

    internal static PerfEventDesc? FindDescriptor(IReadOnlyList<PerfEventDesc> descriptors)
    {
        if (descriptors.Count == 0)
        {
            return null;
        }

        PerfEventDesc candidate = descriptors[0];
        ref readonly PerfEventAttr attr = ref candidate.Attr;
        if (attr.SamplePeriod == 0 || (attr.SampleType & ~SupportedFields) != 0)
        {
            return null;
        }

        // The ATTR and EVENT_DESC sections can describe the same event twice.
        foreach (PerfEventDesc descriptor in descriptors)
        {
            ref readonly PerfEventAttr other = ref descriptor.Attr;
            if (other.Type != attr.Type || other.Config != attr.Config || other.SampleType != attr.SampleType
                || other.Options != attr.Options || other.SamplePeriod != attr.SamplePeriod
                || other.SampleRegsUser != attr.SampleRegsUser || other.SampleStackUser != attr.SampleStackUser
                || other.Config1 != attr.Config1 || other.Config2 != attr.Config2)
            {
                return null;
            }
        }

        return candidate;
    }

    internal static bool TryDecode(PerfDataFileReader reader, PerfEventDesc descriptor, PerfEventBytes record,
        out PerfSampleEventInfo sample)
    {
        sample = new()
        {
            EventDesc = descriptor,
            SessionInfo = reader.SessionInfo,
            BytesMemory = record.Memory,
            BytesSpan = record.Span
        };
        PerfEventAttrSampleType fields = sample.SampleType;
        ReadOnlySpan<byte> payload = record.Span[PerfEventHeader.SizeOfStruct..];
        int fixedSize = BitOperations.PopCount((ulong)(fields & FixedFields)) * sizeof(ulong);
        if (payload.Length < fixedSize)
        {
            return false;
        }

        PerfByteReader endian = reader.ByteReader;
        sample.IP = ReadIf(endian, fields, IP, ref payload);
        if (fields.HasFlag(Tid))
        {
            sample.Pid = endian.ReadU32(payload);
            sample.Tid = endian.ReadU32(payload[sizeof(uint)..]);
            payload = payload[sizeof(ulong)..];
        }

        sample.Time = ReadIf(endian, fields, Time, ref payload);
        sample.Addr = ReadIf(endian, fields, Addr, ref payload);
        sample.StreamId = ReadIf(endian, fields, StreamId, ref payload);
        if (fields.HasFlag(Cpu))
        {
            sample.Cpu = endian.ReadU32(payload);
            payload = payload[sizeof(ulong)..];
        }

        sample.Period = ReadIf(endian, fields, Period, ref payload);
        if (fields.HasFlag(Callchain))
        {
            if (payload.Length < sizeof(ulong) || endian.ReadU64(payload) >= (ulong)(payload.Length / sizeof(ulong)))
            {
                return false;
            }

            sample.CallchainStart = record.Span.Length - payload.Length;
            sample.CallchainLength = ((int)endian.ReadU64(payload) + 1) * sizeof(ulong);
            payload = payload[sample.CallchainLength..];
        }

        return CheckUnwindPayload(endian, descriptor, payload);
    }

    private static bool CheckUnwindPayload(PerfByteReader endian, PerfEventDesc desc, ReadOnlySpan<byte> bytes)
    {
        if (desc.Attr.SampleType.HasFlag(RegsUser))
        {
            if (bytes.Length < sizeof(ulong) || endian.ReadU64(bytes) > 2)
            {
                return false;
            }

            int registers = endian.ReadU64(bytes) == 0 ? 0 : BitOperations.PopCount(desc.Attr.SampleRegsUser);
            int size = (1 + registers) * sizeof(ulong);
            if (bytes.Length < size)
            {
                return false;
            }

            bytes = bytes[size..];
        }

        if (!desc.Attr.SampleType.HasFlag(StackUser))
        {
            return bytes.IsEmpty;
        }

        ulong stackSize = bytes.Length >= sizeof(ulong) ? endian.ReadU64(bytes) : ulong.MaxValue;
        return stackSize == 0 ? bytes.Length == sizeof(ulong)
            : bytes.Length >= 2 * sizeof(ulong) && stackSize == (ulong)(bytes.Length - (2 * sizeof(ulong)))
                && endian.ReadU64(bytes[^sizeof(ulong)..]) <= stackSize;
    }

    private static ulong ReadIf(PerfByteReader reader, PerfEventAttrSampleType fields, PerfEventAttrSampleType flag,
        ref ReadOnlySpan<byte> bytes)
    {
        if (!fields.HasFlag(flag))
        {
            return 0;
        }

        ulong value = reader.ReadU64(bytes);
        bytes = bytes[sizeof(ulong)..];
        return value;
    }
}
