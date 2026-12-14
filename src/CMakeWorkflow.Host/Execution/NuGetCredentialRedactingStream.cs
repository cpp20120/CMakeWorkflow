using System.Buffers;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Redacts known byte sequences before any child output reaches a durable log.</summary>
internal sealed class NuGetCredentialRedactingStream : Stream
{
    private static ReadOnlySpan<byte> Replacement => "[redacted]"u8;
#pragma warning disable CA2213 // Borrowed destination; ProcessWorkflowRunner owns and disposes stdout/stderr.
    private readonly Stream destination;
#pragma warning restore CA2213
    private readonly Dictionary<byte, byte[][]> patterns;
    private readonly byte[] pending;
    private int pendingCount;

    internal NuGetCredentialRedactingStream(Stream destination, byte[][] patterns)
    {
        this.destination = destination;
        this.patterns = patterns.GroupBy(pattern => pattern[0]).ToDictionary(group => group.Key,
            group => group.OrderByDescending(pattern => pattern.Length).ToArray());
        pending = new byte[patterns.Max(pattern => pattern.Length) - 1];
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => destination.CanWrite;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => destination.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => destination.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        ForwardAsync(buffer, complete: false, cancellationToken);

    internal ValueTask CompleteAsync(CancellationToken cancellationToken) =>
        ForwardAsync(ReadOnlyMemory<byte>.Empty, complete: true, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        // On interruption an unfinished sequence must never be copied unredacted.
        Array.Clear(pending);
        pendingCount = 0;
        base.Dispose(disposing);
    }

    private async ValueTask ForwardAsync(ReadOnlyMemory<byte> buffer, bool complete,
        CancellationToken cancellationToken)
    {
        int count = checked(pendingCount + buffer.Length);
        if (count == 0)
        {
            return;
        }

        byte[] source = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            pending.AsSpan(0, pendingCount).CopyTo(source);
            buffer.Span.CopyTo(source.AsSpan(pendingCount));
            Array.Clear(pending);
            ArrayBufferWriter<byte> redacted = new(count);
            try
            {
                int consumed = Redact(source.AsSpan(0, count), complete, redacted);
                pendingCount = count - consumed;
                source.AsSpan(consumed, pendingCount).CopyTo(pending);
                if (redacted.WrittenCount > 0)
                {
                    await destination.WriteAsync(redacted.WrittenMemory, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                redacted.Clear();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(source, clearArray: true);
        }
    }

    private int Redact(ReadOnlySpan<byte> bytes, bool complete, ArrayBufferWriter<byte> output)
    {
        int before = complete ? bytes.Length : Math.Max(0, bytes.Length - pending.Length);
        int written = 0;
        int cursor = 0;
        while (cursor < before)
        {
            int length = MatchLength(bytes[cursor..]);
            if (length == 0)
            {
                cursor++;
                continue;
            }

            output.Write(bytes[written..cursor]);
            output.Write(Replacement);
            cursor += length;
            written = cursor;
        }

        output.Write(bytes[written..cursor]);
        return cursor;
    }

    private int MatchLength(ReadOnlySpan<byte> suffix)
    {
        if (patterns.TryGetValue(suffix[0], out byte[][]? candidates))
        {
            foreach (byte[] possible in candidates)
            {
                if (suffix.StartsWith(possible))
                {
                    return possible.Length;
                }
            }
        }

        return 0;
    }
}