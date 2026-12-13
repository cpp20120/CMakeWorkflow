using Capnp.Managed;
using Wire = Capnp.Generated.HistoricalSeal;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>Immutable identity of a numerical batch included in a measurement set.</summary>
public sealed record HistoricalSealedBatch(string Document, string Blob, string Canonical, long StoredLength);

/// <summary>Canonical description of a complete historical numerical measurement set.</summary>
public sealed record HistoricalMeasurementSeal(
    string ScheduleDocument,
    string ScheduleBlob,
    string MeasurementSetSha256,
    string JournalSha256,
    IReadOnlyList<HistoricalSealedBatch> Batches,
    IReadOnlyList<int> OrdinalBatchIndices)
{
    private static readonly MessageLimits SealLimits = CapnpWire.ViewLimits with { MaxListElements = 48_000 };

    public byte[] Encode()
    {
        if (!Digest(ScheduleDocument) || !Digest(ScheduleBlob) ||
            !HistoricalAuthorityCodec.ScheduleDigest(MeasurementSetSha256) ||
            !Digest(JournalSha256) || OrdinalBatchIndices.Count is < 1 or > 48_000 ||
            Batches.Count is < 1 || Batches.Count > OrdinalBatchIndices.Count)
        {
            throw new InvalidDataException("Invalid historical measurement seal identity or length.");
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (HistoricalSealedBatch batch in Batches)
        {
            if (!Digest(batch.Document) || !Digest(batch.Blob) || !Digest(batch.Canonical) ||
                batch.StoredLength is < 16 or > 16_777_224 || !ids.Add(batch.Document))
            {
                throw new InvalidDataException("Invalid or duplicated sealed batch descriptor.");
            }
        }

        // Batches are ordered by the first ordinal that references them. This
        // permits sparse batches while giving the set a unique representation.
        int next = 0;
        int[] counts = new int[Batches.Count];
        foreach (int index in OrdinalBatchIndices)
        {
            if (index < 0 || index >= Batches.Count || (counts[index] == 0 && index != next) ||
                counts[index] == HistoricalNumericalBatch.MaxObservations)
            {
                throw new InvalidDataException("Invalid historical seal ordinal references.");
            }

            if (counts[index]++ == 0)
            {
                next++;
            }
        }

        if (next != Batches.Count)
        {
            throw new InvalidDataException("Historical seal includes an unreferenced batch.");
        }

        MessageBuilder message = new(SealLimits);
        Wire.Seal.Builder root = Wire.Seal.InitRoot(message);
        root.SetVersion(1);
        root.SetScheduleDocument(ScheduleDocument);
        root.SetScheduleBlob(ScheduleBlob);
        root.SetMeasurementSetSha256(MeasurementSetSha256);
        root.SetJournalSha256(JournalSha256);
        root.SetExpectedObservations((uint)OrdinalBatchIndices.Count);
        Wire.Seal.BatchesListBuilder batches = root.InitBatches(Batches.Count);
        for (int i = 0; i < Batches.Count; i++)
        {
            HistoricalSealedBatch batch = Batches[i];
            batches[i].SetDocument(batch.Document);
            batches[i].SetBlob(batch.Blob);
            batches[i].SetCanonical(batch.Canonical);
            batches[i].SetStoredLength((ulong)batch.StoredLength);
        }

        Wire.Seal.OrdinalBatchIndicesListBuilder ordinals = root.InitOrdinalBatchIndices(OrdinalBatchIndices.Count);
        for (int i = 0; i < OrdinalBatchIndices.Count; i++)
        {
            ordinals.Set(i, (uint)OrdinalBatchIndices[i]);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    public static HistoricalMeasurementSeal Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Seal.Reader root = Wire.Seal.ReadRoot(FrameCodec.Read(frame, SealLimits));
        if (root.Version != 1 || root.ExpectedObservations != root.OrdinalBatchIndices.Count ||
            root.ExpectedObservations is < 1 or > 48_000 || root.Batches.Count > root.ExpectedObservations)
        {
            throw new InvalidDataException("Unsupported or invalid historical measurement seal.");
        }

        List<HistoricalSealedBatch> batches = new(root.Batches.Count);
        foreach (Wire.Batch.Reader batch in root.Batches)
        {
            if (batch.StoredLength > long.MaxValue)
            {
                throw new InvalidDataException("Invalid sealed batch length.");
            }

            batches.Add(new(batch.DecodeDocument() ?? "", batch.DecodeBlob() ?? "", batch.DecodeCanonical() ?? "",
                (long)batch.StoredLength));
        }

        List<int> ordinals = new(root.OrdinalBatchIndices.Count);
        foreach (uint index in root.OrdinalBatchIndices)
        {
            ordinals.Add(index <= int.MaxValue ? (int)index : -1);
        }

        HistoricalMeasurementSeal seal = new(root.DecodeScheduleDocument() ?? "", root.DecodeScheduleBlob() ?? "",
            root.DecodeMeasurementSetSha256() ?? "", root.DecodeJournalSha256() ?? "", batches.AsReadOnly(),
            ordinals.AsReadOnly());
        return frame.SequenceEqual(seal.Encode())
            ? seal
            : throw new InvalidDataException("Noncanonical historical measurement seal.");
    }

    private static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
}