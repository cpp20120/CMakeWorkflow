using System.IO.Pipes;
using System.Security.Cryptography.X509Certificates;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.Docker;

namespace CMakeWorkflow.Host.Execution;

internal sealed record EngineContainerRequest(string Image, string[]? Cmd, Dictionary<string, string> Labels);
internal sealed record EngineNetworkRequest(string Name, Dictionary<string, string> Labels);
internal sealed record EngineCapabilities(string ID, string ApiVersion);
internal sealed record EngineObject(string Id, string Name, string? Owner, string? Token, string State,
    string? Project = null, string? Component = null, string? ComposeVersion = null, string? Replica = null,
    string? ConfigHash = null, int? ExitCode = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EngineContainerRequest))]
[JsonSerializable(typeof(EngineNetworkRequest))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(EngineCapabilities))]
internal partial class EngineJson : JsonSerializerContext;

internal interface IDockerEngineBackend : IDisposable
{
    Task<EngineCapabilities> ConnectAsync(string? expectedDaemon, CancellationToken cancellationToken);
    Task<string> CreateAsync(DockerExecutionSpec spec, string name, string token, string[] arguments,
        CancellationToken cancellationToken);
    Task<EngineObject?> InspectAsync(bool network, string id, CancellationToken cancellationToken);
    Task<string> InspectImageAsync(string image, CancellationToken cancellationToken);
    Task StopAsync(string id, CancellationToken cancellationToken);
    Task StartAsync(string id, CancellationToken cancellationToken);
    Task<int> WaitAsync(string id, CancellationToken cancellationToken);
    Task RemoveAsync(bool network, string id, CancellationToken cancellationToken);
}

internal sealed partial class EngineHttp : IDockerEngineBackend
{
    private readonly HttpClient client;
    private readonly X509Certificate2? identity;
    private readonly X509Certificate2? authority;
    private string prefix = "";
    private const string Owner = "org.cmakeworkflow.run";
    private const string Token = "org.cmakeworkflow.intent";

