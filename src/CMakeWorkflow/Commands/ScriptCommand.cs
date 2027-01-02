using System.Text;
using CMakeWorkflow.Application;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Developer;
using CMakeWorkflow.Scripting;
using StreamJsonRpc;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Commands;

internal sealed class ScriptCommand(IWorkflowScriptService scripts)
{
    internal const string Usage = """
                                  CMakeWorkflow script compose[-binary] FILE.cs [--output-dir DIR] [--timeout-seconds N] [-- ARGS...]
                                  CMakeWorkflow script plan FILE.cs [HOST OPTIONS] [-- ARGS...]
                                  CMakeWorkflow script run FILE.cs --approve [--request-id ID] [HOST OPTIONS] [-- ARGS...]
                                  run-binary is an alias; run-legacy uses JSON ingress (historical persistence only on a historical ledger).

                                  Host options: --workspace DIR, --manifest-base RELATIVE_DIR, --results-dir HOST_DIR,
                                                --jobs N, --only NODE (repeatable), --no-history or --history-db HOST_FILE
                                  Use remote help for persistent local, OpenSSH and SSH.NET connection flags.
                                  Without connection flags, plan and run own a local Host for the command lifetime.
                                  These commands execute trusted C# on the controller.
                                  """;

    internal async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        if (args is [] or ["help"] or ["--help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        if (args is not
            [
                "compose" or "compose-binary" or "plan" or "run" or "run-binary" or "run-legacy", string source,
                .. string[] tail
            ])
        {
            throw new ArgumentException(Usage);
        }

        string action = args[0];
        string path = Path.GetFullPath(source);
        int split = Array.IndexOf(tail, "--");
        string[] scriptArguments = split < 0 ? [] : tail[(split + 1)..];
        string[] commandArguments = split < 0 ? tail : tail[..split];
        bool executes = action is "run" or "run-binary" or "run-legacy";
        bool approved = commandArguments.Contains("--approve", StringComparer.Ordinal);
        if (executes != approved)
        {
            throw new ArgumentException("Use --approve with script run or run-binary (or run-legacy).");
        }

        (string[] clean, HistoryPolicy? history) = CliHistory.Parse(
            [.. commandArguments.Where(value => value != "--approve")]);
        (Dictionary<string, string> values, List<string> only) = RemoteCommand.Parse("script", clean);
        TimeSpan timeout = TimeSpan.FromSeconds(RemoteCommand.Number(values, "--timeout-seconds", 300, 1, 3600));

        if (action is "compose" or "compose-binary")
        {
            if (values.Keys.Any(key => key is not ("--output-dir" or "--timeout-seconds")) ||
                only.Count != 0 || history is not null)
            {
                throw new ArgumentException(Usage);
            }

            string directory =
                Path.GetFullPath(RemoteCommand.Get(values, "--output-dir") ?? Path.GetDirectoryName(path)!);
            WorkflowManifest composed = await ComposeAsync(path, scriptArguments, timeout, ct);
            AuthoredWorkflowArtifact artifact = await scripts.ExportAsync(composed,
                new(directory, action == "compose-binary" ? ScriptArtifactFormat.CanonicalBinary : ScriptArtifactFormat.ExternalJson), ct);
            Console.WriteLine($"SHA-256 {artifact.Sha256}  {artifact.Path}");

            return 0;
        }

        int jobs = (int)RemoteCommand.Number(values, "--jobs", 1, 1, 4096);
        bool ownsHost = values.Keys.All(key => key is "--workspace" or "--request-id" or "--manifest-base" or
            "--results-dir" or "--jobs" or "--timeout-seconds");
        if (!ownsHost)
        {
            RemoteCommand.Validate("script", values);
        }

        if (!executes && values.ContainsKey("--request-id"))
        {
            throw new ArgumentException("--request-id applies to script run.");
        }

        string workspace = ownsHost
            ? Path.GetFullPath(RemoteCommand.Get(values, "--workspace") ?? Path.GetDirectoryName(path)!)
            : values["--workspace"];
        string requestId = ScriptExecutionRequest.ResolveRequestId(RemoteCommand.Get(values, "--request-id"));

        WorkflowManifest manifest = await ComposeAsync(path, scriptArguments, timeout, ct);
        ScriptExecutionFormat format = action == "run-legacy"
            ? ScriptExecutionFormat.HistoricalCMakeJson
            : ScriptExecutionFormat.CanonicalBinary;
        if (ownsHost && executes)
        {
            scripts.InitializeLocalWorkspaceForExecution(manifest, workspace, format);
        }

        await using LocalDeveloperHost? owned = ownsHost ? await LocalDeveloperHost.OpenAsync(workspace, ct) : null;
        await using CMakeWorkflowClient? connected = ownsHost ? null : await RemoteCommand.ConnectAsync(values, ct);
        CMakeWorkflowClient client = owned?.Client ?? connected!;
        string manifestBase = RemoteCommand.Get(values, "--manifest-base") ?? ".";
        string results = RemoteCommand.Get(values, "--results-dir") ?? ScriptExecutionRequest.DefaultResultsDirectory(requestId);
        ScriptPreparationRequest preparation = new(results, manifestBase, jobs, only, history);
        ScriptExecutionPlan? execution = executes
            ? await scripts.PrepareExecutionAsync(manifest, client.Workflows, new(requestId, preparation, format), ct)
            : null;
        ScriptPreparedWorkflow planned = execution?.Preparation ?? await scripts.PrepareAsync(manifest, client.Workflows, preparation, ct);
        PreparedWorkflow prepared = planned.Prepared;
        if (manifest.Domain == "process")
        {
            if (!executes)
            {
                await Console.Out.WriteLineAsync(Encoding.UTF8.GetString(manifest.CopyBytes()));
                return 0;
            }
        }
        else
        {
            Console.WriteLine(
                $"Manifest {prepared.Manifest}\nSHA-256 {prepared.ManifestSha256}\nResults {prepared.ResultsDirectory}");
            if (planned.Preflight is WorkflowPreflightResult preflight)
            {
                foreach (WorkflowPreflightNode node in preflight.Nodes)
                {
                    Console.WriteLine($"{node.Id}: {node.Kind} after [{string.Join(", ", node.Dependencies)}]");
                    foreach (WorkflowPreflightDiagnostic diagnostic in node.Diagnostics)
                    {
                        Console.WriteLine($"  {diagnostic.Severity}: {diagnostic.Message}");
                    }
                }

                if (!executes || !preflight.Valid)
                {
                    return preflight.Valid ? 0 : 1;
                }
            }
        }

        ScriptExecutionPlan admission = execution ?? throw new InvalidOperationException("Expected script execution plan.");
        await Console.Error.WriteLineAsync($"[CMakeWorkflow] Client request ID: {requestId}");
        await Console.Error.FlushAsync(ct);
        try
        {
            WorkflowOperation operation = await scripts.StartAsync(admission, client, ct);
            return await ObserveAsync(operation, owned, ct);
        }
        catch (ConnectionLostException) when (!ownsHost && !ct.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync($"[CMakeWorkflow] Reconnecting for request {requestId}.");
            await using CMakeWorkflowClient recovered = await RemoteCommand.ConnectAsync(values, ct);
            WorkflowOperation recoveredOperation = await scripts.RecoverAsync(admission, recovered, ct);
            return await ObserveAsync(recoveredOperation, null, ct);
        }
    }

    private async Task<WorkflowManifest> ComposeAsync(string path, string[] arguments, TimeSpan timeout,
        CancellationToken ct)
    {
        using Stream output = Console.OpenStandardOutput();
        using Stream error = Console.OpenStandardError();
        return await scripts.CompileAsync(new(path, arguments, timeout), output, error, ct);
    }

    private static async Task<int> ObserveAsync(WorkflowOperation operation, LocalDeveloperHost? owned,
        CancellationToken ct)
    {
        Console.WriteLine($"Operation {operation.OperationId}");
        string state = owned is null
            ? (await operation.WaitForCompletionAsync(ct: ct)).State
            : await ObserveOwnedAsync(operation, owned, ct);
        Console.WriteLine(state);
        return state switch { "succeeded" => 0, "canceled" => 130, _ => 1 };
    }

    private static async Task<string> ObserveOwnedAsync(WorkflowOperation operation, LocalDeveloperHost owned,
        CancellationToken ct)
    {
        OperationOverview overview = await owned.ObserveOwnedWorkflowAsync(operation.OperationId, ct);
        return overview.IsFinalized ? overview.Operation.State : "needs-attention";
    }
}