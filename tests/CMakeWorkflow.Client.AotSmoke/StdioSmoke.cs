using System.Diagnostics;
using System.IO.Pipelines;

namespace CMakeWorkflow.Client.AotSmoke;

internal static class StdioSmoke
{
    internal static async Task RunAsync(string hostExecutable, string workspace, CancellationToken ct)
    {
        if (System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault)
        {
            throw new InvalidOperationException("The stdio smoke must use the source-generated SDK serializer.");
        }

        // Cancellation after argument validation transfers and closes streams even without a Host.
        using MemoryStream input = new();
        using MemoryStream output = new();
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        try
        {
            await using CMakeWorkflowClient unexpected = await CMakeWorkflowClient.ConnectStreamsAsync(input, output, workspace, canceled.Token);
            throw new InvalidOperationException("Canceled stream connection succeeded.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested)
        {
            if (input.CanRead || output.CanWrite)
            {
                throw new InvalidOperationException("Canceled stream connection retained transport ownership.");
            }
        }

        // A silent peer accepts bytes but never acknowledges initialize. The
        // caller's deadline must close both explicit stream halves without
        // depending on a cooperative remote cancellation response.
        Pipe fromHost = new();
        Pipe toHost = new();
        using Stream receive = fromHost.Reader.AsStream();
        using Stream send = toHost.Writer.AsStream();
        using CancellationTokenSource handshakeDeadline = new(TimeSpan.FromMilliseconds(250));
        try
        {
            await using CMakeWorkflowClient unexpected = await CMakeWorkflowClient.ConnectStreamsAsync(receive, send, workspace, handshakeDeadline.Token);
            throw new InvalidOperationException("Silent stream connection succeeded.");
        }
        catch (OperationCanceledException) when (handshakeDeadline.IsCancellationRequested)
        {
            // Expected: the local deadline, not the peer, ended initialize.
        }
        finally
        {
            await fromHost.Writer.CompleteAsync();
            await toHost.Reader.CompleteAsync();
        }

        ProcessStartInfo start = new(Path.GetFullPath(hostExecutable))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("host");
        start.ArgumentList.Add("serve");
        start.ArgumentList.Add("--stdio");
        using Process host = Process.Start(start) ?? throw new InvalidOperationException("Private stdio Host did not start.");
        Task<string> diagnostics = host.StandardError.ReadToEndAsync(ct);
        try
        {
            await using (CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectStreamsAsync(
                             host.StandardOutput.BaseStream, host.StandardInput.BaseStream, workspace, ct))
            {
                if (client.Host.ProtocolVersion != 1 || client.Host.ProcessId != host.Id)
                {
                    throw new InvalidOperationException("The NativeAOT stdio connection bound a different Host.");
                }

                _ = await client.Operations.ListAsync(ct: ct);
            }

            await host.WaitForExitAsync(ct);
            if (host.ExitCode != 0)
            {
                throw new InvalidOperationException("Private stdio Host did not drain: " + await diagnostics);
            }

            Console.WriteLine("PASS NativeAOT package stream handshake, operations RPC, cancellation and Host drain.");
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill(entireProcessTree: true);
                await host.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
