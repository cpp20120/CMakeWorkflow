using System.Globalization;

namespace CMakeWorkflow.Performance;

/// <summary>Independent production qualification cells. The baseline command is unchanged.</summary>
internal static class P1Campaign
{
    private sealed record Cell(string Name, string Mode, int Nodes, int Jobs, int Clients, int Operations,
        int Iterations, int Warmup, int RpcProbes);

    internal static async Task RunAsync(string[] args)
    {
        if (args is not [("smoke" or "durable" or "rpc" or "storage" or "all"), string host, string scratch, string output])
        {
            throw new ArgumentException("--p1 <smoke|durable|rpc|storage|all> NATIVE_CLI EXISTING_SCRATCH_ROOT NEW_OUTPUT_DIRECTORY");
        }

        host = Path.GetFullPath(host);
        scratch = Path.GetFullPath(scratch);
        output = Path.GetFullPath(output);
        if (!File.Exists(host) || !Directory.Exists(scratch))
        {
            throw new ArgumentException("Native CLI or scratch root does not exist.");
        }

        List<Cell> cells = [];
        if (args[0] == "smoke")
        {
            cells.Add(new("smoke-host", "host", 1, 1, 1, 2, 1, 0, 2));
            cells.Add(new("smoke-storage", "storage", 1, 1, 1, 1, 1, 0, 0));
        }
        if (args[0] is "durable" or "all")
        {
            foreach (int nodes in new[] { 1, 16, 64, 256, 1024, 4096 })
            {
                cells.Add(new(FormattableString.Invariant($"durable-{nodes}"), "host", nodes, 4, 1, 1, 3, 1, 0));
            }
        }
        if (args[0] is "rpc" or "all")
        {
            foreach (int clients in new[] { 1, 4, 8, 16 })
            {
                cells.Add(new(FormattableString.Invariant($"rpc-{clients}"), "host", 1, 1, clients, 128, 1, 0, 128));
            }
        }
        if (args[0] is "storage" or "all")
        {
            foreach (int nodes in new[] { 1, 16, 64, 256, 1024, 4096 })
            {
                cells.Add(new(FormattableString.Invariant($"storage-{nodes}"), "storage", nodes, 1, 1, 1, 5, 1, 0));
            }
        }

        using CancellationTokenSource stop = new();
        Console.CancelKeyPress += Cancel;
        try
        {
            OptionDirectory.Create(output);
            await Campaign.WriteJsonAsync(Path.Combine(output, "plan.json"), new { host, scratch, cells }, stop.Token);
            List<string> completed = [];
            foreach (Cell cell in cells)
            {
                stop.Token.ThrowIfCancellationRequested();
                List<string> options = ["--mode", cell.Mode, "--nodes", Number(cell.Nodes), "--jobs", Number(cell.Jobs),
                    "--clients", Number(cell.Clients), "--operations", Number(cell.Operations),
                    "--iterations", Number(cell.Iterations), "--warmup", Number(cell.Warmup),
                    "--rpc-probes", Number(cell.RpcProbes), "--scratch", scratch, "--cache", "warm",
                    "--timeout", "3600", "--output", Path.Combine(output, cell.Name)];
                if (cell.Mode == "host")
                {
                    options.AddRange(["--host", host, "--host-mode", "readytorun", "--reconnect", "true"]);
                }

                Options parsed = Options.Parse([.. options]);
                await Campaign.WriteJsonAsync(Path.Combine(output, "progress.json"),
                    new { completed, current = cell.Name }, stop.Token);
                await RunCellAsync(parsed, stop.Token);
                completed.Add(cell.Name);
                await Campaign.WriteJsonAsync(Path.Combine(output, "progress.json"),
                    new { completed, current = (string?)null }, stop.Token);
            }
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }

        void Cancel(object? sender, ConsoleCancelEventArgs signal)
        {
            signal.Cancel = true;
            stop.Cancel();
        }
    }

    private static async Task RunCellAsync(Options options, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Timeout));
        await Campaign.RunAsync(options, deadline);
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
