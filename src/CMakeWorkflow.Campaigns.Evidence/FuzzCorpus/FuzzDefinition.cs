using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.FuzzResult;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

internal sealed record FuzzDefinition(
    string BuildDirectory,
    string SourceDirectory,
    string Layer,
    string Backend,
    string? RequestedBackend,
    string SourceCorpus,
    bool ExplicitCorpus,
    string? Configuration,
    string Target,
    int DurationSeconds,
    int InputTimeoutSeconds,
    int MaxLength,
    bool ReplayOnly)
{
    internal byte[] Encode()
    {
        if (string.IsNullOrWhiteSpace(BuildDirectory) || string.IsNullOrWhiteSpace(SourceDirectory) ||
            string.IsNullOrWhiteSpace(Layer) || Backend is not ("libfuzzer" or "aflpp" or "honggfuzz") ||
            (RequestedBackend is not null && RequestedBackend != Backend) ||
            string.IsNullOrWhiteSpace(SourceCorpus) || string.IsNullOrWhiteSpace(Target) ||
            DurationSeconds < 1 || InputTimeoutSeconds < 1 || MaxLength < 1)
        {
            throw new InvalidDataException("Invalid admitted fuzz definition.");
        }

        MessageBuilder message = new(MessageLimits.Default);
        Wire.Definition.Builder root = Wire.Definition.InitRoot(message);
        root.SetVersion(1);
        root.SetBuildDirectory(BuildDirectory);
        root.SetSourceDirectory(SourceDirectory);
        root.SetLayer(Layer);
        root.SetBackend(Backend);
        root.SetRequestedBackend(RequestedBackend);
        root.SetSourceCorpus(SourceCorpus);
        root.SetExplicitCorpus(ExplicitCorpus);
        root.SetConfiguration(Configuration);
        root.SetTarget(Target);
        root.SetDurationSeconds(DurationSeconds);
        root.SetInputTimeoutSeconds(InputTimeoutSeconds);
        root.SetMaxLength(MaxLength);
        root.SetReplayOnly(ReplayOnly);
        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    internal static FuzzDefinition Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Definition.Reader root = Wire.Definition.ReadRoot(FrameCodec.Read(frame, MessageLimits.Default));
        FuzzDefinition definition = new(root.DecodeBuildDirectory() ?? "", root.DecodeSourceDirectory() ?? "",
            root.DecodeLayer() ?? "", root.DecodeBackend() ?? "", root.DecodeRequestedBackend(),
            root.DecodeSourceCorpus() ?? "", root.ExplicitCorpus, root.DecodeConfiguration(), root.DecodeTarget() ?? "",
            root.DurationSeconds, root.InputTimeoutSeconds, root.MaxLength, root.ReplayOnly);
        return root.Version == 1 && frame.SequenceEqual(definition.Encode())
            ? definition
            : throw new InvalidDataException("Noncanonical fuzz definition.");
    }
}