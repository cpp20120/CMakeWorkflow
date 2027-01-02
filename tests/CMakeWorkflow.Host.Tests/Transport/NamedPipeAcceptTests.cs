using System.Diagnostics;
using System.IO.Pipes;
using CMakeWorkflow.Host.Transport;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static class NamedPipeAcceptTests
{
    internal static async Task RunAsync()
    {
        Check(HostServer.IsAbandonedPipeClient(new IOException("client closed", unchecked((int)0x800700E8))),
            "ERROR_NO_DATA is a disconnected prospective client");
        Check(!HostServer.IsAbandonedPipeClient(new IOException("same diagnostic text", unchecked((int)0x80070005))) &&
            !HostServer.IsAbandonedPipeClient(new IOException("broken pipe", unchecked((int)0x8007006D))),
            "Other IO failures are not swallowed");

        await VerifyCanceledAcceptAsync();
        if (OperatingSystem.IsWindows())
        {
            await VerifyAbandonedAcceptAsync();
        }

        Console.WriteLine("Named pipe accept error classification PASS" +
            (OperatingSystem.IsWindows() ? "; real early-disconnect retry and subsequent client PASS" : ""));
    }

    private static async Task VerifyAbandonedAcceptAsync()
    {
        string name = "cmwf-accept-" + Guid.NewGuid().ToString("N");
        int attempts = 0;
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource secondReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<NamedPipeServerStream> accepting = HostServer.WaitForClientPipeAsync(() =>
        {
            NamedPipeServerStream pipe = new(name, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    // Deterministic Win32 race: ConnectNamedPipe has not yet been
                    // called on this instance. The peer connects then closes.
                    using NamedPipeClientStream abandoned = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                    abandoned.Connect(1000);
                }
                else
                {
                    _ = secondReady.TrySetResult();
                }

                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }, deadline.Token);

        // A failed listener must propagate immediately instead of disguising
        // the accept exception as a readiness timeout.
        Task first = await Task.WhenAny(accepting, secondReady.Task).WaitAsync(deadline.Token);
        if (first == accepting)
        {
            await using NamedPipeServerStream premature = await accepting;
            throw new UnreachableException("Abandoned peer was returned as a usable client.");
        }

        await using NamedPipeClientStream client = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(deadline.Token);
        await using NamedPipeServerStream accepted = await accepting;
        Check(attempts == 2 && accepted.IsConnected, "Fresh listener accepted the next client");
        Console.WriteLine("Abandoned peer discarded; fresh pipe accepted the next client.");
        byte[] payload = [0xA5];
        byte[] received = new byte[1];
        // With the default zero-sized pipe buffers, a Windows write may wait
        // for its peer's read. Issue both operations before awaiting either.
        await Task.WhenAll(accepted.ReadExactlyAsync(received, deadline.Token).AsTask(),
            client.WriteAsync(payload, deadline.Token).AsTask());
        Check(received[0] == 0xA5, "Next client transfers actual binary bytes");
    }

    private static async Task VerifyCanceledAcceptAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        try
        {
            await using NamedPipeServerStream impossible = await HostServer.WaitForClientPipeAsync(
                () => throw new UnreachableException("Cancellation must not create another pipe"), canceled.Token);
            throw new UnreachableException("Canceled accept succeeded.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
            // Expected: retry respects cancellation.
        }
    }

    private static void Check(bool success, string description)
    {
        if (!success)
        {
            throw new UnreachableException(description);
        }
    }
}
