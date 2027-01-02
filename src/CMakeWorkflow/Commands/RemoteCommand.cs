using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.History;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Client.Transport;
using CMakeWorkflow.Client.Workflows;
using BinaryWorkflowSubmission = CMakeWorkflow.Host.Workflows.BinaryWorkflowSubmission;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Commands;

/// <summary>
/// A thin, one-connection CLI over the durable SDK. In particular, a lost
/// workflow/start response is NEVER treated as permission to retry dispatch.
/// </summary>
internal static class RemoteCommand
{
    private static readonly string[] SshNetOnlyOptions =
    [
        "--host",
        "--user",
        "--key-file",
        "--host-key-sha256",
        "--port"
    ];

    private static readonly HashSet<string> ConnectionFlags =
    [
        "--destination", "--endpoint", "--workspace", "--ssh-executable",
        "--remote-executable", "--connect-timeout-seconds", "--transport",
        "--host", "--user", "--key-file", "--host-key-sha256", "--port"
    ];

    internal const string Usage = """
                                  Usage: CMakeWorkflow remote COMMAND --endpoint REMOTE_SOCKET --workspace REMOTE_DIR [CONNECTION] [OPTIONS]
                                  Commands:
                                    provision plan|apply  (SSH.NET user-scoped Host installation; see remote provision help)
                                    start     --request-id ID --manifest REMOTE_FILE --manifest-sha256 SHA256 --results-dir REMOTE_DIR [--jobs N] [--only NODE]... [--history-db REMOTE_FILE | --history-default | --no-history]
                                    docker-start --request-id ID --graph LOCAL_JSON --results-dir REMOTE_DIR [--manifest-base REMOTE_RELATIVE_DIR] [--jobs N]
                                    docker-cleanup --operation ID
                                    start-binary --request-id ID --frame LOCAL_FILE --results-dir REMOTE_DIR [--manifest-base REMOTE_DIR] [--source-snapshot ID] [--jobs N] [--only NODE]... [--history-db REMOTE_FILE | --history-default | --no-history]
                                    find      --request-id ID
                                    status    --operation ID
                                    inspect   --operation ID   (recovery revision/checkpoint)
                                    events    --operation ID [--after SEQUENCE] [--limit 1..500]
                                    report    --operation ID
                                    artifacts --operation ID
                                    download  --operation ID --artifact-id ID --output LOCAL_FILE
                                    stash     --operation ID --store LOCAL_CAS
                                    cancel    --operation ID --revision N
                                    history-status --operation ID
                                    history-retry  --operation ID
                                  Connection options: [--remote-executable PATH] [--connect-timeout-seconds N]
                                  Local transport: --transport local --endpoint SOCKET --workspace DIR
                                  Default transport: OpenSSH, --destination USER@HOST [--ssh-executable PATH]
                                  SSH.NET transport: --transport sshnet --host HOST --user USER --key-file LOCAL_PRIVATE_KEY
                                    --host-key-sha256 SHA256:PIN [--port 22] (no ssh-agent or ~/.ssh/config)
                                  All paths except --output, --store, --key-file, --graph and --frame refer to the REMOTE filesystem.
                                  The Host must already be running.
                                  On a lost start response use 'find' with the SAME request ID; do not silently start again.
                                  No command reconnects or retries a failed RPC automatically.
                                  """;

