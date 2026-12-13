using Capnp.Managed;
using Wire = Capnp.Generated.MutationEvidence;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>Immutable protocol-mutation admission; a null catalog digest is reserved for historical imports.</summary>
public sealed record MutationDefinitionEvidence(
    string SourceDirectory,
    string Suite,
    string Compiler,
    string Seed,
    int Cases,
    int Steps,
    int TimeoutSeconds,
    string? CatalogSha256)
{
    public byte[] Encode()
    {
        if (string.IsNullOrWhiteSpace(SourceDirectory) || string.IsNullOrWhiteSpace(Suite) || Suite == "queue" ||
            string.IsNullOrWhiteSpace(Compiler) || Seed is null || Cases is < 1 or > 100000 ||
            Steps is < 1 or > 100000 || TimeoutSeconds is < 1 or > 86400 ||
            (CatalogSha256 is not null && !MutationResultEvidence.IsDigest(CatalogSha256)))
        {
            throw new InvalidDataException("Invalid protocol mutation definition.");
        }

        MessageBuilder message = new(CapnpWire.Limits);
        Wire.Definition.Builder root = Wire.Definition.InitRoot(message);
        root.SetVersion(1);
        root.SetSourceDirectory(SourceDirectory);
        root.SetSuite(Suite);
        root.SetCompiler(Compiler);
        root.SetSeed(Seed);
        root.SetCases(Cases);
        root.SetSteps(Steps);
        root.SetTimeoutSeconds(TimeoutSeconds);
        root.SetCatalogSha256(CatalogSha256);
        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    public static MutationDefinitionEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Definition.Reader root = Wire.Definition.ReadRoot(FrameCodec.Read(frame, CapnpWire.Limits));
        MutationDefinitionEvidence value = new(root.DecodeSourceDirectory() ?? "", root.DecodeSuite() ?? "",
            root.DecodeCompiler() ?? "", root.DecodeSeed() ?? throw new InvalidDataException("Missing mutation seed."),
            root.Cases, root.Steps, root.TimeoutSeconds, root.DecodeCatalogSha256());
        return root.Version == 1 && frame.SequenceEqual(value.Encode())
            ? value
            : throw new InvalidDataException("Noncanonical protocol mutation definition.");
    }
}