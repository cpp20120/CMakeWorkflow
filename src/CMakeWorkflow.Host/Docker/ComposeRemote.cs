using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Core.Processes;

namespace CMakeWorkflow.Host.Execution;

internal static class ComposeRemote
{
    internal static void ConfigureCredentials(ProcessStartInfo info, DockerExecutionSpec spec, WorkspaceReadPaths paths)
    {
        if (Environment.GetEnvironmentVariable("CMWF_COMPOSE_DOCKER_CONFIG") is not { } config)
        {
            return;
        }

        if (Environment.GetEnvironmentVariable("CMWF_COMPOSE_ENDPOINT") != spec.Endpoint ||
            Environment.GetEnvironmentVariable("CMWF_COMPOSE_DAEMON_ID") != spec.DaemonId ||
            !Path.IsPathFullyQualified(config) || !Outside(paths.WorkspaceDirectory, config) ||
            !File.Exists(Path.Combine(config, "config.json")) ||
            new DirectoryInfo(config).LinkTarget is not null ||
            new FileInfo(Path.Combine(config, "config.json")).LinkTarget is not null)
        {
            throw new InvalidOperationException("Compose credential directory or daemon binding rejected.");
        }

        info.Environment["DOCKER_CONFIG"] = config;
        info.ArgumentList.Add("--config");
        info.ArgumentList.Add(config);
    }

    private static bool Outside(string root, string source)
    {
        string relative = Path.GetRelativePath(root, source);
        return Path.IsPathRooted(relative) || relative == ".." ||
               relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static async Task<DockerLaunch> PrepareAsync(ProcessStartInfo info, DockerExecutionSpec spec,
        string name, WorkspaceReadPaths paths, List<string>? arguments, CancellationToken cancellationToken)
    {
        string? tls = Environment.GetEnvironmentVariable("CMWF_DOCKER_TLS_DIRECTORY");
        if (!OperatingSystem.IsLinux() || spec.Endpoint != Environment.GetEnvironmentVariable("CMWF_DOCKER_HTTPS_ENDPOINT")
            || spec.Endpoint is null || !DockerProcessContract.ComposeOrigin(spec.Endpoint) ||
            tls is null || !Path.IsPathFullyQualified(tls) || !Outside(paths.WorkspaceDirectory, tls))
        {
            throw new InvalidOperationException("Remote Compose requires a pinned Linux HTTPS endpoint and mutual TLS.");
        }

        foreach (string key in new[] { "DOCKER_CONTEXT", "DOCKER_HOST", "DOCKER_TLS", "DOCKER_TLS_VERIFY",
                     "DOCKER_CERT_PATH", "DOCKER_CUSTOM_HEADERS", "BUILDX_BUILDER", "BUILDKIT_HOST", "PWD" })
        {
            _ = info.Environment.Remove(key);
        }

        foreach (string option in new[] { "--host", "tcp://" + spec.Endpoint["https://".Length..], "--tlsverify",
                     "--tlscacert", Path.Combine(tls, "ca.pem"), "--tlscert", Path.Combine(tls, "cert.pem"),
                     "--tlskey", Path.Combine(tls, "key.pem") })
        {
            info.ArgumentList.Add(option);
        }

        int global = info.ArgumentList.Count;
        foreach (string option in new ComposeAdapter().Command(spec with { Kind = DockerOperationKind.ComposeConfig },
                     name, info.WorkingDirectory, paths, null))
        {
            info.ArgumentList.Add(option);
        }

        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        using DockerCapture capture = new();
        WorkflowProcessBackend.Outcome loaded = await WorkflowProcessBackend.RunAsync(
            new(info, capture, Stream.Null), null, _ => { }, cancellationToken);
        if (loaded.ExitCode != 0 || loaded.StartError is not null)
        {
            throw new InvalidDataException("Official Compose config failed for remote execution.");
        }

        byte[] model = Map(capture.GetBuffer().AsSpan(0, checked((int)capture.Length)), name,
            info.WorkingDirectory, Environment.GetEnvironmentVariable("CMWF_DOCKER_REMOTE_ROOT"));
        while (info.ArgumentList.Count > global)
        {
            info.ArgumentList.RemoveAt(global);
        }

        foreach (string option in new[] { "compose", "--ansi", "never", "--project-name", name,
                     "--project-directory", info.WorkingDirectory, "--file", "-" })
        {
            info.ArgumentList.Add(option);
        }

        foreach (string profile in spec.Compose!.Profiles)
        {
            info.ArgumentList.Add("--profile");
            info.ArgumentList.Add(profile);
        }

        foreach (string argument in ComposeAdapter.Operation(spec, arguments))
        {
            info.ArgumentList.Add(argument);
        }

        using EngineHttp engine = new(spec.Endpoint!);
        _ = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
        return new(info, model);
    }

    internal static byte[] Map(ReadOnlySpan<byte> bytes, string name, string directory, string? remote)
    {
        JsonObject model = JsonNode.Parse(bytes)!.AsObject();
        if (model["name"]?.GetValue<string>() != name || model["secrets"] is not null || model["configs"] is not null)
        {
            throw new InvalidDataException("Unexpected remote project identity or unsupported file secret/config.");
        }

        foreach ((_, JsonNode? service) in model["services"]!.AsObject())
        {
            if (service!["volumes"] is not JsonArray volumes)
            {
                continue;
            }

            foreach (JsonNode? volume in volumes)
            {
                if (volume!["type"]?.GetValue<string>() != "bind")
                {
                    continue;
                }

                string source = volume["source"]!.GetValue<string>();
                if (!Path.IsPathFullyQualified(source) || Outside(directory, source) ||
                    remote is null || !Path.IsPathFullyQualified(remote) || remote.Contains('$', StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Remote bind requires a staged project-local source.");
                }

                volume["source"] = Path.GetFullPath(Path.Combine(remote, Path.GetRelativePath(directory, source)));
                volume["bind"] ??= new JsonObject();
                volume["bind"]!["create_host_path"] = false;
            }
        }

        using MemoryStream output = new();
        using (Utf8JsonWriter writer = new(output))
        {
            model.WriteTo(writer);
        }

        return output.ToArray();
    }
}
