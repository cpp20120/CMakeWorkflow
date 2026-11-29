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

    /// <summary>Encodes a canonical version-one completion document.</summary>
    public byte[] Encode()
    {
        if (string.IsNullOrWhiteSpace(Campaign) || string.IsNullOrWhiteSpace(Report) ||
            Path.GetFileName(Report) != Report || Report is "." or ".." ||
            ReportSha256.Length != 64 || !ReportSha256.All(Uri.IsHexDigit) ||
            FinishedAt < StartedAt || Status is not ("succeeded" or "failed" or "canceled"))
        {
            throw new InvalidDataException("Invalid native campaign completion.");
        }

        MessageBuilder message = new(CapnpWire.ViewLimits);
        CampaignTerminal.Builder root = CampaignTerminal.InitRoot(message);
        root.SetFormatVersion(1);
        root.SetCampaign(Campaign);
        root.SetReport(Report);
        root.SetReportSha256(ReportSha256);
        root.SetStartedUtcTicks(StartedAt.UtcTicks);
        root.SetFinishedUtcTicks(FinishedAt.UtcTicks);
        root.SetStatus(Status);
        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    /// <summary>Verifies and decodes a canonical version-one completion document.</summary>
    public static CampaignTerminalEvidence Decode(ReadOnlySpan<byte> frame)
    {
        CampaignTerminal.Reader root = CampaignTerminal.ReadRoot(FrameCodec.Read(frame, CapnpWire.ViewLimits));
        if (root.FormatVersion != 1 || root.StartedUtcTicks < 0 || root.FinishedUtcTicks > DateTimeOffset.MaxValue.Ticks ||
            root.FinishedUtcTicks < root.StartedUtcTicks)
        {
            throw new InvalidDataException("Unsupported native campaign completion.");
        }

        CampaignTerminalEvidence evidence = new(root.DecodeCampaign() ?? "", root.DecodeReport() ?? "",
            root.DecodeReportSha256() ?? "", new(root.StartedUtcTicks, TimeSpan.Zero),
            new(root.FinishedUtcTicks, TimeSpan.Zero), root.DecodeStatus() ?? "");
        return frame.SequenceEqual(evidence.Encode())
            ? evidence : throw new InvalidDataException("Noncanonical campaign completion.");
    }
}
