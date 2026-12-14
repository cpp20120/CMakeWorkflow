using System.Diagnostics;
using CMakeWorkflow.Core;

internal static class CampaignFaultFixture
{
    internal static async Task<string> RunAsync(string cli, string root, string[] arguments, CancellationToken ct)
    {
        CommandResult command = await CommandExecution.RunAsync(cli, arguments, root,
            TimeSpan.FromMinutes(1), null, ct);
        return command.ExitCode == 0 && !command.TimedOut
            ? command.Output.Trim()
            : throw new UnreachableException(string.Join(" ", arguments) + ": " + command.Output + command.Stderr);
    }

    internal static async Task InterruptAsync(string cli, string root, string[] arguments, string point,
        CancellationToken ct,
        string? operation = null, Func<Task>? beforeKill = null)
    {
        string marker = Path.Combine(root, Guid.NewGuid().ToString("N"));
        ProcessStartInfo start = new(Path.GetFullPath(cli))
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["CMAKEWORKFLOW_TEST_FAULT"] = point;
        start.Environment["CMAKEWORKFLOW_TEST_MARKER"] = marker;
        if (operation is null)
        {
            _ = start.Environment.Remove("CMAKEWORKFLOW_TEST_NODE");
        }
        else
        {
            start.Environment["CMAKEWORKFLOW_TEST_NODE"] = operation;
        }

        using Process child = Process.Start(start) ?? throw new UnreachableException("Cannot start recovery fixture.");
        try
        {
            while (!File.Exists(marker) && !child.HasExited)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            }

            if (child.HasExited || !File.Exists(marker))
            {
                throw new UnreachableException($"Fault CLI missed {point}/{operation}: " +
                                               await child.StandardOutput.ReadToEndAsync(ct) +
                                               await child.StandardError.ReadToEndAsync(ct));
            }

            if (beforeKill is not null)
            {
                await beforeKill();
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            await child.WaitForExitAsync(CancellationToken.None);
        }
    }
}