    internal EngineHttp(string endpoint)
    {
        if (endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            Environment.GetEnvironmentVariable("CMWF_DOCKER_TLS_DIRECTORY") is { } directory)
        {
            if (!Path.IsPathFullyQualified(directory))
            {
                throw new InvalidOperationException("Expected absolute Docker TLS directory.");
            }

            identity = X509Certificate2.CreateFromPemFile(Path.Combine(directory, "cert.pem"),
                Path.Combine(directory, "key.pem"));
        }

        try
        {
            if (identity is not null)
            {
                string tls = Environment.GetEnvironmentVariable("CMWF_DOCKER_TLS_DIRECTORY")!;
                authority = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(tls, "ca.pem"));
            }

            client = CreateClient(endpoint, identity, authority);
        }
        catch
        {
            authority?.Dispose();
            identity?.Dispose();
            throw;
        }
    }

    internal EngineHttp(HttpClient client)
    {
        this.client = client;
    }

    private static HttpClient CreateClient(string endpoint, X509Certificate2? identity, X509Certificate2? authority)
    {
        bool remote = endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (remote && !string.Equals(Environment.GetEnvironmentVariable("CMWF_DOCKER_HTTPS_ENDPOINT"), endpoint,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("HTTPS Docker endpoint is not configured on this Host.");
        }

        SocketsHttpHandler? handler = null;
        try
        {
            handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                MaxConnectionsPerServer = 1,
                ConnectTimeout = TimeSpan.FromSeconds(5)
            };
            if (!remote)
            {
                handler.ConnectCallback = (_, ct) => OpenStreamAsync(endpoint, ct);
            }
            else if (identity is not null && authority is not null)
            {
                handler.SslOptions.ClientCertificates = [identity];
                handler.SslOptions.CertificateChainPolicy = new()
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { authority },
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck
                };
            }

            HttpClient transport = new(handler, true)
            {
                BaseAddress = new(remote ? endpoint : "http://localhost/"),
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = 8 * 1024 * 1024
            };
            handler = null;
            return transport;
        }
        finally
        {
            handler?.Dispose();
        }
    }

    private static async ValueTask<Stream> OpenStreamAsync(string endpoint, CancellationToken cancellationToken)
    {
        if (endpoint.StartsWith("unix:///", StringComparison.Ordinal))
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint[7..]), cancellationToken);
                NetworkStream connection = new(socket, ownsSocket: true);
                socket = null;
                return connection;
            }
            finally
            {
                socket?.Dispose();
            }
        }

        const string pipe = "npipe:////./pipe/";
        if (!OperatingSystem.IsWindows() || !endpoint.StartsWith(pipe, StringComparison.Ordinal) ||
            endpoint[pipe.Length..].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
        {
            throw new InvalidOperationException("Unsupported Docker endpoint.");
        }

        NamedPipeClientStream stream = new(".", endpoint[pipe.Length..], PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        try
        {
            await stream.ConnectAsync(cancellationToken);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    public async Task<EngineCapabilities> ConnectAsync(string? expectedDaemon, CancellationToken cancellationToken)
    {
        JsonElement version = await SendAsync(HttpMethod.Get, "/version", null, cancellationToken);
        if (!Version.TryParse(version.GetProperty("ApiVersion").GetString(), out Version? maximum) ||
            maximum.Major != 1 || maximum.Minor < 44 ||
            !Version.TryParse(version.GetProperty("MinAPIVersion").GetString(), out Version? minimum) ||
            minimum > new Version(1, 47) || minimum > maximum)
        {
            throw new InvalidDataException("Docker Engine has no compatible API in the supported 1.44–1.47 range.");
        }

        string api = maximum.Minor > 47 ? "1.47" : maximum.ToString(2);
        prefix = "/v" + api;
        JsonElement info = await SendAsync(HttpMethod.Get, prefix + "/info", null, cancellationToken);
        string? actual = info.GetProperty("ID").GetString();
        return string.IsNullOrWhiteSpace(actual) || (expectedDaemon is not null && actual != expectedDaemon)
            ? throw new InvalidDataException("Docker daemon identity mismatch.")
            : new(actual, api);
    }

    public async Task<string> CreateAsync(DockerExecutionSpec spec, string name, string token, string[] arguments,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> labels = new(StringComparer.Ordinal) { [Owner] = name, [Token] = token };
        bool network = spec.Kind == DockerOperationKind.NetworkCreate;
        using JsonContent content = network
            ? JsonContent.Create(new EngineNetworkRequest(name, labels), EngineJson.Default.EngineNetworkRequest)
            : JsonContent.Create(new EngineContainerRequest(spec.Image!, arguments.Length == 0 ? null : arguments,
                labels), EngineJson.Default.EngineContainerRequest);
        JsonElement response = await SendAsync(HttpMethod.Post,
            prefix + (network ? "/networks/create" : "/containers/create?name=" + name), content, cancellationToken);
        return RequireId(response);
    }

    private static string RequireId(JsonElement response) =>
        response.GetProperty("Id").GetString() is { Length: 64 } id && id.All(char.IsAsciiHexDigitLower)
            ? id
            : throw new InvalidDataException("Invalid Docker object identity.");

    public async Task<EngineObject?> InspectAsync(bool network, string id, CancellationToken cancellationToken)
    {
        string route = network ? "/networks/" + id : "/containers/" + id + "/json";
        JsonElement item = await SendAsync(HttpMethod.Get, prefix + route, null, cancellationToken, id);
        if (item.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        JsonElement labels = (network ? item : item.GetProperty("Config")).GetProperty("Labels");
        string? Label(string key) => labels.ValueKind == JsonValueKind.Object &&
            labels.TryGetProperty(key, out JsonElement value) ? value.GetString() : null;
        return new(RequireId(item), item.GetProperty("Name").GetString()!.TrimStart('/'), Label(Owner), Label(Token),
            network ? "created" : item.GetProperty("State").GetProperty("Status").GetString()!,
            Label("com.docker.compose.project"), Label(network ? "com.docker.compose.network" : "com.docker.compose.service"),
            Label("com.docker.compose.version"), Label("com.docker.compose.container-number"),
            Label("com.docker.compose.config-hash"),
            !network && item.GetProperty("State").TryGetProperty("ExitCode", out JsonElement code)
                ? code.GetInt32() : null);
    }

    internal async Task<string[]> ProjectIdsAsync(string project, bool network, CancellationToken cancellationToken)
    {
        string route = network ? "/networks?" : "/containers/json?all=true&";
        string filter = Uri.EscapeDataString("{\"label\":[\"com.docker.compose.project=" + project + "\"]}");
        JsonElement list = await SendAsync(HttpMethod.Get, prefix + route + "filters=" + filter, null, cancellationToken);
        return [.. list.EnumerateArray().Select(RequireId)];
    }

    internal async Task CreateVolumeAsync(string name, string owner, CancellationToken cancellationToken)
    {
        EngineNetworkRequest volume = new(name, new(StringComparer.Ordinal) { [Owner] = owner, [Token] = name });
        using JsonContent content = JsonContent.Create(volume, EngineJson.Default.EngineNetworkRequest);
        JsonElement created = await SendAsync(HttpMethod.Post, prefix + "/volumes/create", content, cancellationToken);
        RequireVolume(created, name, owner);
    }

    internal async Task VerifyVolumeAsync(string name, string owner, CancellationToken cancellationToken)
    {
        JsonElement volume = await SendAsync(HttpMethod.Get, prefix + "/volumes/" + name, null, cancellationToken);
        RequireVolume(volume, name, owner);
    }

    internal static void RequireVolume(JsonElement volume, string name, string owner)
    {
        if (volume.GetProperty("Name").GetString() != name || volume.GetProperty("Driver").GetString() != "local" ||
            volume.GetProperty("Scope").GetString() != "local" ||
            volume.GetProperty("Labels").GetProperty(Owner).GetString() != owner ||
            volume.GetProperty("Labels").GetProperty(Token).GetString() != name)
        {
            throw new InvalidDataException("Docker volume identity mismatch.");
        }
    }

    internal async Task DeleteVolumeAsync(string name, string owner, CancellationToken cancellationToken)
    {
        await VerifyVolumeAsync(name, owner, cancellationToken);
        _ = await SendAsync(HttpMethod.Delete, prefix + "/volumes/" + name, null, cancellationToken);
    }

    internal async Task DeleteStoppedAsync(bool network, string id, CancellationToken cancellationToken) =>
        _ = await SendAsync(HttpMethod.Delete, prefix + (network ? "/networks/" : "/containers/") + id,
            null, cancellationToken);

    public async Task<string> InspectImageAsync(string image, CancellationToken cancellationToken)
    {
        if (image.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new InvalidDataException("Invalid image reference.");
        }

        JsonElement response = await SendAsync(HttpMethod.Get,
            prefix + "/images/" + Uri.EscapeDataString(image) + "/json", null, cancellationToken);
        return response.GetProperty("Id").GetString() is { Length: 71 } id &&
               id.StartsWith("sha256:", StringComparison.Ordinal) && id[7..].All(char.IsAsciiHexDigitLower)
            ? id
            : throw new InvalidDataException("Expected a SHA-256 Docker image ID.");
    }

    public async Task StopAsync(string id, CancellationToken cancellationToken) =>
        _ = await SendAsync(HttpMethod.Post, prefix + "/containers/" + id + "/stop", null, cancellationToken);

    public async Task StartAsync(string id, CancellationToken cancellationToken) =>
        _ = await SendAsync(HttpMethod.Post, prefix + "/containers/" + id + "/start", null, cancellationToken);

    public async Task<int> WaitAsync(string id, CancellationToken cancellationToken)
    {
        JsonElement response = await SendAsync(HttpMethod.Post, prefix + "/containers/" + id + "/wait", null,
            cancellationToken);
        return response.GetProperty("StatusCode").GetInt32();
    }

    public async Task RemoveAsync(bool network, string id, CancellationToken cancellationToken) =>
        _ = await SendAsync(HttpMethod.Delete,
            prefix + (network ? "/networks/" + id : "/containers/" + id + "?force=true"), null, cancellationToken);

    private async Task<JsonElement> SendAsync(HttpMethod method, string route, HttpContent? body,
        CancellationToken cancellationToken, string? missingId = null)
    {
        using HttpRequestMessage request = new(method, new Uri(route, UriKind.Relative)) { Content = body };
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound && missingId is not null)
        {
            using JsonDocument error = JsonDocument.Parse(bytes);
            string? message = error.RootElement.GetProperty("message").GetString();
            if (message == "No such container: " + missingId || message == "network " + missingId + " not found" ||
                message == "No such network: " + missingId)
            {
                return default;
            }
        }

        _ = response.EnsureSuccessStatusCode();
        if (bytes.Length == 0)
        {
            return default;
        }

        using JsonDocument document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }

    public void Dispose()
    {
        client.Dispose();
        authority?.Dispose();
        identity?.Dispose();
    }
}
