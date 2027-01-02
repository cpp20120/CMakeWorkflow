using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Core.Processes;

// A neutral process lifecycle backend. Callers prepare the process and stream
// destinations; this type only starts, drains, waits for and cleans up the child.
/// <summary>Owns one child process lifecycle, output pumps and supervision resources.</summary>
/// <remarks>
/// Caller prepares ProcessStartInfo and owns destination output streams. This backend owns the started process,
/// its redirected streams, pump tasks and platform supervision handles; it does not dispose caller destinations.
/// Cancellation/failure triggers termination and drain before return or propagation. Cleanup uses independent
/// waits after caller cancellation; termination failures are reported and do not prove descendant quiescence.
/// Primary, observer and cleanup failures are retained, aggregated when necessary.
/// </remarks>
internal static class WorkflowProcessBackend
{
    private const int CopyBufferSize = 81920;

    internal sealed record Specification(
        ProcessStartInfo StartInfo,
        Stream StandardOutput,
        Stream StandardError,
        Action<ProcessResourceUsage?>? ResourcesCompleted = null,
        Action<LifecycleObservation>? Observe = null)
    {
        internal ReadOnlyMemory<byte> StandardInput { get; init; }
    }

    internal enum LifecycleStage
    {
        Started = 1,
        IdentityObserved,
        CompletionObserved,
        TerminationRequested,
        TerminationConfirmed,
        OutcomeUnknown
    }

    internal sealed record LifecycleObservation(
        LifecycleStage Stage,
        int? ProcessId = null,
        long? StartUtcTicks = null,
        int? ExitCode = null,
        string? BirthToken = null);

    internal sealed record Outcome(int? ExitCode, Exception? StartError, ProcessResourceUsage? Resources = null);

