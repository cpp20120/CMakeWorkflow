using Capnp.Generated.ArtifactEvidence;
using Capnp.Managed;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>Terminal evidence for a campaign and the exact report supplied by its harness.</summary>
public sealed record CampaignTerminalEvidence(string Campaign, string Report, string ReportSha256,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt, string Status)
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

    /// <summary>Encodes a canonical completion document.</summary>
    public byte[] Encode()
    {
        if (string.IsNullOrWhiteSpace(Campaign) || string.IsNullOrWhiteSpace(Report) ||
            Path.GetFileName(Report) != Report || Report is "." or ".." ||
            ReportSha256.Length != 64 || !ReportSha256.All(Uri.IsHexDigit) ||
            FinishedAt < StartedAt || Status is not ("succeeded" or "failed" or "canceled") ||
            (FinalCorpusInventorySha256 is { } inventory && (Campaign != "fuzz" ||
                inventory.Length != 64 || !inventory.All(char.IsAsciiHexDigitLower))) ||
            (TrialJournal is null) != (TrialEvidenceSha256 is null) ||
            (TrialJournal is not null && (!Guid.TryParseExact(TrialJournal, "N", out Guid journal) ||
                journal.ToString("N") != TrialJournal || TrialEvidenceSha256 is not { Length: 64 } ||
                !TrialEvidenceSha256.All(Uri.IsHexDigit))))
        {
            throw new InvalidDataException("Invalid native campaign completion.");
        }

        MessageBuilder message = new(CapnpWire.ViewLimits);
        CampaignTerminal.Builder root = CampaignTerminal.InitRoot(message);
        root.SetFormatVersion(FinalCorpusInventorySha256 is not null ? (ushort)3 : TrialJournal is null ? (ushort)1 : (ushort)2);
        root.SetCampaign(Campaign);
        root.SetReport(Report);
        root.SetReportSha256(ReportSha256);
        root.SetStartedUtcTicks(StartedAt.UtcTicks);
        root.SetFinishedUtcTicks(FinishedAt.UtcTicks);
        root.SetStatus(Status);
        root.SetTrialJournal(TrialJournal);
        root.SetTrialEvidenceSha256(TrialEvidenceSha256);
        root.SetFinalCorpusInventorySha256(FinalCorpusInventorySha256);
        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    /// <summary>Verifies and decodes a canonical completion document, including historical version one.</summary>
    public static CampaignTerminalEvidence Decode(ReadOnlySpan<byte> frame)
    {
        CampaignTerminal.Reader root = CampaignTerminal.ReadRoot(FrameCodec.Read(frame, CapnpWire.ViewLimits));
        if (root.FormatVersion is not (1 or 2 or 3) || root.StartedUtcTicks < 0 || root.FinishedUtcTicks > DateTimeOffset.MaxValue.Ticks ||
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
            FinalCorpusInventorySha256 = root.DecodeFinalCorpusInventorySha256()
        };
        return frame.SequenceEqual(evidence.Encode())
            ? evidence : throw new InvalidDataException("Noncanonical campaign completion.");
    }
}
