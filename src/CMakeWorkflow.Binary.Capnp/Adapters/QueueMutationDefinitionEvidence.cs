using Capnp.Managed;
using Wire = Capnp.Generated.QueueMutationEvidence;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>Queue mutation admission; source and catalog digests are absent only for historical imports.</summary>
public sealed record QueueMutationDefinitionEvidence(
    string SourceDirectory,
    string Compiler,
    string Seed,
    int Cases,
    int Steps,
    int TimeoutSeconds,
    string? CatalogSha256,
    string? SourceTextSha256)
{
    public byte[] Encode()
    {
        if (string.IsNullOrWhiteSpace(SourceDirectory) || string.IsNullOrWhiteSpace(Compiler) || Seed is null ||
            Cases is < 1 or > 100000 || Steps is < 1 or > 100000 || TimeoutSeconds is < 1 or > 86400 ||
            (CatalogSha256 is null) != (SourceTextSha256 is null) ||
            (CatalogSha256 is not null && (!MutationResultEvidence.IsDigest(CatalogSha256) ||
                                           !MutationResultEvidence.IsDigest(SourceTextSha256))))
        {
            throw new InvalidDataException("Invalid queue mutation definition.");
        }

        MessageBuilder message = new(CapnpWire.Limits);
        Wire.Definition.Builder root = Wire.Definition.InitRoot(message);
        root.SetVersion(1);
        root.SetCases(Cases);
        root.SetSteps(Steps);
        root.SetTimeoutSeconds(TimeoutSeconds);
        root.SetSourceDirectory(SourceDirectory);
        root.SetCompiler(Compiler);
        root.SetSeed(Seed);
        root.SetCatalogSha256(CatalogSha256);
        root.SetSourceTextSha256(SourceTextSha256);
        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    public static QueueMutationDefinitionEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Definition.Reader root = Wire.Definition.ReadRoot(FrameCodec.Read(frame, CapnpWire.Limits));
        QueueMutationDefinitionEvidence value = new(root.DecodeSourceDirectory() ?? "", root.DecodeCompiler() ?? "",
            root.DecodeSeed() ?? throw new InvalidDataException("Missing queue mutation seed."), root.Cases,
            root.Steps, root.TimeoutSeconds, root.DecodeCatalogSha256(), root.DecodeSourceTextSha256());
        return root.Version == 1 && frame.SequenceEqual(value.Encode())
            ? value
            : throw new InvalidDataException("Noncanonical queue mutation definition.");
    }
}