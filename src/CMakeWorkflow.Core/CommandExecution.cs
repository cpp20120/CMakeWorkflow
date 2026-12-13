using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

#if !EXPERIMENT_SDK
using CMakeWorkflow.Core.Processes;
#endif

#if EXPERIMENT_SDK
namespace CMakeWorkflow.Client.Experiments;
#else
namespace CMakeWorkflow.Core;
#endif

#if EXPERIMENT_SDK
internal
#else
public
#endif
    static class CommandExecution
{
    public static Task<CommandResult> RunAsync(
        string executable, IEnumerable<string> arguments, string workingDirectory,
        TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment,
        CancellationToken cancellationToken) =>
        RunAsync(executable, arguments, workingDirectory, timeout, environment, outputEncoding: null,
            cancellationToken);

    public static async Task<CommandResult> RunAsync(
        string executable, IEnumerable<string> arguments, string workingDirectory,
        TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment,
        Encoding? outputEncoding, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        ProcessStartInfo start = CreateStartInfo(executable, arguments, workingDirectory, environment, outputEncoding);
        using Process process = Process.Start(start)
                                ?? throw new IOException($"Could not start {executable}.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            string outText = await stdout;
            string errText = await stderr;
            return new CommandResult(process.ExitCode, outText + errText, true, process.Id,
                outText, errText);
        }

        string standardOutput = await stdout;
        string standardError = await stderr;
        return new CommandResult(process.ExitCode, standardOutput + standardError, false,
            process.Id, standardOutput, standardError);
    }

#if !EXPERIMENT_SDK
    /// <summary>Runs a supervised command and rejects output exceeding either UTF-8 capture limit in bytes.</summary>
    public static async Task<CommandResult> RunBoundedAsync(
        string executable, IEnumerable<string> arguments, string workingDirectory,
        TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment,
        int maximumStdoutBytes, int maximumStderrBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumStdoutBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumStderrBytes);
        using CancellationTokenSource outputLimit = new();
        using CancellationTokenSource deadline =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, outputLimit.Token);
        deadline.CancelAfter(timeout);
        using BoundedCapture stdout = new(maximumStdoutBytes, outputLimit);
        using BoundedCapture stderr = new(maximumStderrBytes, outputLimit);
        ProcessStartInfo start = CreateStartInfo(executable, arguments, workingDirectory, environment, Encoding.UTF8);
        start.RedirectStandardInput = true;

        int exitCode;
        bool timedOut = false;
        try
        {
            WorkflowProcessBackend.Outcome outcome = await WorkflowProcessBackend.RunAsync(
                new(start, stdout, stderr), null, static _ => { }, deadline.Token);
            exitCode = outcome.ExitCode ?? throw new IOException($"Could not start {executable}.", outcome.StartError);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                 outputLimit.IsCancellationRequested)
        {
            throw new InvalidDataException("Command output exceeded its capture limit.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                 deadline.IsCancellationRequested)
        {
            timedOut = true;
            exitCode = -1;
        }

        if (outputLimit.IsCancellationRequested)
        {
            throw new InvalidDataException("Command output exceeded its capture limit.");
        }

        string standardOutput = stdout.GetText();
        string standardError = stderr.GetText();
        return new(exitCode, standardOutput + standardError, timedOut, Stdout: standardOutput, Stderr: standardError);
    }

    private sealed class BoundedCapture(int maximumBytes, CancellationTokenSource stop) : MemoryStream
    {
        internal string GetText() => Encoding.UTF8.GetString(GetBuffer(), 0, (int)Length);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken =
            default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long required = Length + buffer.Length;
            if (required > maximumBytes)
            {
                await stop.CancelAsync();
                return;
            }

            if (required > Capacity)
            {
                Capacity = (int)Math.Min(Math.Max(required, Math.Max(256, Capacity * 2L)), maximumBytes);
            }

            Write(buffer.Span);
        }
    }
#endif

    private static ProcessStartInfo CreateStartInfo(string executable, IEnumerable<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? environment, Encoding? outputEncoding)
    {
        ProcessStartInfo start = new(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = outputEncoding,
            StandardErrorEncoding = outputEncoding
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach ((string key, string? value) in environment)
            {
                start.Environment[key] = value;
            }
        }

        return start;
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using FileStream stream = File.OpenRead(path);

        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }
}