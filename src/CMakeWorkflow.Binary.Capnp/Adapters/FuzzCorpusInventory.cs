using System.Security.Cryptography;
using Capnp.Managed;
using Wire = Capnp.Generated.ArtifactEvidence;

namespace CMakeWorkflow.Binary.Capnp;

/// <summary>Canonical inventory of a fuzz corpus. Paths are leaf names relative to the captured corpus.</summary>
public static class FuzzCorpusInventory
{
    private const int MaximumFrameBytes = (16 * 1024 * 1024) + 8;

    /// <summary>Filename of the final inventory in the native campaign directory.</summary>
    public const string FinalFile = "final-corpus.capnp";

    /// <summary>Encodes names and SHA-256 digests in ordinal name order.</summary>
    public static byte[] Encode(IReadOnlyDictionary<string, string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        MessageBuilder message = new(CapnpWire.ViewLimits);
        Wire.CorpusInventory.Builder root = Wire.CorpusInventory.InitRoot(message);
        root.SetFormatVersion(1);
        Wire.CorpusInventory.EntriesListBuilder list = root.InitEntries(entries.Count);
        int ordinal = 0;
        foreach ((string name, string digest) in entries.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(name) || name is "." or ".." || name.AsSpan().IndexOfAny('/', '\0') >= 0 ||
                digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower))
            {
                throw new InvalidDataException("Invalid corpus input name or digest.");
            }

            Wire.CorpusInput.Builder entry = list[ordinal++];
            entry.SetName(name);
            entry.SetSha256(digest);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    /// <summary>Verifies the retained digest and canonical ordering before returning corpus entries.</summary>
    public static IReadOnlyDictionary<string, string> Decode(ReadOnlySpan<byte> bytes, string sha256)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha256)
        {
            throw new InvalidDataException("Corpus inventory digest differs from its terminal binding.");
        }

        Wire.CorpusInventory.Reader root = Wire.CorpusInventory.ReadRoot(FrameCodec.Read(bytes, CapnpWire.ViewLimits));
        if (root.FormatVersion != 1)
        {
            throw new InvalidDataException("Unknown corpus inventory format.");
        }

        Dictionary<string, string> entries = new(StringComparer.Ordinal);
        foreach (Wire.CorpusInput.Reader entry in root.Entries)
        {
            if (!entries.TryAdd(entry.DecodeName() ?? "", entry.DecodeSha256() ?? ""))
            {
                throw new InvalidDataException("Duplicate corpus input name.");
            }
        }

        return bytes.SequenceEqual(Encode(entries))
            ? entries
            : throw new InvalidDataException("Noncanonical corpus inventory.");
    }

    /// <summary>Reads a bounded inventory and verifies its digest and canonical encoding.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> ReadAsync(string path, string sha256,
        CancellationToken ct = default)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 16 or > MaximumFrameBytes)
        {
            throw new InvalidDataException("Invalid corpus inventory length.");
        }

        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        return Decode(bytes, sha256);
    }
}