    internal static async Task<int> ExecuteAsync(Func<string, ArtifactCas> stores, string[] args, CancellationToken ct)
    {
        if (args.Length > 0 && args[0] == "provision")
        {
            return RemoteProvisionCommand.Execute(args[1..], ct);
        }

        if (args is [] or ["help"] or ["--help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        string action = args[0] is "script"
            ? throw new ArgumentException($"Unknown remote command 'script'.\n{Usage}")
            : args[0];
        bool isStart = action is "start" or "start-binary" or "docker-start";
        (string[] options, HistoryPolicy? historyPolicy) = isStart
            ? CliHistory.Parse(args[1..])
            : (args[1..], null);
        bool historyDefault = isStart && options.Contains("--history-default", StringComparer.Ordinal);
        if (historyDefault && historyPolicy is not null)
        {
            throw new ArgumentException("--history-default cannot be combined with --history-db or --no-history.");
        }

        if (historyDefault)
        {
            options = [.. options.Where(option => option != "--history-default")];
            historyPolicy = new(HistoryPolicyMode.Default);
        }

        (Dictionary<string, string> values, List<string> only) = Parse(action, options);
        if (historyPolicy?.DatabasePath is { } path && string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("--history-db requires a Host path.");
        }

        // Reject malformed input before spawning SSH or accepting any workflow.
        Validate(action, values);
        await using CMakeWorkflowClient client = await ConnectAsync(values, ct);
        switch (action)
        {
            case "start":
                {
                    // ClientRequestId and manifest digest are caller-supplied and stable.
                    // An ambiguous transport failure must be resolved with 'find'.
                    WorkflowOperation operation = await client.Workflows.StartAsync(new StartWorkflowOptions(
                        Require(values, "--request-id"), Require(values, "--manifest"),
                        Require(values, "--manifest-sha256"), (int)Number(values, "--jobs", 1, 1, 4096),
                        Require(values, "--results-dir"))
                    {
                        Only = only.Count == 0 ? null : only,
                        HistoryPolicy = historyPolicy
                    }, ct);
                    Print(new RemoteStartReceipt(operation.OperationId, Require(values, "--request-id")),
                        RemoteCliJson.Default.RemoteStartReceipt);
                    return 0;
                }
            case "docker-cleanup":
                {
                    OperationOverview view = await client.Operations.GetOverviewAsync(Require(values, "--operation"), ct);
                    DockerCleanupStatus[] rows = view.DockerCleanup is { } cleanup ? [.. cleanup] : [];
                    Print(rows, RemoteCliJson.Default.DockerCleanupStatusArray);
                    return rows.All(row => row.State == "completed") ? 0 : 4;
                }
            case "docker-start":
                {
                    string requestId = Require(values, "--request-id");
                    await using FileStream graph = File.OpenRead(Require(values, "--graph"));
                    if (graph.Length is < 1 or > Contracts.Workflows.WorkflowManifestPreparation.MaximumBytes)
                    {
                        throw new InvalidDataException("Expected a bounded Docker graph.");
                    }

                    byte[] bytes = new byte[(int)graph.Length];
                    await graph.ReadExactlyAsync(bytes, ct);
                    DockerWorkflowDefinition workflow = JsonSerializer.Deserialize(bytes,
                        DockerWorkflowJson.Default.DockerWorkflowDefinition) ??
                        throw new InvalidDataException("Missing Docker workflow.");
                    if (workflow.Nodes.IsDefaultOrEmpty || !workflow.Nodes.Any(step => step.Docker is not null))
                    {
                        throw new InvalidDataException("Expected a Docker node.");
                    }

                    PreparedWorkflow prepared = await client.Workflows.PrepareDockerAsync(workflow,
                        Require(values, "--results-dir"), values.GetValueOrDefault("--manifest-base", "."), ct);
                    WorkflowOperation operation = await client.Executions.StartAsync(new("process", requestId,
                        prepared.Manifest, prepared.ManifestSha256, (int)Number(values, "--jobs", 1, 1, 4096),
                        prepared.ResultsDirectory)
                    {
                        HistoryPolicy = historyPolicy ?? new(HistoryPolicyMode.Default)
                    }, ct);
                    Print(new RemoteStartReceipt(operation.OperationId, requestId),
                        RemoteCliJson.Default.RemoteStartReceipt);
                    return 0;
                }
            case "start-binary":
                {
                    string requestId = Require(values, "--request-id");
                    await using FileStream frame = File.OpenRead(Require(values, "--frame"));
                    if (frame.Length is < 16 or > Contracts.Workflows.WorkflowManifestPreparation.MaximumBytes)
                    {
                        throw new InvalidDataException("Expected a binary workflow frame of at most 1 MiB.");
                    }

                    byte[] bytes = new byte[(int)frame.Length];
                    await frame.ReadExactlyAsync(bytes, ct);
                    PreparedWorkflow prepared = await client.Workflows.PrepareBinaryManifestAsync(bytes,
                        Require(values, "--results-dir"), values.GetValueOrDefault("--manifest-base", "."), ct);
                    WorkflowOperation operation = await client.Executions.StartAsync(new(
                        BinaryWorkflowSubmission.Domain, requestId, prepared.Manifest,
                        prepared.ManifestSha256, (int)Number(values, "--jobs", 1, 1, 4096),
                        prepared.ResultsDirectory)
                    {
                        Only = only.Count == 0 ? null : only,
                        HistoryPolicy = historyPolicy,
                        SourceSnapshotId = values.GetValueOrDefault("--source-snapshot")
                    }, ct);
                    Print(new RemoteStartReceipt(operation.OperationId, requestId),
                        RemoteCliJson.Default.RemoteStartReceipt);
                    return 0;
                }
            case "find":
                Print(await client.Operations.FindAsync(Require(values, "--request-id"), ct),
                    RemoteCliJson.Default.OperationSnapshot);
                return 0;
            case "status":
                Print(await client.Operations.GetAsync(Require(values, "--operation"), ct),
                    RemoteCliJson.Default.OperationSnapshot);
                return 0;
            case "inspect":
                Print(await client.Operations.GetHandle(Require(values, "--operation")).InspectRecoveryAsync(ct),
                    RemoteCliJson.Default.RecoverySnapshot);
                return 0;
            case "events":
                {
                    WorkflowOperation op = client.Operations.GetHandle(Require(values, "--operation"));
                    Print(await op.ReadEventsAsync(Number(values, "--after", 0, 0, long.MaxValue),
                            (int)Number(values, "--limit", 100, 1, 500), ct),
                        RemoteCliJson.Default.EventPage);
                    return 0;
                }
            case "report":
                Print(await client.Operations.GetHandle(Require(values, "--operation")).GetReportAsync(ct),
                    RemoteCliJson.Default.OperationReportSnapshot);
                return 0;
            case "artifacts":
                Print(await client.Operations.GetHandle(Require(values, "--operation")).ListArtifactsAsync(ct),
                    RemoteCliJson.Default.OperationArtifactList);
                return 0;
            case "download":
                {
                    WorkflowOperation op = client.Operations.GetHandle(Require(values, "--operation"));
                    string id = Require(values, "--artifact-id");
                    OperationArtifactList catalog = await op.ListArtifactsAsync(ct);
                    OperationArtifactInfo artifact = catalog.Artifacts.SingleOrDefault(item => item.ArtifactId == id)
                                                     ?? throw new KeyNotFoundException(
                                                         $"No artifact '{id}' belongs to this operation.");
                    string local = await op.DownloadArtifactAsync(artifact, Require(values, "--output"), ct: ct);
                    Print(new RemoteDownloadReceipt(op.OperationId, id, local, artifact.Size, artifact.Sha256),
                        RemoteCliJson.Default.RemoteDownloadReceipt);
                    return 0;
                }
            case "stash":
                ArtifactCasCommand.Print(await stores(Require(values, "--store")).ImportAsync(
                    client.Operations.GetHandle(Require(values, "--operation")), ct));
                return 0;
            case "history-status":
                Print(await client.History.GetIndexStatusAsync(Require(values, "--operation"), ct),
                    RemoteCliJson.Default.HistoryIndexStatus);
                return 0;
            case "history-retry":
                Print(await client.History.RetryIndexAsync(Require(values, "--operation"), ct),
                    RemoteCliJson.Default.HistoryIndexStatus);
                return 0;
            case "cancel":
                Print(await client.Operations.GetHandle(Require(values, "--operation"))
                        .RequestCancellationAsync(Number(values, "--revision", 0, 0, long.MaxValue), ct),
                    RemoteCliJson.Default.CancellationReceipt);
                return 0;
            default:
                throw new InvalidOperationException("Unhandled validated remote command.");
        }
    }

    internal static Task<CMakeWorkflowClient> ConnectAsync(Dictionary<string, string> values, CancellationToken ct)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(Number(values, "--connect-timeout-seconds", 15, 1, 3600));
        string transport = Get(values, "--transport") ?? "openssh";
        // All transports connect to the same durable Host and identical RPC surface.
        // No auto-reconnect or retry of an uncertain workflow/start response.
        return transport == "local"
            ? CMakeWorkflowClient.ConnectAsync(new(Require(values, "--endpoint"), Require(values, "--workspace")), ct)
            : transport == "sshnet"
                ? CMakeWorkflowClient.ConnectSshNetAsync(new SshNetHostOptions(
                    Require(values, "--host"), Require(values, "--user"),
                    Require(values, "--key-file"), Require(values, "--host-key-sha256"),
                    Require(values, "--endpoint"), Require(values, "--workspace"))
                {
                    Port = (int)Number(values, "--port", 22, 1, 65535),
                    RemoteExecutable = Get(values, "--remote-executable") ?? "cmakeworkflow",
                    ConnectionTimeout = timeout
                }, ct)
                : CMakeWorkflowClient.ConnectSshAsync(new SshHostOptions(
                    Require(values, "--destination"), Require(values, "--endpoint"),
                    Require(values, "--workspace"))
                {
                    SshExecutable = Get(values, "--ssh-executable") ?? "ssh",
                    RemoteExecutable = Get(values, "--remote-executable") ?? "cmakeworkflow",
                    ConnectionTimeout = timeout
                }, ct);
    }

    internal static (Dictionary<string, string> Options, List<string> Only) Parse(string action, string[] args)
    {
        if (action is not ("docker-start" or "docker-cleanup" or "start" or "start-binary" or "find" or "status" or "inspect" or "events" or "report"
            or "artifacts" or "download" or "stash" or "cancel" or "history-status" or "history-retry" or "script"))
        {
            throw new ArgumentException($"Unknown remote command '{action}'.\n{Usage}");
        }

        Dictionary<string, string> options = new(StringComparer.Ordinal);
        List<string> only = [];
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !args[i].StartsWith("--", StringComparison.Ordinal) ||
                args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Remote CLI expects --option VALUE pairs.\n{Usage}");
            }

            if (action is "start" or "start-binary" or "script" && args[i] == "--only")
            {
                string node = args[i + 1];
                if (only.Count >= 1000 || string.IsNullOrWhiteSpace(node) || node.Any(char.IsControl))
                {
                    throw new ArgumentException(
                        "--only accepts at most 1000 nonempty node IDs without control characters.");
                }

                only.Add(node);
                continue;
            }

            if (!options.TryAdd(args[i], args[i + 1]))
            {
                throw new ArgumentException($"Duplicate option '{args[i]}'.");
            }
        }

