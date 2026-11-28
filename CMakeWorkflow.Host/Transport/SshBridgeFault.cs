#if RECOVERY_FAULT_INJECTION
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CMakeWorkflow.Host.Transport;

// The test bridge drops an entire framed request or successful response on its
// real SSH channel. It forwards every other frame unchanged.
internal sealed class SshBridgeFault(string arm, string direction, string method, int ordinal)
{
    private string? target;
    private int requests;

    internal static SshBridgeFault? Read(string endpoint)
    {
        string arm = endpoint + ".transport-fault";
        if (!File.Exists(arm))
        {
            return null;
        }

        if (new FileInfo(arm).Length > 256)
        {
            throw new InvalidDataException("SSH fault rule is too large.");
        }
        string[] rule = File.ReadAllText(arm).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return rule is [("request" or "response"), _, _] &&
            int.TryParse(rule[2], NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal) && ordinal > 0
            ? new(arm, rule[0], rule[1], ordinal)
            : throw new InvalidDataException("Invalid SSH transport fault rule.");
    }

    internal async Task RunAsync(Stream input, Stream output, Stream host, CancellationToken ct)
    {
        Task upstream = CopyAsync(input, host, request: true, ct);
        Task downstream = CopyAsync(host, output, request: false, ct);
        await await Task.WhenAny(upstream, downstream);
    }

    private async Task CopyAsync(Stream source, Stream destination, bool request, CancellationToken ct)
    {
        FrameInput input = new(source);
        while (await input.ReadAsync(ct) is { } frame)
        {
            using JsonDocument json = JsonDocument.Parse(frame.Body);
            JsonElement message = json.RootElement;
            if (message.TryGetProperty("id", out JsonElement id))
            {
                string key = id.GetRawText();
                bool drop = false;
                if (request && message.TryGetProperty("method", out JsonElement name) &&
                    name.GetString() == method && ++requests == ordinal)
                {
                    Volatile.Write(ref target, key);
                    drop = direction == "request";
                }
                else if (!request && direction == "response" && key == Volatile.Read(ref target))
                {
                    if (!message.TryGetProperty("result", out _))
                    {
                        throw new InvalidDataException("The selected RPC did not return a successful response.");
                    }

                    drop = true;
                }

                if (drop)
                {
                    File.Move(arm, arm + ".observed");
                    // The disposable bridge owns this SSH command. Exiting closes the channel
                    // even while the other pump is blocked on a standard input pipe.
                    Environment.Exit(0);
                }
            }

            await destination.WriteAsync(frame.Header, ct);
            await destination.WriteAsync(frame.Body, ct);
            await destination.FlushAsync(ct);
        }
    }

    private sealed record Frame(byte[] Header, byte[] Body);

    private sealed class FrameInput(Stream source)
    {
        private readonly byte[] buffer = new byte[16384];
        private int offset;
        private int end;

        internal async Task<Frame?> ReadAsync(CancellationToken ct)
        {
            using MemoryStream header = new();
            uint suffix = 0;
            while (suffix != 0x0d0a0d0a)
            {
                if (offset == end && !await FillAsync(ct))
                {
                    return header.Length == 0 ? null : throw new EndOfStreamException("Partial RPC frame header.");
                }

                byte next = buffer[offset++];
                header.WriteByte(next);
                suffix = (suffix << 8) | next;
                if (header.Length > 8192)
                {
                    throw new InvalidDataException("RPC frame header is too large.");
                }
            }

            byte[] headers = header.ToArray();
            string field = Encoding.ASCII.GetString(headers).Split("\r\n").Single(line =>
                line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            if (!int.TryParse(field.AsSpan("Content-Length:".Length), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int length) || length is < 1 or > 32 * 1024 * 1024)
            {
                throw new InvalidDataException("Invalid RPC frame length.");
            }

            byte[] body = new byte[length];
            int copied = 0;
            while (copied < length)
            {
                if (offset == end && !await FillAsync(ct))
                {
                    throw new EndOfStreamException("Partial RPC frame body.");
                }

                int count = Math.Min(end - offset, length - copied);
                buffer.AsSpan(offset, count).CopyTo(body.AsSpan(copied));
                offset += count;
                copied += count;
            }

            return new(headers, body);
        }

        private async ValueTask<bool> FillAsync(CancellationToken ct)
        {
            end = await source.ReadAsync(buffer, ct);
            offset = 0;
            return end != 0;
        }
    }
}
#endif
