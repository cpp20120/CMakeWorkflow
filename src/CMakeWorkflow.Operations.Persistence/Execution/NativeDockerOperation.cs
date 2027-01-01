using System.Collections.Immutable;
using CMakeWorkflow.Contracts.Docker;
using Wire = Capnp.Generated.ProcessEvidence;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Canonical typed Docker provider payload; Docker API JSON is not part of admission identity.</summary>
internal static class NativeDockerOperation
{
    internal static void Write(Wire.DockerOperation.Builder wire, DockerExecutionSpec spec)
    {
        wire.SetKind(checked((ushort)spec.Kind));
        wire.SetBackend(checked((ushort)spec.Backend));
        wire.SetCleanupOnExit(spec.CleanupOnExit);
        wire.SetDaemonId(spec.DaemonId);
        wire.SetContext(spec.Context);
        wire.SetEndpoint(spec.Endpoint);
        wire.SetImage(spec.Image);
        wire.SetService(spec.Service);
        wire.SetDirectory(spec.Directory);
        wire.SetInspectOperationId(spec.InspectOperationId);
        wire.SetComposeLabels(spec.ComposeLabels);
        wire.SetAuthorizeRemoval(spec.AuthorizeRemoval);
        if (spec.Compose is { } project)
        {
            Wire.ComposeProject.Builder compose = wire.InitCompose();
            Wire.ComposeProject.FilesListBuilder files = compose.InitFiles(project.Files.Length);
            for (int i = 0; i < files.Count; i++)
            {
                files.Set(i, project.Files[i]);
            }

            Wire.ComposeProject.ProfilesListBuilder profiles = compose.InitProfiles(project.Profiles.Length);
            for (int i = 0; i < profiles.Count; i++)
            {
                profiles.Set(i, project.Profiles[i]);
            }

            Wire.ComposeProject.EnvironmentFilesListBuilder environment = compose.InitEnvironmentFiles(project.EnvironmentFiles.Length);
            for (int i = 0; i < environment.Count; i++)
            {
                environment.Set(i, project.EnvironmentFiles[i]);
            }
        }
    }

    internal static DockerExecutionSpec Read(Wire.DockerOperation.Reader wire)
    {
        return !Enum.IsDefined((DockerOperationKind)wire.Kind) || !Enum.IsDefined((DockerBackend)wire.Backend)
            ? throw new InvalidDataException("Invalid native Docker provider operation or backend.")
            : new((DockerOperationKind)wire.Kind)
            {
                Backend = (DockerBackend)wire.Backend,
                CleanupOnExit = wire.CleanupOnExit,
                DaemonId = wire.DecodeDaemonId(),
                Context = wire.DecodeContext(),
                Endpoint = wire.DecodeEndpoint(),
                Image = wire.DecodeImage(),
                Service = wire.DecodeService(),
                Directory = Text(wire.DecodeDirectory()),
                InspectOperationId = wire.DecodeInspectOperationId(),
                ComposeLabels = wire.ComposeLabels,
                AuthorizeRemoval = wire.AuthorizeRemoval,
                Compose = wire.HasCompose ? ReadProject(wire.Compose) : null
            };
    }

    private static ComposeProject ReadProject(Wire.ComposeProject.Reader project)
    {
        if (project.Files.Count > 128 || project.Profiles.Count > 128 || project.EnvironmentFiles.Count > 128 ||
            project.Files.Count + project.Profiles.Count + project.EnvironmentFiles.Count > 128)
        {
            throw new InvalidDataException("Native Compose project selection exceeds its field limits.");
        }

        ImmutableArray<string>.Builder files = ImmutableArray.CreateBuilder<string>(project.Files.Count);
        ImmutableArray<string>.Builder profiles = ImmutableArray.CreateBuilder<string>(project.Profiles.Count);
        ImmutableArray<string>.Builder environment = ImmutableArray.CreateBuilder<string>(project.EnvironmentFiles.Count);
        for (int i = 0; i < project.Files.Count; i++)
        {
            files.Add(Text(project.Files.Decode(i)));
        }

        for (int i = 0; i < project.Profiles.Count; i++)
        {
            profiles.Add(Text(project.Profiles.Decode(i)));
        }

        for (int i = 0; i < project.EnvironmentFiles.Count; i++)
        {
            environment.Add(Text(project.EnvironmentFiles.Decode(i)));
        }

        return new() { Files = files.MoveToImmutable(), Profiles = profiles.MoveToImmutable(), EnvironmentFiles = environment.MoveToImmutable() };
    }

    private static string Text(string? value) => value ?? throw new InvalidDataException("Missing native Docker provider field.");
}