    /// <summary>Starts, supervises and cleans up a child before publishing its outcome.</summary>
    /// <remarks>
    /// Output-pump and observer failures participate in supervision. Duration callbacks are invoked after safety cleanup.
    /// A missing executable can return StartError with null ExitCode; other failures can throw after cleanup.
    /// A successful return is not a durable checkpoint or finalization; the domain adapter persists that evidence.
    /// </remarks>
    /// <param name="specification">Caller-prepared launch settings and caller-owned writable output destinations.</param>
    /// <param name="heartbeat">Optional elapsed-time observer; null disables heartbeat callbacks.</param>
    /// <param name="durationCompleted">Elapsed execution observer invoked after cleanup when a duration was captured.</param>
    /// <param name="ct">Execution stop token; independent of the RPC that admitted durable work.</param>
    public static async Task<Outcome> RunAsync(Specification specification, Action<TimeSpan>? heartbeat,
        Action<TimeSpan> durationCompleted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Stopwatch processTimer = Stopwatch.StartNew();
        CopyState stdoutCopy = new();
        CopyState stderrCopy = new();
        List<Exception> observerFailures = [];
        List<Exception> cleanupFailures = [];
        Process process;
        try
        {
            process = Process.Start(specification.StartInfo)!;
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
        {
            return new(null, error);
        }

        if (process is null)
        {
            return new(null, new IOException("Process.Start returned null."));
        }

        ProcessResourceSampler resources = new(process.Id);
        using CancellationTokenSource resourceStop = new();
        Task resourceTask = Task.CompletedTask;
        WindowsProcessJob? windowsJob = null;
        CancellationTokenSource? heartbeatStop = null;
        CancellationTokenSource? operationWaitStop = null;
        CancellationTokenSource? pumpStop = null;
        Task heartbeatTask = Task.CompletedTask;
        Task? processWait = null;
        Task? copiesTask = null;
        bool copiesTaskObserved = false;
        bool durationEligible = false;
        bool completionObserved = false;
        int cleanupStarted = 0;
        Exception? primaryFailure = null;
        Outcome? outcome = null;
        TimeSpan elapsed = TimeSpan.Zero;

        try
        {
            // Preserve Windows Job Object supervision. Setup failures after
            // Process.Start are covered by the same cleanup path as execution.

#pragma warning disable CA2000 // These handles transfer into the monitored cleanup path, which stops workers and aggregates disposal failures.
            windowsJob = OperatingSystem.IsWindows() ? WindowsProcessJob.Attach(process) : null;
#pragma warning restore CA2000

            string? birthToken;
            if (specification.Observe is { } observer)
            {
                observer(new(LifecycleStage.Started));
                long? started = TryReadStartTicks(process);
                birthToken = ReadBirthToken(process);
                if (started is not null && birthToken is { } token)
                {
                    observer(new(LifecycleStage.IdentityObserved, process.Id, started, BirthToken: token));
                }
            }
            else
            {
                birthToken = ReadBirthToken(process);
            }

            resourceTask = resources.ObserveAsync(birthToken, resourceStop.Token);

#pragma warning disable CA2000 // These handles transfer into the monitored cleanup path, which stops workers and aggregates disposal failures.
            CancellationTokenSource heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
#pragma warning restore CA2000

            heartbeatStop = heartbeatCancellation;

#pragma warning disable CA2000 // These handles transfer into the monitored cleanup path, which stops workers and aggregates disposal failures.
            CancellationTokenSource operationWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
#pragma warning restore CA2000

            operationWaitStop = operationWaitCancellation;

#pragma warning disable CA2000 // These handles transfer into the monitored cleanup path, which stops workers and aggregates disposal failures.
            CancellationTokenSource pumpCancellation = new();
#pragma warning restore CA2000

            pumpStop = pumpCancellation;

            if (heartbeat is not null)
            {
                heartbeatTask = Task.Run(async () =>
                {
                    using PeriodicTimer timer = new(TimeSpan.FromSeconds(10));
                    try
                    {
                        while (await timer.WaitForNextTickAsync(heartbeatCancellation.Token))
                        {
                            try
                            {
                                heartbeat(processTimer.Elapsed);
                            }
                            catch (IOException)
                            {
                                /* Existing behavior treats a closed output sink as benign. */
                            }
                            catch (ObjectDisposedException)
                            {
                                /* Existing behavior treats a closed output sink as benign. */
                            }
                        }
                    }
                    catch (OperationCanceledException) when (heartbeatCancellation.IsCancellationRequested)
                    {
                    }
                }, CancellationToken.None);
            }

            // Start and retain each bounded pump separately. If stderr setup
            // fails, stdout is still known to cleanup and await.
            stdoutCopy.Task = PumpAsync(process.StandardOutput.BaseStream,
                specification.StandardOutput, stdoutCopy,
                () => Volatile.Read(ref cleanupStarted) != 0, stopToken: pumpCancellation.Token);
            stderrCopy.Task = PumpAsync(process.StandardError.BaseStream,
                specification.StandardError, stderrCopy,
                () => Volatile.Read(ref cleanupStarted) != 0, stopToken: pumpCancellation.Token);
            Task input = WriteInputAsync(process, specification.StandardInput, pumpCancellation.Token);
            Task copyJoin = Task.WhenAll(stdoutCopy.Task!, stderrCopy.Task!, input);
            copiesTask = copyJoin;
            durationEligible = true;
            Task processExit = process.WaitForExitAsync(operationWaitCancellation.Token);
            processWait = processExit;
            bool processExited = false;
            bool stdoutDone = false;
            bool stderrDone = false;
            bool inputDone = false;
            while (!processExited || !stdoutDone || !stderrDone || !inputDone)
            {
                List<Task> waiters = new(4);
                if (!processExited)
                {
                    waiters.Add(processExit);
                }

                if (!stdoutDone)
                {
                    waiters.Add(stdoutCopy.Task!);
                }

                if (!stderrDone)
                {
                    waiters.Add(stderrCopy.Task!);
                }

                if (!inputDone)
                {
                    waiters.Add(input);
                }

                Task completed;
                try
                {
                    completed = await Task.WhenAny(waiters).WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                    throw;
                }

                ct.ThrowIfCancellationRequested();

                if (!processExited && ReferenceEquals(completed, processExit))
                {
                    await processExit;
                    processExited = true;
                    specification.Observe?.Invoke(new(LifecycleStage.CompletionObserved, ExitCode: process.ExitCode));
                    completionObserved = true;
                }
                else if (!inputDone && ReferenceEquals(completed, input))
                {
                    await input;
                    inputDone = true;
                }
                else if (!stdoutDone && ReferenceEquals(completed, stdoutCopy.Task))
                {
                    await stdoutCopy.Task;
                    stdoutDone = true;
                }
                else if (!stderrDone && ReferenceEquals(completed, stderrCopy.Task))
                {
                    await stderrCopy.Task;
                    stderrDone = true;
                }
            }

            // Keep the original concurrent-copy completion contract and
            // cancellation behavior after the fail-fast lifecycle monitoring.
            await copyJoin.WaitAsync(ct);
            copiesTaskObserved = true;
            outcome = new(process.ExitCode, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException callerCancellation)
            {
                primaryFailure = callerCancellation;
            }
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            primaryFailure = error;
        }
#pragma warning restore CA1031


        elapsed = processTimer.Elapsed;
        processTimer.Stop();

        // First stop waiters and pumps, then clean up the child and streams.
        // Duration and resource callbacks run after safety cleanup.
        Volatile.Write(ref cleanupStarted, 1);
        TryCancel(heartbeatStop, cleanupFailures);
        TryCancel(operationWaitStop, cleanupFailures);

        bool processExitedDuringCleanup = false;
        bool terminationSucceeded = true;
        try
        {
            processExitedDuringCleanup = process.HasExited;
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            cleanupFailures.Add(error);
        }
#pragma warning restore CA1031


        bool terminationRequested = windowsJob is not null
            ? ct.IsCancellationRequested || !processExitedDuringCleanup
            : !processExitedDuringCleanup;

        void ObserveCleanup(LifecycleObservation evidence)
        {
            try
            {
                specification.Observe?.Invoke(evidence);
            }
#pragma warning disable CA1031 // An observer cannot suppress process cleanup.
            catch (Exception error)
            {
                observerFailures.Add(error);
            }
#pragma warning restore CA1031
        }

        if (terminationRequested)
        {
            ObserveCleanup(new(LifecycleStage.TerminationRequested));
        }

        if (windowsJob is not null && terminationRequested)
        {
            try
            {
                await windowsJob.TerminateAndWaitAsync(CancellationToken.None);
            }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
            catch (Exception error)
            {
                cleanupFailures.Add(error);
                terminationSucceeded = TryKillProcessTree(process, cleanupFailures);
            }
#pragma warning restore CA1031
        }
        else if (terminationRequested)
        {
            terminationSucceeded = TryKillProcessTree(process, cleanupFailures);
        }

        if (terminationSucceeded)
        {
            try
            {
                await process.WaitForExitAsync(CancellationToken.None);
                if (terminationRequested)
                {
                    ObserveCleanup(new(cleanupFailures.Count == 0
                        ? LifecycleStage.TerminationConfirmed
                        : LifecycleStage.OutcomeUnknown, ExitCode: process.ExitCode));
                }
                else if (!completionObserved && specification.Observe is not null)
                {
                    ObserveCleanup(new(LifecycleStage.CompletionObserved, ExitCode: process.ExitCode));
                }
            }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
            catch (Exception error)
            {
                cleanupFailures.Add(error);
                ObserveCleanup(new(LifecycleStage.OutcomeUnknown));
            }
#pragma warning restore CA1031
        }
        else
        {
            ObserveCleanup(new(LifecycleStage.OutcomeUnknown));
            // Do not wait without a bound on a process whose termination failed.
            cleanupFailures.Add(new InvalidOperationException(
                "Process termination failed; skipped an unbounded process wait."));
        }

        // Let the pumps drain through process termination first, matching the
        // original stream behavior. Stop any remaining blocked pump only after
        // the child has been terminated or the termination failure is recorded.
        TryCancel(pumpStop, cleanupFailures);
        bool copiesIncomplete = (stdoutCopy.Task is not null && !stdoutCopy.Task.IsCompleted)
                                || (stderrCopy.Task is not null && !stderrCopy.Task.IsCompleted);
        if (copiesIncomplete)
        {
            TryCloseStandardOutput(process, cleanupFailures);
            TryCloseStandardError(process, cleanupFailures);
        }

        await ObservePumpForCleanupAsync(stdoutCopy, pumpStop, primaryFailure, observerFailures,
            cleanupFailures);
        await ObservePumpForCleanupAsync(stderrCopy, pumpStop, primaryFailure, observerFailures,
            cleanupFailures);

        if (copiesTask is not null && !copiesTaskObserved)
        {
            try
            {
                await copiesTask;
            }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
            catch
            {
                // Observe the aggregate after handling individual stream failures.
            }
#pragma warning restore CA1031
        }

        if (processWait is not null)
        {
            try
            {
                await processWait;
            }
            catch (OperationCanceledException) when (operationWaitStop?.IsCancellationRequested == true)
            {
            }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
            catch (Exception error)
            {
                AddUniqueFailure(cleanupFailures, primaryFailure, observerFailures, error);
            }
#pragma warning restore CA1031
        }

        if (windowsJob is not null)
        {
            try
            {
                windowsJob.Dispose();
            }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
            catch (Exception error)
            {
                cleanupFailures.Add(error);
            }
#pragma warning restore CA1031
        }

        TryDispose(pumpStop, cleanupFailures);
        TryDispose(operationWaitStop, cleanupFailures);
        await resourceStop.CancelAsync();
        await resourceTask;
        if (outcome is not null)
        {
            outcome = outcome with { Resources = resources.Result };
        }

        try
        {
            process.Dispose();
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            cleanupFailures.Add(error);
        }
#pragma warning restore CA1031


        // The timer value preserves the old duration measurement boundary, but
        // callbacks run only after process, stream and supervision cleanup.
        if (heartbeatStop is not null)
        {
            try
            {
                await heartbeatTask;
            }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
            catch (Exception error)
            {
                observerFailures.Add(error);
            }
#pragma warning restore CA1031
        }

        if (durationEligible)
        {
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
            try
            {
                specification.ResourcesCompleted?.Invoke(resources.Result);
            }
            catch (Exception error)
            {
                observerFailures.Add(error);
            }

            try
            {
                durationCompleted(elapsed);
            }
            catch (Exception error)
            {
                observerFailures.Add(error);
            }
#pragma warning restore CA1031
        }

        TryDispose(heartbeatStop, cleanupFailures);

        ThrowFailures(primaryFailure, observerFailures, cleanupFailures);
        return outcome ?? throw new InvalidOperationException("Process execution produced no outcome.");
    }

    // Linux Process.StartTime uses a wall-clock conversion which can differ
    // between observers. The kernel's start counter is stable for this boot.
    internal static string? ReadBirthToken(Process process)
    {
        if (!OperatingSystem.IsLinux())
        {
            return TryReadStartTicks(process)?.ToString(CultureInfo.InvariantCulture);
        }

        try
        {
            string boot = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
            string stat = File.ReadAllText(FormattableString.Invariant($"/proc/{process.Id}/stat"));
            int nameEnd = stat.LastIndexOf(')');
            if (nameEnd < 0 || !Guid.TryParseExact(boot, "D", out Guid bootId))
            {
                return null;
            }

            // The token following the command is field 3. Start time is field 22.
            string[] fields = stat[(nameEnd + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 19 && ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture,
                out ulong start)
                ? FormattableString.Invariant($"{bootId:D}:{start}")
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static long? TryReadStartTicks(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static async Task PumpAsync(Stream source, Stream destination, CopyState state, Func<bool> cleanupStarted,
        CancellationToken stopToken)
    {
        try
        {
            if (!destination.CanWrite)
            {
                throw new InvalidOperationException("The prepared process output stream is not writable.");
            }
        }
        catch
        {
            state.FailurePhase = PumpPhase.Write;
            throw;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            while (true)
            {
                int count;
                try
                {
                    count = await source.ReadAsync(buffer.AsMemory(0, CopyBufferSize), stopToken);
                }
                catch
                {
                    state.FailurePhase = PumpPhase.Read;
                    state.FailureDuringInternalStop = stopToken.IsCancellationRequested;
                    state.FailureDuringCleanup = cleanupStarted();
                    throw;
                }

                if (count == 0)
                {
                    return;
                }

                try
                {
                    await destination.WriteAsync(buffer.AsMemory(0, count), stopToken);
                }
                catch
                {
                    state.FailurePhase = PumpPhase.Write;
                    state.FailureDuringInternalStop = stopToken.IsCancellationRequested;
                    throw;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task ObservePumpForCleanupAsync(CopyState state,
        CancellationTokenSource? pumpStop, Exception? primary,
        List<Exception> observers, List<Exception> cleanupFailures)
    {
        if (state.Task is null)
        {
            return;
        }

        try
        {
            await state.Task;
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            bool stoppedInternally = pumpStop?.IsCancellationRequested == true;
            bool expectedInternalTokenCancellation = stoppedInternally && IsPumpCancellation(error, pumpStop);
            bool expectedReadTeardown = state.FailurePhase == PumpPhase.Read
                                        && (state.FailureDuringInternalStop || state.FailureDuringCleanup)
                                        && (error is IOException or ObjectDisposedException);
            if (expectedInternalTokenCancellation || expectedReadTeardown)
            {
                return;
            }

            AddUniqueFailure(cleanupFailures, primary, observers, error);
        }
#pragma warning restore CA1031
    }

    private static bool IsPumpCancellation(Exception error, CancellationTokenSource? pumpStop) =>
        error is OperationCanceledException canceled
        && pumpStop is not null
        && canceled.CancellationToken == pumpStop.Token;

    private static bool TryKillProcessTree(Process process, List<Exception> failures)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            return true;
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            failures.Add(error);
            return false;
        }
#pragma warning restore CA1031
    }

    private static void TryCancel(CancellationTokenSource? source, List<Exception> failures)
    {
        if (source is null)
        {
            return;
        }

        try
        {
            source.Cancel();
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            failures.Add(error);
        }
#pragma warning restore CA1031
    }

    private static void TryDispose(CancellationTokenSource? disposable, List<Exception> failures)
    {
        if (disposable is null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            failures.Add(error);
        }
#pragma warning restore CA1031
    }

    private static async Task WriteInputAsync(Process process, ReadOnlyMemory<byte> input,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!input.IsEmpty)
            {
                await process.StandardInput.BaseStream.WriteAsync(input, cancellationToken);
            }
        }
        finally
        {
            process.StandardInput.Close();
        }
    }

    private static void TryCloseStandardOutput(Process process, List<Exception> failures)
    {
        try
        {
            process.StandardOutput.Close();
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            failures.Add(error);
        }
#pragma warning restore CA1031
    }

    private static void TryCloseStandardError(Process process, List<Exception> failures)
    {
        try
        {
            process.StandardError.Close();
        }
#pragma warning disable CA1031 // This failure boundary records or aggregates the primary and cleanup failures before returning a domain result.
        catch (Exception error)
        {
            failures.Add(error);
        }
#pragma warning restore CA1031
    }

    private static void AddUniqueFailure(List<Exception> target, Exception? primary,
        List<Exception> observers, Exception error)
    {
        if (ReferenceEquals(error, primary) || observers.Any(observer => ReferenceEquals(observer, error))
                                            || target.Any(existing => ReferenceEquals(existing, error)))
        {
            return;
        }

        target.Add(error);
    }

    private static void ThrowFailures(Exception? primary, List<Exception> observers,
        List<Exception> cleanup)
    {
        List<Exception> failures = [];
        if (primary is not null)
        {
            failures.Add(primary);
        }

        failures.AddRange(observers);
        failures.AddRange(cleanup);
        if (failures.Count == 0)
        {
            return;
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        throw new AggregateException("Process execution and cleanup reported multiple failures.", failures);
    }

    private enum PumpPhase
    {
        Read,
        Write
    }

    private sealed class CopyState
    {
        public Task? Task { get; set; }
        public PumpPhase? FailurePhase { get; set; }
        public bool FailureDuringInternalStop { get; set; }
        public bool FailureDuringCleanup { get; set; }
    }
}