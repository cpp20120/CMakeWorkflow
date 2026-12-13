using System.Globalization;

namespace CMakeWorkflow.Host.Workflows;

// Binary payloads are base64-encoded by the existing JSON-RPC serializer.
public sealed record OperationArtifactListRequest(string OperationId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition =
        System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? CandidateOffset { get; init; }
}

public sealed record OperationArtifactChunkRequest(
    string OperationId,
    string ArtifactId,
    long Offset,
    int Count,
    long ExpectedSize,
    long ExpectedLastWriteUtcTicks)
{
    public string? ExpectedLastWriteUtcTicksText { get; init; }

    internal OperationArtifactChunkRequest NormalizeTimestamp() =>
        ExpectedLastWriteUtcTicksText is { } text
            ? this with { ExpectedLastWriteUtcTicks = ParseTimestamp(text) }
            : this;

    private long ParseTimestamp(string text)
    {
        return !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
               (ExpectedLastWriteUtcTicks != 0 && ExpectedLastWriteUtcTicks != ticks)
            ? throw new ArgumentException("Invalid artifact timestamp.")
            : ticks;
    }
}

public sealed record OperationArtifactInfo(
    string ArtifactId,
    string Kind,
    string? NodeId,
    string RelativePath,
    long Size,
    long LastWriteUtcTicks,
    string Sha256)
{
    public string LastWriteUtcTicksText => LastWriteUtcTicks.ToString(CultureInfo.InvariantCulture);
}

public sealed record OperationArtifactList(
    string OperationId,
    string ReportSha256,
    List<OperationArtifactInfo> Artifacts)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition =
        System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeReportDocumentId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition =
        System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeReportBlobId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition =
        System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? NextCandidateOffset { get; init; }
}

public sealed record OperationArtifactChunk(
    string ArtifactId,
    long Offset,
    long TotalSize,
    long LastWriteUtcTicks,
#pragma warning disable CA1819 // Preserve this existing array-valued SDK/DTO property and its serialization contract.
    byte[] Content
#pragma warning restore CA1819
    ,
    bool Eof)
{
    public string LastWriteUtcTicksText => LastWriteUtcTicks.ToString(CultureInfo.InvariantCulture);
}