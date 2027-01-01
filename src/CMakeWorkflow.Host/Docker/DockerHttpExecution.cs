using System.Globalization;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;
using static CMakeWorkflow.Contracts.Docker.DockerOperationKind;

namespace CMakeWorkflow.Host.Execution;

internal static class DockerHttpExecution
{
    internal static async Task RunAsync(ProcessWorkflowNode node, ProcessWorkflowManifest manifest,
        IReadOnlyDictionary<string, ProcessNodeReport> reports, WorkspaceReadPaths paths, string output,
        ProcessRunPersistence? persistence, ProcessNodeReport reserved, ProcessNodeReport result,
        CancellationToken cancellationToken)
    {
        DockerExecutionSpec spec = node.Docker!;
        string operation = persistence?.OperationId ?? output;
        string name = DockerProcessAdapter.Identity(operation);
        string target = await DockerResourceIdentity.ResolveAsync(node, manifest, reports, paths, output,
            operation, cancellationToken);
        using EngineHttp engine = new(spec.Endpoint!);
        await using FileStream stdout = new(paths.Require(Path.Combine(output, reserved.Stdout!)),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await using FileStream stderr = new(paths.Require(Path.Combine(output, reserved.Stderr!)),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        EngineCapabilities caps = await engine.ConnectAsync(spec.DaemonId, cancellationToken);
        string? text;
        int exit = 0;
        switch ((spec.Kind, spec.Backend))
        {
            case (DockerOperationKind.Version, DockerBackend.EngineHttp):
                text = JsonSerializer.Serialize(caps, EngineJson.Default.EngineCapabilities);
                break;
            case (ImageBuild, DockerBackend.EngineHttp):
            case (ImagePull, DockerBackend.EngineHttp):
            case (ImageInspect, DockerBackend.EngineHttp):
                if (spec.Kind == ImageBuild)
                {
                    byte[] context = await EngineHttp.ArchiveAsync(paths, spec.Directory, cancellationToken);
                    await engine.BuildAsync(spec.Image!, name, context, cancellationToken);
                }
                else if (spec.Kind == ImagePull)
                {
                    await engine.PullAsync(spec.Image!, spec.Endpoint!, caps.ID, cancellationToken);
                }

                text = JsonSerializer.Serialize(await engine.InspectImageAsync(spec.Image!, cancellationToken),
                    EngineJson.Default.String);
                break;
            case (NetworkCreate, DockerBackend.EngineHttp):
            case (ContainerCreate, DockerBackend.EngineHttp):
                DockerIntent? intent = spec.CleanupOnExit
                    ? persistence?.Store.ArmDockerCleanup(operation, node.Id) ??
                      throw new InvalidOperationException("Automatic cleanup requires native durable execution.")
                    : null;
                text = await engine.CreateAsync(spec, name, intent?.Token ?? Guid.NewGuid().ToString("N"),
                    [.. node.Arguments ?? []], cancellationToken);
                if (intent is not null)
                {
                    persistence!.Store.RecordDockerState(intent, "running", text);
                }

                break;
            case (VolumeCreate, DockerBackend.EngineHttp):
                await engine.CreateVolumeAsync(target, name, cancellationToken);
                text = target;
                break;
            case (VolumeInspect, DockerBackend.EngineHttp):
                await engine.VerifyVolumeAsync(target, name, cancellationToken);
                text = name + " " + target;
                break;
            case (VolumeRemove, DockerBackend.EngineHttp):
                await engine.DeleteVolumeAsync(target, name, cancellationToken);
                text = target;
                break;
            case (ContainerLogs, DockerBackend.EngineHttp):
            case (ContainerExec, DockerBackend.EngineHttp):
            case (ContainerRemove, DockerBackend.EngineHttp):
            case (NetworkRemove, DockerBackend.EngineHttp):
            case (NetworkInspect, DockerBackend.EngineHttp):
            case (ContainerInspect, DockerBackend.EngineHttp):
            case (ContainerStart, DockerBackend.EngineHttp):
            case (ContainerStop, DockerBackend.EngineHttp):
            case (ContainerWait, DockerBackend.EngineHttp):
                bool network = spec.Kind is NetworkInspect or NetworkRemove;
                EngineObject? found = await engine.InspectAsync(network, target, cancellationToken);
                if (found is null || found.Id != target || found.Name != name || found.Owner != name)
                {
                    throw new InvalidDataException("Docker object identity mismatch.");
                }

                text = found.Id + " " + found.State;
                if (spec.Kind == ContainerExec)
                {
                    exit = await engine.ExecuteAsync(target, [.. node.Arguments!], stdout, stderr, cancellationToken);
                    text = null;
                }
                else if (spec.Kind == ContainerLogs)
                {
                    await engine.LogsAsync(target, stdout, stderr, cancellationToken);
                    text = null;
                }
                else if (spec.Kind is ContainerRemove or NetworkRemove)
                {
                    await engine.DeleteStoppedAsync(network, target, cancellationToken);
                }
                else if (spec.Kind == ContainerStart)
                {
                    await engine.StartAsync(target, cancellationToken);
                }
                else if (spec.Kind == ContainerStop)
                {
                    await engine.StopAsync(target, cancellationToken);
                }
                else if (spec.Kind == ContainerWait)
                {
                    exit = await engine.WaitAsync(target, cancellationToken);
                    text = exit.ToString(CultureInfo.InvariantCulture);
                }

                break;
            default:
                throw new InvalidOperationException("Unsupported Docker HTTP operation.");
        }

        if (text is not null)
        {
            await stdout.WriteAsync(Encoding.UTF8.GetBytes(text + "\n"), cancellationToken);
        }

        await stdout.FlushAsync(cancellationToken);
        result.Artifacts = [await DockerCapture.PublishEvidenceAsync(paths, output, reserved.Stdout!, cancellationToken)];
        result.Status = exit == 0 ? "succeeded" : "failed";
        result.Error = exit == 0 ? null : "Container exited with code " + exit.ToString(CultureInfo.InvariantCulture);
        result.ExitCode = exit;
    }
}
