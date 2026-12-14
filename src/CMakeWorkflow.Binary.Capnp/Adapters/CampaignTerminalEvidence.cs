using Capnp.Generated.ArtifactEvidence;
using Capnp.Managed;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>Terminal evidence for a campaign and the exact report supplied by its harness.</summary>
public sealed record CampaignTerminalEvidence(
    string Campaign,
    string Report,
    string ReportSha256,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string Status)
{
    /// <summary>Directory fence for campaign completion evidence.</summary>
    public const string DirectoryName = "campaign.native";

    /// <summary>Authoritative completion document within the fenced directory.</summary>
    public const string FileName = "completion.capnp";

    /// <summary>Unique trial journal directory under the native campaign namespace.</summary>
    public string? TrialJournal { get; init; }

    /// <summary>Digest of the admitted definition and ordered trial evidence.</summary>
    public string? TrialEvidenceSha256 { get; init; }

    /// <summary>Exact digest of the canonical typed corpus inventory in a newly completed fuzz run.</summary>
    public string? FinalCorpusInventorySha256 { get; init; }

    public string? ResultDocumentId { get; init; }
    public string? ResultBlobId { get; init; }
    public string? FinalCorpusDocumentId { get; init; }
    public string? HistoricalTerminalSha256 { get; init; }
    public string? DefinitionDocumentId { get; init; }
    public string? DefinitionBlobId { get; init; }

    /// <summary>Version-six queue mutation subtype; the public campaign name remains mutation.</summary>
    public bool IsQueueMutation { get; init; }

    /// <summary>Version-eight fuzz completion retains corpus payloads in the indexed CAS.</summary>
    public bool IsIndexedFuzzCorpus { get; init; }

    private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    /// <summary>Encodes a canonical completion document.</summary>
    public byte[] Encode()
    {
        if (string.IsNullOrWhiteSpace(Campaign) || string.IsNullOrWhiteSpace(Report) ||
            Path.GetFileName(Report) != Report || Report is "." or ".." ||
            ReportSha256.Length != 64 || !ReportSha256.All(Uri.IsHexDigit) ||
            FinishedAt < StartedAt || Status is not ("succeeded" or "failed" or "canceled") ||
            (FinalCorpusInventorySha256 is { } inventory && (Campaign != "fuzz" ||
                                                             inventory.Length != 64 ||
                                                             !inventory.All(char.IsAsciiHexDigitLower))) ||
            (ResultDocumentId is null) != (ResultBlobId is null) ||
            (IsQueueMutation && (Campaign != "mutation" || ResultDocumentId is null)) ||
            (IsIndexedFuzzCorpus &&
             (Campaign != "fuzz" || FinalCorpusDocumentId is null || FinalCorpusInventorySha256 is null)) ||
            (ResultDocumentId is not null && (Campaign is not ("fuzz" or "mutation" or "weak-memory") ||
                                              !Digest(ResultDocumentId) || !Digest(ResultBlobId) ||
                                              (FinalCorpusInventorySha256 is null) !=
                                              (FinalCorpusDocumentId is null))) ||
            (Campaign is "mutation" or "weak-memory" && ResultDocumentId is not null && (DefinitionDocumentId is null ||
                TrialJournal is null ||
                FinalCorpusInventorySha256 is not null || FinalCorpusDocumentId is not null)) ||
            (FinalCorpusDocumentId is not null && (ResultDocumentId is null || !Digest(FinalCorpusDocumentId))) ||
            (HistoricalTerminalSha256 is not null && (ResultDocumentId is null || !Digest(HistoricalTerminalSha256))) ||
            (DefinitionDocumentId is null) != (DefinitionBlobId is null) ||
            (DefinitionDocumentId is not null && (ResultDocumentId is null || TrialJournal is null ||
                                                  !Digest(DefinitionDocumentId) || !Digest(DefinitionBlobId))) ||
            (TrialJournal is null) != (TrialEvidenceSha256 is null) ||
            (TrialJournal is not null && (!Guid.TryParseExact(TrialJournal, "N", out Guid journal) ||
                                          journal.ToString("N") != TrialJournal || TrialEvidenceSha256 is not
                                          { Length: 64 } ||
                                          !TrialEvidenceSha256.All(Uri.IsHexDigit))))
        {
            throw new InvalidDataException("Invalid native campaign completion.");
        }

        MessageBuilder message = new(CapnpWire.ViewLimits);
        CampaignTerminal.Builder root = CampaignTerminal.InitRoot(message);
        root.SetFormatVersion(IsIndexedFuzzCorpus
            ? (ushort)8
            :
            IsQueueMutation
                ? (ushort)6
                :
                ResultDocumentId is not null
                    ?
                    (Campaign == "weak-memory" ? (ushort)7 : Campaign == "mutation" ? (ushort)5 : (ushort)4)
                    :
                    FinalCorpusInventorySha256 is not null
                        ? (ushort)3
                        : TrialJournal is null
                            ? (ushort)1
                            : (ushort)2);
        root.SetCampaign(Campaign);
        root.SetReport(Report);
        root.SetReportSha256(ReportSha256);
        root.SetStartedUtcTicks(StartedAt.UtcTicks);
        root.SetFinishedUtcTicks(FinishedAt.UtcTicks);
        root.SetStatus(Status);
        root.SetTrialJournal(TrialJournal);
        root.SetTrialEvidenceSha256(TrialEvidenceSha256);
        root.SetFinalCorpusInventorySha256(FinalCorpusInventorySha256);
        root.SetResultDocumentId(ResultDocumentId);
        root.SetResultBlobId(ResultBlobId);
        root.SetFinalCorpusDocumentId(FinalCorpusDocumentId);
        root.SetHistoricalTerminalSha256(HistoricalTerminalSha256);
        root.SetDefinitionDocumentId(DefinitionDocumentId);
        root.SetDefinitionBlobId(DefinitionBlobId);
        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    /// <summary>Verifies and decodes a canonical completion document, including historical version one.</summary>
    public static CampaignTerminalEvidence Decode(ReadOnlySpan<byte> frame)
    {
        CampaignTerminal.Reader root = CampaignTerminal.ReadRoot(FrameCodec.Read(frame, CapnpWire.ViewLimits));
        if (root.FormatVersion is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8) || root.StartedUtcTicks < 0 ||
            root.FinishedUtcTicks > DateTimeOffset.MaxValue.Ticks ||
            root.FinishedUtcTicks < root.StartedUtcTicks)
        {
            throw new InvalidDataException("Unsupported native campaign completion.");
        }

        CampaignTerminalEvidence evidence = new(root.DecodeCampaign() ?? "", root.DecodeReport() ?? "",
            root.DecodeReportSha256() ?? "", new(root.StartedUtcTicks, TimeSpan.Zero),
            new(root.FinishedUtcTicks, TimeSpan.Zero), root.DecodeStatus() ?? "")
        {
            TrialJournal = root.DecodeTrialJournal(),
            TrialEvidenceSha256 = root.DecodeTrialEvidenceSha256(),
            FinalCorpusInventorySha256 = root.DecodeFinalCorpusInventorySha256(),
            ResultDocumentId = root.DecodeResultDocumentId(),
            ResultBlobId = root.DecodeResultBlobId(),
            FinalCorpusDocumentId = root.DecodeFinalCorpusDocumentId(),
            HistoricalTerminalSha256 = root.DecodeHistoricalTerminalSha256(),
            DefinitionDocumentId = root.DecodeDefinitionDocumentId(),
            DefinitionBlobId = root.DecodeDefinitionBlobId(),
            IsQueueMutation = root.FormatVersion == 6,
            IsIndexedFuzzCorpus = root.FormatVersion == 8
        };
        return frame.SequenceEqual(evidence.Encode())
            ? evidence
            : throw new InvalidDataException("Noncanonical campaign completion.");
    }
}