        return (options, only);
    }

    internal static void Validate(string action, Dictionary<string, string> values)
    {
        string[] actionFlags = action switch
        {
            "start" => ["--request-id", "--manifest", "--manifest-sha256", "--results-dir", "--jobs"],
            "docker-start" => ["--request-id", "--graph", "--manifest-base", "--results-dir", "--jobs"],
            "docker-cleanup" => ["--operation"],
            "start-binary" =>
                ["--request-id", "--frame", "--manifest-base", "--results-dir", "--jobs", "--source-snapshot"],
            "script" => ["--request-id", "--manifest-base", "--results-dir", "--jobs", "--timeout-seconds"],
            "find" => ["--request-id"],
            "status" or "inspect" or "report" or "artifacts" or "history-status" or "history-retry" => ["--operation"],
            "events" => ["--operation", "--after", "--limit"],
            "download" => ["--operation", "--artifact-id", "--output"],
            "stash" => ["--operation", "--store"],
            "cancel" => ["--operation", "--revision"],
            _ => throw new ArgumentException("Unknown remote command.")
        };
        foreach ((string? key, string? value) in values)
        {
            if (!ConnectionFlags.Contains(key) && !actionFlags.Contains(key, StringComparer.Ordinal))
            {
                throw new ArgumentException($"Option '{key}' is invalid for remote {action}.");
            }

            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            {
                throw new ArgumentException($"Option '{key}' must be nonempty and contain no control characters.");
            }
        }

        string transport = Get(values, "--transport") ?? "openssh";
        if (transport is not ("openssh" or "sshnet" or "local"))
        {
            throw new ArgumentException("--transport must be openssh, sshnet or local.");
        }

        foreach (string? key in new[] { "--endpoint", "--workspace" })
        {
            _ = Require(values, key);
        }

        if (transport == "sshnet")
        {
            foreach (string? key in new[] { "--host", "--user", "--key-file", "--host-key-sha256" })
            {
                _ = Require(values, key);
            }

            if (values.ContainsKey("--destination") || values.ContainsKey("--ssh-executable"))
            {
                throw new ArgumentException("--destination/--ssh-executable are OpenSSH-only options.");
            }

            _ = Number(values, "--port", 22, 1, 65535);
        }
        else if (transport == "local")
        {
            if (SshNetOnlyOptions.Any(values.ContainsKey) || values.ContainsKey("--destination") ||
                values.ContainsKey("--ssh-executable") || values.ContainsKey("--remote-executable"))
            {
                throw new ArgumentException("SSH options are unavailable with --transport local.");
            }
        }
        else
        {
            _ = Require(values, "--destination");
            if (SshNetOnlyOptions
                .Any(values.ContainsKey))
            {
                throw new ArgumentException("SSH.NET options require --transport sshnet.");
            }
        }

        switch (action)
        {
            case "start":
                foreach (string? key in new[] { "--request-id", "--manifest", "--manifest-sha256", "--results-dir" })
                {
                    _ = Require(values, key);
                }

                string sha = Require(values, "--manifest-sha256");
                if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
                {
                    throw new ArgumentException("--manifest-sha256 must contain exactly 64 hexadecimal characters.");
                }

                _ = Number(values, "--jobs", 1, 1, 4096);
                break;
            case "docker-start":
                _ = Require(values, "--graph");
                _ = Require(values, "--request-id");
                _ = Require(values, "--results-dir");
                _ = Number(values, "--jobs", 1, 1, 4096);
                break;
            case "start-binary":
                _ = Require(values, "--request-id");
                _ = Require(values, "--frame");
                _ = Require(values, "--results-dir");
                _ = Number(values, "--jobs", 1, 1, 4096);
                if (values.TryGetValue("--source-snapshot", out string? snapshot) &&
                    (snapshot.Length != 64 || !snapshot.All(Uri.IsHexDigit)))
                {
                    throw new ArgumentException("--source-snapshot must contain exactly 64 hexadecimal characters.");
                }

                break;
            case "find": _ = Require(values, "--request-id"); break;
            case "script": break;
            default: _ = Require(values, "--operation"); break;
        }

        if (action == "events")
        {
            _ = Number(values, "--after", 0, 0, long.MaxValue);
            _ = Number(values, "--limit", 100, 1, 500);
        }

        if (action == "download")
        {
            _ = Require(values, "--artifact-id");
            _ = Require(values, "--output");
        }

        if (action == "cancel")
        {
            _ = Require(values, "--revision");
            _ = Number(values, "--revision", 0, 0, long.MaxValue);
        }

        if (action == "stash")
        {
            _ = Require(values, "--store");
        }

        _ = Number(values, "--connect-timeout-seconds", 15, 1, 3600);
    }

    private static string Require(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"Missing required remote option {key}.");

    internal static string? Get(Dictionary<string, string> values, string key) =>
        values.GetValueOrDefault(key);

    internal static long Number(Dictionary<string, string> values, string key, long fallback, long minimum,
        long maximum)
    {
        return !values.TryGetValue(key, out string? raw)
            ? fallback
            : !long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ||
              value < minimum || value > maximum
                ? throw new ArgumentException($"{key} must be an integer from {minimum} through {maximum}.")
                : value;
    }

    private static void Print<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        Console.WriteLine(JsonSerializer.Serialize(value, info));
}

internal sealed record RemoteStartReceipt(string OperationId, string ClientRequestId);

internal sealed record RemoteDownloadReceipt(
    string OperationId,
    string ArtifactId,
    string LocalPath,
    long Size,
    string Sha256);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(DockerCleanupStatus[]))]
[JsonSerializable(typeof(HistoryIndexStatus))]
[JsonSerializable(typeof(OperationSnapshot))]
[JsonSerializable(typeof(RecoverySnapshot))]
[JsonSerializable(typeof(OperationReportSnapshot))]
[JsonSerializable(typeof(OperationArtifactList))]
[JsonSerializable(typeof(EventPage))]
[JsonSerializable(typeof(CancellationReceipt))]
[JsonSerializable(typeof(RemoteStartReceipt))]
[JsonSerializable(typeof(RemoteDownloadReceipt))]
internal sealed partial class RemoteCliJson : JsonSerializerContext;