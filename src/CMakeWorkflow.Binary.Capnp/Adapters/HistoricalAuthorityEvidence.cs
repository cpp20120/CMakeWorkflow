using Capnp.Managed;
using Wire = Capnp.Generated.HistoricalAuthority;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>A logical document and the exact framed blob required by a historical authority.</summary>
public sealed record HistoricalDocumentReference(string Document, string Blob);

/// <summary>Hash of a retained file at a portable relative path.</summary>
public sealed record HistoricalFileDigest(string Path, string Sha256);

/// <summary>Configuration fixed at historical admission. The schedule carries order, seed, CPUs and trial settings.</summary>
public sealed record HistoricalAdmissionEvidence(
    HistoricalDocumentReference Schedule,
    string SchedulePublicSha256,
    string MeasurementSetSha256,
    string SourceIdentity,
    IReadOnlyList<HistoricalFileDigest> SourceFiles,
    long StartedUtcTicks,
    string SourceDescription,
    string BuildDescription,
    string Allocator,
    bool PinThreads,
    bool FrequencyLocked,
    IReadOnlyList<string> CounterEvents,
    string RecordEvent,
    string CallGraph,
    string Ordering)
{
    internal static IReadOnlyList<string> PerfEvents { get; } =
        Array.AsReadOnly(Enum.GetValues<HistoricalCounterKind>().Select(HistoricalCounter.EventName).ToArray());

    public byte[] Encode()
    {
        if (!HistoricalAuthorityCodec.ScheduleDigest(SchedulePublicSha256) ||
            !HistoricalAuthorityCodec.ScheduleDigest(MeasurementSetSha256) ||
            !HistoricalAuthorityCodec.ScheduleDigest(SourceIdentity) ||
            !HistoricalAuthorityCodec.Timestamp(StartedUtcTicks) ||
            SourceFiles.Count is < 1 or > CapnpWire.MaxCollection ||
            !CounterEvents.SequenceEqual(PerfEvents, StringComparer.Ordinal))
        {
            throw new InvalidDataException("Invalid historical admission identity or configuration.");
        }

        MessageBuilder message = new(HistoricalAuthorityCodec.Limits);
        Wire.Admission.Builder root = Wire.Admission.InitRoot(message);
        root.SetVersion(1);
        root.SetJournalVersion(2);
        HistoricalAuthorityCodec.Write(root.InitSchedule(), Schedule);
        root.SetSchedulePublicSha256(SchedulePublicSha256);
        root.SetMeasurementSetSha256(MeasurementSetSha256);
        root.SetSourceIdentity(SourceIdentity);
        root.SetStartedUtcTicks(StartedUtcTicks);
        root.SetSourceDescription(HistoricalAuthorityCodec.Required(SourceDescription));
        root.SetBuildDescription(HistoricalAuthorityCodec.Required(BuildDescription));
        root.SetAllocator(HistoricalAuthorityCodec.Required(Allocator));
        root.SetPinThreads(PinThreads);
        root.SetFrequencyLocked(FrequencyLocked);
        root.SetRecordEvent(HistoricalAuthorityCodec.Required(RecordEvent));
        root.SetCallGraph(HistoricalAuthorityCodec.Required(CallGraph));
        root.SetOrdering(HistoricalAuthorityCodec.Required(Ordering));
        Wire.Admission.SourceFilesListBuilder files = root.InitSourceFiles(SourceFiles.Count);
        int index = 0;
        string? previous = null;
        foreach (HistoricalFileDigest file in SourceFiles.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            if (previous == file.Path)
            {
                throw new InvalidDataException("Duplicate historical source file.");
            }

            HistoricalAuthorityCodec.Write(files[index++], file);
            previous = file.Path;
        }

        Wire.Admission.CounterEventsListBuilder events = root.InitCounterEvents(CounterEvents.Count);
        for (int i = 0; i < events.Count; i++)
        {
            events.Set(i, CounterEvents[i]);
        }

        return HistoricalAuthorityCodec.Frame(message);
    }

    public static HistoricalAdmissionEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Admission.Reader root = Wire.Admission.ReadRoot(FrameCodec.Read(frame, HistoricalAuthorityCodec.Limits));
        if (root.Version != 1 || root.JournalVersion != 2)
        {
            throw new InvalidDataException("Unsupported historical admission or journal version.");
        }

        List<HistoricalFileDigest> sources = new(root.SourceFiles.Count);
        foreach (Wire.FileDigest.Reader file in root.SourceFiles)
        {
            sources.Add(HistoricalAuthorityCodec.Read(file));
        }

        List<string> events = new(root.CounterEvents.Count);
        for (int i = 0; i < root.CounterEvents.Count; i++)
        {
            events.Add(root.CounterEvents.Decode(i) ?? "");
        }

        HistoricalAdmissionEvidence result = new(HistoricalAuthorityCodec.Read(root.Schedule),
            root.DecodeSchedulePublicSha256() ?? "", root.DecodeMeasurementSetSha256() ?? "",
            root.DecodeSourceIdentity() ?? "",
            sources.AsReadOnly(), root.StartedUtcTicks, root.DecodeSourceDescription() ?? "",
            root.DecodeBuildDescription() ?? "",
            root.DecodeAllocator() ?? "", root.PinThreads, root.FrequencyLocked, events.AsReadOnly(),
            root.DecodeRecordEvent() ?? "", root.DecodeCallGraph() ?? "", root.DecodeOrdering() ?? "");
        HistoricalAuthorityCodec.Canonical(frame, result.Encode());
        return result;
    }
}

