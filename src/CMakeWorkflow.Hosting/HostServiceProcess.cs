using System.Diagnostics;

namespace CMakeWorkflow.Host;

internal sealed record HostServiceProcessResult(int ExitCode, string Output, string Error);

internal static class HostServiceProcess
{
    internal static async Task<HostServiceProcessResult> RunAsync(string executable, IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment, bool interactive, CancellationToken ct)
    {
        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = !interactive,
            RedirectStandardError = !interactive
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
            {
                start.Environment[key] = value;
            }
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start service manager.");
        Task<string> stdout = interactive ? Task.FromResult("") : process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = interactive ? Task.FromResult("") : process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
            return new(process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            // Cancel the operator client, not the supervised service or an arbitrary process tree.
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // The client exited during cancellation. Inspect manager status before retrying.
                }
            }

            throw;
        }
    }

    internal static void RequireSuccess(HostServiceProcessResult result, string action)
    {
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Service manager {action} failed (exit {result.ExitCode}). " +
                                                result.Error.Trim() + " " + result.Output.Trim() +
                                                " Inspect manager status before retrying.");
        }
    }
}
