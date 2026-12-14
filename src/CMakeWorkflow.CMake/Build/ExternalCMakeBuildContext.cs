using CMakeWorkflow.CMake.Execution;

namespace CMakeWorkflow.CMake.Build;

public sealed class ExternalCMakeBuildContext : ICMakeBuildContext
{
    public async Task<BuiltArtifact> EnsureBuiltAsync(CMakeTargetRef target, CancellationToken cancellationToken)
    {
        (CMakeTargetRef resolved, string executable, CMakeBuildCommand command) =
            await PrepareAsync(target, cancellationToken);
        await ProcessRunner.RunAsync(executable, command.Arguments, command.WorkingDirectory, cancellationToken);
        return await CMakeFileApi.ResolveExecutableAsync(resolved, cancellationToken);
    }

    internal static async Task<(CMakeTargetRef Target, string Executable, CMakeBuildCommand Command)> PrepareAsync(
        CMakeTargetRef target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ObservedBuildContext observed = await CMakeInspection.InspectAsync(target.BuildDirectory, cancellationToken);
        target = CMakeInspection.Resolve(new RequestedBuildContext(target.BuildDirectory, target.Configuration),
            observed, target.Target);
        _ = CMakeInspection.RequireTarget(observed, target, executableOnly: true);
        CMakeBuildCommand command = await CMakeBuildCommand.CreateAsync(target, cancellationToken);
        return (target, observed.CMakeExecutable ?? "cmake", command);
    }
}