/// <summary>Executable produced for a scheduled profile or its diagnostic build.</summary>
public sealed record HistoricalExecutable(string Profile, bool FramePointers, HistoricalFileDigest File);

/// <summary>Recorded sampling period in events for a single profile, worker count and scenario.</summary>
public sealed record HistoricalSamplingPeriod(string Label, bool FramePointers, uint Period);

/// <summary>Configuration of the supplemental frame-pointer report.</summary>
public sealed record HistoricalFramePointers(string Flags, string CallGraph, string Purpose);

/// <summary>Post-execution historical provenance. Analytical rows are derived from the sealed observations.</summary>
public sealed record HistoricalResultEvidence(
    HistoricalDocumentReference Admission,
    HistoricalDocumentReference Seal,
    string Cpu,
    string Compiler,
    string Perf,
    IReadOnlyList<HistoricalExecutable> Executables,
    string SamplingDescription,
    IReadOnlyList<HistoricalSamplingPeriod> Periods,
    HistoricalFramePointers? FramePointers)
{
    public byte[] Encode()
    {
        if (Executables.Count is < 1 or > CapnpWire.MaxCollection || Periods.Count is < 1 or > CapnpWire.MaxCollection)
        {
            throw new InvalidDataException("Invalid historical result inventory length.");
        }

        MessageBuilder message = new(HistoricalAuthorityCodec.Limits);
        Wire.Result.Builder root = Wire.Result.InitRoot(message);
        root.SetVersion(1);
        HistoricalAuthorityCodec.Write(root.InitAdmission(), Admission);
        HistoricalAuthorityCodec.Write(root.InitSeal(), Seal);
        root.SetCpu(HistoricalAuthorityCodec.Required(Cpu));
        root.SetCompiler(HistoricalAuthorityCodec.Required(Compiler));
        root.SetPerf(HistoricalAuthorityCodec.Required(Perf));
        root.SetSamplingDescription(HistoricalAuthorityCodec.Required(SamplingDescription));
        if (FramePointers is { } pointers)
        {
            Wire.FramePointers.Builder flags = root.InitFramePointers();
            flags.SetFlags(HistoricalAuthorityCodec.Required(pointers.Flags));
            flags.SetCallGraph(HistoricalAuthorityCodec.Required(pointers.CallGraph));
            flags.SetPurpose(HistoricalAuthorityCodec.Required(pointers.Purpose));
        }

        Wire.Result.ExecutablesListBuilder executables = root.InitExecutables(Executables.Count);
        HashSet<(string, bool)> identities = [];
        HashSet<string> files = new(StringComparer.Ordinal);
        int index = 0;
        foreach (HistoricalExecutable binary in Executables.OrderBy(x => x.FramePointers)
                     .ThenBy(x => x.Profile, StringComparer.Ordinal))
        {
            if ((binary.FramePointers && FramePointers is null) ||
                !identities.Add((binary.Profile, binary.FramePointers)) ||
                !files.Add(binary.File.Path))
            {
                throw new InvalidDataException("Duplicate or unexpected historical executable.");
            }

            Wire.Executable.Builder row = executables[index++];
            row.SetProfile(HistoricalAuthorityCodec.Required(binary.Profile));
            row.SetFramePointers(binary.FramePointers);
            HistoricalAuthorityCodec.Write(row.InitFile(), binary.File);
        }

        Wire.Result.PeriodsListBuilder periods = root.InitPeriods(Periods.Count);
        identities.Clear();
        index = 0;
        foreach (HistoricalSamplingPeriod period in Periods.OrderBy(x => x.FramePointers)
                     .ThenBy(x => x.Label, StringComparer.Ordinal))
        {
            if (period.Period == 0 || (period.FramePointers && FramePointers is null) ||
                !identities.Add((period.Label, period.FramePointers)))
            {
                throw new InvalidDataException("Invalid or duplicate historical sampling period.");
            }

            Wire.SamplingPeriod.Builder row = periods[index++];
            row.SetLabel(HistoricalAuthorityCodec.Required(period.Label));
            row.SetFramePointers(period.FramePointers);
            row.SetPeriod(period.Period);
        }

        return HistoricalAuthorityCodec.Frame(message);
    }

    public static HistoricalResultEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Result.Reader root = Wire.Result.ReadRoot(FrameCodec.Read(frame, HistoricalAuthorityCodec.Limits));
        if (root.Version != 1)
        {
            throw new InvalidDataException("Unsupported historical result version.");
        }

        List<HistoricalExecutable> binaries = new(root.Executables.Count);
        foreach (Wire.Executable.Reader row in root.Executables)
        {
            binaries.Add(new(row.DecodeProfile() ?? "", row.FramePointers, HistoricalAuthorityCodec.Read(row.File)));
        }

        List<HistoricalSamplingPeriod> periods = new(root.Periods.Count);
        foreach (Wire.SamplingPeriod.Reader row in root.Periods)
        {
            periods.Add(new(row.DecodeLabel() ?? "", row.FramePointers, row.Period));
        }

        HistoricalFramePointers? pointers = root.HasFramePointers
            ? new(root.FramePointers.DecodeFlags() ?? "",
                root.FramePointers.DecodeCallGraph() ?? "", root.FramePointers.DecodePurpose() ?? "")
            : null;
        HistoricalResultEvidence result = new(HistoricalAuthorityCodec.Read(root.Admission),
            HistoricalAuthorityCodec.Read(root.Seal),
            root.DecodeCpu() ?? "", root.DecodeCompiler() ?? "", root.DecodePerf() ?? "", binaries.AsReadOnly(),
            root.DecodeSamplingDescription() ?? "", periods.AsReadOnly(), pointers);
        HistoricalAuthorityCodec.Canonical(frame, result.Encode());
        return result;
    }
}

