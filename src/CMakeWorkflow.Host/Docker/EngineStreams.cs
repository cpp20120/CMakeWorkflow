using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CMakeWorkflow.Host.Execution;

internal sealed record EngineExecRequest(string[] Cmd, bool AttachStdout = true, bool AttachStderr = true);
internal sealed record EngineExecStart(bool Detach = false, bool Tty = false);

[JsonSerializable(typeof(EngineExecRequest))]
[JsonSerializable(typeof(EngineExecStart))]
internal partial class EngineStreamJson : JsonSerializerContext;

internal interface IEngineStreams
{
    Task<int> ExecuteAsync(string id, string[] arguments, Stream stdout, Stream stderr, CancellationToken cancellationToken);
    Task LogsAsync(string id, Stream stdout, Stream stderr, CancellationToken cancellationToken);
}

internal sealed partial class EngineHttp : IEngineStreams
{
    public async Task<int> ExecuteAsync(string id, string[] arguments, Stream stdout, Stream stderr,
        CancellationToken cancellationToken)
    {
        using JsonContent create = JsonContent.Create(new EngineExecRequest(arguments), EngineStreamJson.Default.EngineExecRequest);
        string exec = RequireId(await SendAsync(HttpMethod.Post, prefix + "/containers/" + id + "/exec", create,
            cancellationToken));
        using JsonContent start = JsonContent.Create(new EngineExecStart(), EngineStreamJson.Default.EngineExecStart);
        await ReadOutputAsync(HttpMethod.Post, prefix + "/exec/" + exec + "/start", start, stdout, stderr,
            cancellationToken);
        JsonElement status = await SendAsync(HttpMethod.Get, prefix + "/exec/" + exec + "/json", null, cancellationToken);
        bool confirmed = status.GetProperty("ContainerID").GetString() == id &&
                         !status.GetProperty("Running").GetBoolean() && status.GetProperty("ID").GetString() == exec;
        return confirmed ? status.GetProperty("ExitCode").GetInt32()
            : throw new InvalidDataException("Unconfirmed Docker exec completion.");
    }

    public Task LogsAsync(string id, Stream stdout, Stream stderr, CancellationToken cancellationToken) =>
        ReadOutputAsync(HttpMethod.Get, prefix + "/containers/" + id + "/logs?stdout=true&stderr=true",
            null, stdout, stderr, cancellationToken);

    private async Task ReadOutputAsync(HttpMethod method, string route, HttpContent? body, Stream stdout,
        Stream stderr, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(method, new Uri(route, UriKind.Relative)) { Content = body };
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        _ = response.EnsureSuccessStatusCode();
        await DemultiplexAsync(await response.Content.ReadAsByteArrayAsync(cancellationToken), stdout, stderr,
            cancellationToken);
    }

    internal static async Task DemultiplexAsync(ReadOnlyMemory<byte> data, Stream stdout, Stream stderr,
        CancellationToken cancellationToken)
    {
        while (!data.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (data.Length < 8 || data.Span[0] is not (1 or 2) ||
                data.Span[1] != 0 || data.Span[2] != 0 || data.Span[3] != 0)
            {
                throw new InvalidDataException("Invalid Docker output frame.");
            }

            int count = BinaryPrimitives.ReadInt32BigEndian(data.Span[4..]);
            if (count < 0 || count > data.Length - 8)
            {
                throw new InvalidDataException("Truncated Docker output frame.");
            }

            Stream destination = data.Span[0] == 1 ? stdout : stderr;
            await destination.WriteAsync(data.Slice(8, count), cancellationToken);
            data = data[(8 + count)..];
        }
    }
}
