using System.ComponentModel;
using System.Diagnostics;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Toolchains;

namespace CMakeWorkflow.CMake.Execution;

public static class ProcessRunner
{
    public static async Task RunAsync(string file, IReadOnlyList<string> args, string workingDirectory,
        CancellationToken ct)
    {
        int exitCode = await RunExitCodeAsync(file, args, workingDirectory, ct);
        RequireSuccess(file, exitCode);
    }

    internal static async Task<int> RunExitCodeAsync(string file, IReadOnlyList<string> args, string workingDirectory,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ProcessStartInfo info = new(file)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
            // Inherit standard streams: this allows normal IDE/terminal logs and avoids pipe deadlocks.
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            RedirectStandardInput = false
        };
        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        BuildTreeOwnership.PropagateTo(info);

        Process started;
        try
        {
            started = Process.Start(info)
                      ?? throw new MissingWorkflowToolException(file, new IOException("Process.Start returned null."));
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
        {
            throw new MissingWorkflowToolException(file, error);
        }

        using Process process = started;
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            throw;
        }

        return process.ExitCode;
    }

    internal static void RequireSuccess(string file, int exitCode)
    {
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"Process '{file}' failed with exit code {exitCode}.");
        }
    }
}