/// <summary>Successful completion of a verified, complete historical measurement set.</summary>
public sealed record HistoricalCompletionEvidence(
    HistoricalDocumentReference Admission,
    HistoricalDocumentReference Schedule,
    HistoricalDocumentReference Seal,
    HistoricalDocumentReference Result,
    string JournalSha256,
    string MeasurementSetSha256,
    int ObservationCount,
    long FinishedUtcTicks)
{
    public byte[] Encode()
    {
        if (!HistoricalAuthorityCodec.Digest(JournalSha256) ||
            !HistoricalAuthorityCodec.ScheduleDigest(MeasurementSetSha256) ||
            ObservationCount is < 1 or > 48_000 || !HistoricalAuthorityCodec.Timestamp(FinishedUtcTicks))
        {
            throw new InvalidDataException("Invalid historical completion identity or count.");
        }

        MessageBuilder message = new(HistoricalAuthorityCodec.Limits);
        Wire.Completion.Builder root = Wire.Completion.InitRoot(message);
        root.SetVersion(1);
        root.SetStatus(Wire.TerminalStatus.Succeeded);
        HistoricalAuthorityCodec.Write(root.InitAdmission(), Admission);
        HistoricalAuthorityCodec.Write(root.InitSchedule(), Schedule);
        HistoricalAuthorityCodec.Write(root.InitSeal(), Seal);
        HistoricalAuthorityCodec.Write(root.InitResult(), Result);
        root.SetJournalSha256(JournalSha256);
        root.SetMeasurementSetSha256(MeasurementSetSha256);
        root.SetObservationCount((uint)ObservationCount);
        root.SetFinishedUtcTicks(FinishedUtcTicks);
        return HistoricalAuthorityCodec.Frame(message);
    }

    public static HistoricalCompletionEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Completion.Reader root = Wire.Completion.ReadRoot(FrameCodec.Read(frame, HistoricalAuthorityCodec.Limits));
        if (root.Version != 1 || root.Status != Wire.TerminalStatus.Succeeded || root.ObservationCount > 48_000)
        {
            throw new InvalidDataException("Unsupported historical completion version, status or count.");
        }

        HistoricalCompletionEvidence result = new(HistoricalAuthorityCodec.Read(root.Admission),
            HistoricalAuthorityCodec.Read(root.Schedule),
            HistoricalAuthorityCodec.Read(root.Seal), HistoricalAuthorityCodec.Read(root.Result),
            root.DecodeJournalSha256() ?? "",
            root.DecodeMeasurementSetSha256() ?? "", (int)root.ObservationCount, root.FinishedUtcTicks);
        HistoricalAuthorityCodec.Canonical(frame, result.Encode());
        return result;
    }
}

