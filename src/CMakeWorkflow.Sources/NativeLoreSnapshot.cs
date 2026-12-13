using Capnp.Managed;

namespace CMakeWorkflow.Sources;

// Layout is specified by loreSnapshot.capnp. The logical ID deliberately remains
// the existing SDK-compatible digest; physical addresses are not part of it.
internal static class NativeLoreSnapshot
{
    private const ushort FormatVersion = 1;
    private static readonly MessageLimits Limits = MessageLimits.Default with { MaxSegments = 1 };

    internal static byte[] Encode(SnapshotManifest manifest, LoreBindings bindings)
    {
        MessageBuilder message = new(Limits);
        StructBuilder root = message.InitRoot(new(1, 2));
        root.SetScalar(0, 16, FormatVersion);
        root.GetPointer(0).SetText(bindings.SnapshotId);
        ListBuilder files = root.GetPointer(1).InitStructList(manifest.Files.Count, new(2, 4));
        for (int i = 0; i < files.Count; i++)
        {
            SnapshotFile file = manifest.Files[i];
            LorePointer pointer = bindings.Files[i];
            StructBuilder item = files.GetStruct(i);
            item.SetScalar(0, 64, checked((ulong)file.Size));
            item.SetScalar(64, 1, file.Executable ? 1UL : 0UL);
            item.GetPointer(0).SetText(file.Path);
            item.GetPointer(1).SetText(file.Sha256);
            item.GetPointer(2).SetText(pointer.LoreHash);
            item.GetPointer(3).SetText(pointer.LoreContext);
        }

        byte[] segment = CanonicalMessage.CreateSegment(new MessageReader(message.CopySegment(), Limits));
        return FrameCodec.Write(new MessageReader(segment, Limits));
    }

    internal static (SnapshotManifest Manifest, LoreBindings Bindings) Decode(ReadOnlySpan<byte> frame)
    {
        MessageReader message = FrameCodec.Read(frame, Limits);
        CanonicalMessage.Validate(message);
        StructReader root = message.Root.AsStruct();
        if (root.ReadScalar(0, 16) != FormatVersion)
        {
            throw new InvalidDataException("Unsupported native Lore snapshot format.");
        }

        string id = RequiredText(root, 0);
        ListReader files = root.GetPointer(1).AsList(ListElementSize.Composite);
        SnapshotFile[] entries = new SnapshotFile[files.Count];
        LorePointer[] pointers = new LorePointer[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            StructReader item = files.GetStruct(i);
            ulong size = item.ReadScalar(0, 64);
            if (size > long.MaxValue)
            {
                throw new InvalidDataException("Invalid native snapshot file size.");
            }

            string path = RequiredText(item, 0);
            entries[i] = new(path, RequiredText(item, 1), (long)size)
            {
                Executable = item.ReadScalar(64, 1) != 0
            };
            pointers[i] = new(path, RequiredText(item, 2), RequiredText(item, 3));
        }

        SnapshotManifest manifest = new(SnapshotIdentity.SchemaVersion, entries);
        LoreBindings bindings = new(SnapshotIdentity.SchemaVersion, id, pointers);
        return frame.SequenceEqual(Encode(manifest, bindings))
            ? (manifest, bindings)
            : throw new InvalidDataException("Noncanonical native Lore snapshot.");
    }

    internal static async Task<byte[]> ReadBoundedAsync(string path, CancellationToken ct)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length < 16 || length > Limits.MaxMessageBytes + 8L)
        {
            throw new InvalidDataException("Invalid native Lore snapshot length.");
        }

        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct);
        byte[] trailing = new byte[1];
        return await stream.ReadAsync(trailing, ct) == 0
            ? bytes
            : throw new InvalidDataException("Native Lore snapshot changed during read.");
    }

    private static string RequiredText(StructReader item, int index) =>
        item.GetPointer(index).DecodeText() ?? throw new InvalidDataException("Missing native Lore snapshot field.");
}