using System.Security.Cryptography;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.ComposeWorker;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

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
                ? "cmwf-compose-v2.exe" : "cmwf-compose-v2");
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
        byte[] frame = EncodeRequest(spec, projectName, [.. project.Files.Select(Resolve)], [.. project.Profiles],
            [.. project.EnvironmentFiles.Select(Resolve)], [.. arguments ?? []]);
        string payload = Convert.ToBase64String(frame);
        return payload.Length <= 24576
            ? ["--cmwf-compose-v2", payload]
            : throw new InvalidDataException("Compose worker request exceeds 24 KiB encoded arguments.");
    }

    internal static byte[] EncodeRequest(DockerExecutionSpec spec, string projectName, string[] files, string[] profiles,
        string[] envFiles, string[] arguments)
    {
        MessageBuilder message = new(CapnpWire.Limits);
        Wire.WorkerRequest.Builder request = Wire.WorkerRequest.InitRoot(message);
        request.SetProtocol(2);
        request.SetSdk(Sdk);
        request.SetKind(checked((ushort)spec.Kind));
        request.SetProject(projectName);
        request.SetEndpoint(spec.Endpoint);
        request.SetDaemonId(spec.DaemonId);
        request.SetService(spec.Service);
        request.SetAuthorizeRemoval(spec.AuthorizeRemoval);
        Wire.WorkerRequest.FilesListBuilder wireFiles = request.InitFiles(files.Length);
        for (int i = 0; i < wireFiles.Count; i++)
        {
            wireFiles.Set(i, files[i]);
        }

        Wire.WorkerRequest.ProfilesListBuilder wireProfiles = request.InitProfiles(profiles.Length);
        for (int i = 0; i < wireProfiles.Count; i++)
        {
            wireProfiles.Set(i, profiles[i]);
        }

        Wire.WorkerRequest.EnvironmentFilesListBuilder wireEnvironment = request.InitEnvironmentFiles(envFiles.Length);
        for (int i = 0; i < wireEnvironment.Count; i++)
        {
            wireEnvironment.Set(i, envFiles[i]);
        }

        Wire.WorkerRequest.ArgumentsListBuilder wireArguments = request.InitArguments(arguments.Length);
        for (int i = 0; i < wireArguments.Count; i++)
        {
            wireArguments.Set(i, arguments[i]);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    internal static void Publish(ReadOnlySpan<byte> bytes, Stream stdout, DockerExecutionSpec spec,
        ProcessNodeReport result)
    {
        Wire.WorkerResponse.Reader reply = Wire.WorkerResponse.ReadRoot(FrameCodec.Read(bytes, CapnpWire.Limits));
        if (reply.Protocol != 2 || reply.DecodeSdk() != Sdk || reply.ExitCode > 255 ||
            reply.Kind != (ushort)spec.Kind || !reply.HasOutput || reply.Output.Length > 5 * 1024 * 1024)
        {
            throw new InvalidDataException("Incompatible Compose worker v2 response.");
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