internal static class HistoricalAuthorityCodec
{
    internal static MessageLimits Limits { get; } = CapnpWire.ViewLimits with { MaxTextBytes = 256 * 1024 };

    internal static byte[] Frame(MessageBuilder message) =>
        CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));

    internal static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    internal static bool ScheduleDigest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    internal static bool Timestamp(long ticks) => ticks > 0 && ticks <= DateTimeOffset.MaxValue.Ticks;

    internal static string Required(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Contains('\0', StringComparison.Ordinal)
            ? value
            : throw new InvalidDataException("Missing or invalid historical evidence text.");

    internal static void Canonical(ReadOnlySpan<byte> frame, byte[] encoded)
    {
        if (!frame.SequenceEqual(encoded))
        {
            throw new InvalidDataException("Noncanonical historical authority document.");
        }
    }

    internal static void Write(Wire.Reference.Builder row, HistoricalDocumentReference reference)
    {
        if (!Digest(reference.Document) || !Digest(reference.Blob))
        {
            throw new InvalidDataException("Invalid historical document reference.");
        }

        row.SetDocument(reference.Document);
        row.SetBlob(reference.Blob);
    }

    internal static HistoricalDocumentReference Read(Wire.Reference.Reader row) =>
        new(row.DecodeDocument() ?? "", row.DecodeBlob() ?? "");

    internal static void Write(Wire.FileDigest.Builder row, HistoricalFileDigest file)
    {
        if (!Digest(file.Sha256) || file.Path.Length > 4096 || file.Path.IndexOfAny(['\\', ':', '\0']) >= 0 ||
            file.Path.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new InvalidDataException("Invalid historical file reference.");
        }

        row.SetPath(file.Path);
        row.SetSha256(file.Sha256);
    }

    internal static HistoricalFileDigest Read(Wire.FileDigest.Reader row) =>
        new(row.DecodePath() ?? "", row.DecodeSha256() ?? "");
}