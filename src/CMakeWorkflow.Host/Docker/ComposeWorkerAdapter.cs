using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

internal sealed record WorkerRequest(int Protocol, string SDK, string Kind, string Project, string? Endpoint,
    string? DaemonID, string? Service, string[] Files, string[] Profiles, string[] EnvFiles, string[] Arguments, bool AuthorizeRemoval);

internal sealed record WorkerResponse(int Protocol, string SDK, string Kind, int? ExitCode, byte[] Output);

[JsonSerializable(typeof(WorkerRequest))]
[JsonSerializable(typeof(WorkerResponse))]
internal sealed partial class WorkerJson : JsonSerializerContext;

internal sealed class ComposeWorkerAdapter : IComposeBackend
{
    private const string Sdk = "5.8.1";

    internal static async Task<string> ResolveAsync(CancellationToken cancellationToken)
    {
        string? executable = Environment.GetEnvironmentVariable("CMWF_COMPOSE_WORKER");
        string? digest = Environment.GetEnvironmentVariable("CMWF_COMPOSE_WORKER_SHA256");
        if (executable is null && digest is null)
        {
            executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows()
                ? "cmwf-compose-v1.exe" : "cmwf-compose-v1");
            string sidecar = executable + ".sha256";
            if (File.Exists(sidecar) && new FileInfo(sidecar).Length <= 66)
            {
                digest = (await File.ReadAllTextAsync(sidecar, cancellationToken)).Trim();
            }
        }

        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable) ||
            digest is not { Length: 64 } || !File.Exists(executable))
        {
            throw new InvalidOperationException("Configure an absolute CMWF_COMPOSE_WORKER and CMWF_COMPOSE_WORKER_SHA256.");
        }

        await using FileStream binary = File.OpenRead(executable);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(binary, cancellationToken)) == digest
            ? executable
            : throw new InvalidDataException("Compose worker digest mismatch.");
    }

    public string[] Command(DockerExecutionSpec spec, string projectName, string directory,
        WorkspaceReadPaths paths, List<string>? arguments)
    {
        ComposeProject project = spec.Compose ?? new();
        if (spec.Compose is not null)
        {
            ComposeAdapter.RequireLocalProject(project, directory, paths);
        }

        string Resolve(string file) => paths.Require(Path.Combine(directory, file));
        WorkerRequest request = new(1, Sdk, spec.Kind.ToString(), projectName, spec.Endpoint, spec.DaemonId,
            spec.Service, [.. project.Files.Select(Resolve)], [.. project.Profiles],
            [.. project.EnvironmentFiles.Select(Resolve)], [.. arguments ?? []], spec.AuthorizeRemoval);
        string payload = JsonSerializer.Serialize(request, WorkerJson.Default.WorkerRequest);
        return payload.Length <= 24576
            ? ["--cmwf-compose-v1", payload]
            : throw new InvalidDataException("Compose worker request exceeds 24 KiB.");
    }

    internal static void Publish(ReadOnlySpan<byte> bytes, Stream stdout, DockerExecutionSpec spec,
        ProcessNodeReport result)
    {
        WorkerResponse? reply = JsonSerializer.Deserialize(bytes, WorkerJson.Default.WorkerResponse);
        if (reply is not { Protocol: 1, SDK: Sdk, ExitCode: >= 0 and <= 255, Output: not null } ||
            reply.Kind != spec.Kind.ToString())
        {
            throw new InvalidDataException("Incompatible Compose worker v1 response.");
        }

        stdout.Write(reply.Output);
        result.ExitCode = reply.ExitCode;
        if (reply.ExitCode != 0)
        {
            result.Status = "failed";
            result.Error = $"Compose service exited with code {reply.ExitCode}.";
        }
    }
}
