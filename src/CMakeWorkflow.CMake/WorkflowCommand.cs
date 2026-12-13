using System.Text.Json;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Core;

namespace CMakeWorkflow.CMake;

public static class WorkflowCommand
{
    internal static async Task<int> RunPreparedAsync(WorkflowDocument document, string originalPath, string output,
        IWorkflowOperationExecutor? extension, Action<string>? onRunDirectory, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, WorkflowDefinitionJson.Default.WorkflowDocument);
        byte[] native = StandaloneWorkflowEvidence.EncodeManifest(document);
        WorkflowPlan plan = await WorkflowPlanner.LoadDocumentAsync(originalPath, document,
            StandaloneWorkflowEvidence.Hex(bytes), [], null, ct);
        PlanDiagnostic? error = plan.Nodes.SelectMany(node => node.Diagnostics)
            .FirstOrDefault(item => item.Severity == "Error");
        if (error is not null)
        {
            throw new InvalidOperationException(error.Message);
        }

        Dictionary<string, WorkflowToolchainRuntime> toolchains = new(WorkflowPlanner.PathComparer);
        await StandaloneWorkflowAdmission.PublishAsync(output, null, plan, 1, native, toolchains, ct);
        using StandaloneWorkflowEvidence evidence = StandaloneWorkflowEvidence.Open(output, writable: true);
        StandaloneWorkflowEvidence.Input input = evidence.ReadInput();
        await StandaloneWorkflowAdmission.VerifyPlanAsync(evidence, input, plan, toolchains, ct);
        onRunDirectory?.Invoke(output);
        (int code, _) = await WorkflowRunner.RunWithEventJournalAsync(plan, 1, output, ct,
            extension, toolchains: toolchains, checkpoint: evidence.Persistence(input));
        return code;
    }

    public static async Task<int> ExecuteAsync(string command, string[] args, CancellationToken ct,
        IWorkflowOperationExecutor? extension = null, Action<string>? onRunDirectory = null,
        IWorkflowToolchainProvider? toolchainProvider = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            throw new ArgumentException("workflow plan/run requires a JSON file.");
        }

        List<string> only = [];
        int jobs = 1;
        string? results = null, controller = null;
        bool json = false;
        string? resumeDirectory = null;
        for (int i = 1; i < args.Length; ++i)
        {
            if (args[i] == "--json")
            {
                json = true;
                continue;
            }

            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"Missing value for {args[i]}.");
            }

            switch (args[i])
            {
                case "--only": only.Add(args[++i]); break;
                case "--jobs":
                    if (!int.TryParse(args[++i], out jobs) || jobs <= 0)
                    {
                        throw new ArgumentException("--jobs must be a positive integer.");
                    }

                    break;
                case "--results-dir": results = args[++i]; break;
                case "--resume-dir": resumeDirectory = args[++i]; break;
                case "--controller-build-dir": controller = args[++i]; break;
                default: throw new ArgumentException($"Invalid workflow option: {args[i]}");
            }
        }

        if (resumeDirectory is not null && (command != "run" || only.Count != 0 || results is not null))
        {
            throw new ArgumentException("--resume-dir only supports workflow run without --only/--results-dir.");
        }

        using StandaloneWorkflowEvidence? retained =
            resumeDirectory is not null && StandaloneWorkflowEvidence.Exists(resumeDirectory)
                ? StandaloneWorkflowEvidence.Open(resumeDirectory, writable: true)
                : null;
        StandaloneWorkflowEvidence.Input? admitted = retained?.ReadInput();
        byte[]? encoded = null;
        WorkflowPlan plan;
        if (admitted is not null)
        {
            if (!WorkflowPlanner.PathComparer.Equals(Path.GetFullPath(args[0]), admitted.Source) ||
                (controller is not null &&
                 !WorkflowPlanner.PathComparer.Equals(Path.GetFullPath(controller), admitted.Controller)))
            {
                throw new InvalidDataException("Resume source or controller differs from admission.");
            }

            plan = await StandaloneWorkflowAdmission.LoadPlanAsync(admitted, retained!.ReadCheckpoint(admitted).Report,
                ct);
        }
        else if (command == "run" && resumeDirectory is null)
        {
            byte[] bytes = await File.ReadAllBytesAsync(args[0], ct);
            WorkflowDocument document =
                JsonSerializer.Deserialize(bytes, WorkflowDefinitionJson.Default.WorkflowDocument)
                ?? throw new InvalidDataException("Empty workflow document.");
            encoded = StandaloneWorkflowEvidence.EncodeManifest(document);
            plan = await WorkflowPlanner.LoadDocumentAsync(args[0], document, StandaloneWorkflowEvidence.Hex(bytes),
                only, controller, ct);
        }
        else
        {
            plan = await WorkflowPlanner.LoadAsync(args[0], only, controller, ct);
        }

        if (json && command == "plan")
        {
            WorkflowPlanView view = WorkflowQueries.PlanView(plan);
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(view,
                Serialization.WorkflowProtocolJson.Default.WorkflowPlanView));
        }
        else
        {
            foreach (PlannedNode node in plan.Nodes)
            {
                await Console.Error.WriteLineAsync(
                    $"{node.Definition.Id}: {node.Definition.Kind} {node.Target.Target} " +
                    $"[{node.Target.BuildDirectory}] requested-config={node.Requested.Configuration ?? "<unspecified>"} " +
                    $"requested-preset={node.Requested.ConfigurePreset ?? "<unspecified>"} " +
                    $"observed={node.Observed.State} configs=[{string.Join(", ", node.Observed.Configurations)}] " +
                    $"after=[{string.Join(", ", node.Dependencies)}] resources=[{string.Join(", ", node.Definition.Resources)}]" +
                    (node.Definition.Exclusive ? " exclusive" : ""));
                foreach (PlanDiagnostic diagnostic in node.Diagnostics)
                {
                    await Console.Error.WriteLineAsync($"  {diagnostic.Severity}: {diagnostic.Message}");
                }
            }
        }

        if (!json || command == "run")
        {
            await Console.Error.WriteLineAsync(
                "Scheduling: operations sharing a physical build tree or named resource conflict; exclusive nodes conflict with all nodes. Plain IDE/Ninja builds do not participate in tool locks.");
        }

        // Both plan and run must reject a known-invalid selected graph *before*
        // creating result files, acquiring leases or launching independent branches.
        // A configure predecessor can defer checks to runtime (Severity=Runtime).
        PlannedNode[] errors = [.. plan.Nodes.Where(n => n.Diagnostics.Any(d => d.Severity == "Error"))];
        if (errors.Length != 0)
        {
            if (command == "run")
            {
                await Console.Error.WriteLineAsync(
                    $"[CMakeWorkflow] Preflight rejected {errors.Length} node(s); no operations were launched.");
            }

            return 1;
        }

        if (command == "plan")
        {
            return 0;
        }

        results ??= Path.Combine(Path.GetDirectoryName(plan.File)!, "out", "workflow-runs");
        string output = resumeDirectory is null
            ? Path.Combine(Path.GetFullPath(results), $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}")
            : Path.GetFullPath(resumeDirectory);
        IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains =
            await WorkflowToolchainAdmission.ResolveAsync(plan, toolchainProvider, ct);
        _ = Directory.CreateDirectory(output);
        if (encoded is not null)
        {
            await StandaloneWorkflowAdmission.PublishAsync(output, controller, plan, jobs, encoded, toolchains, ct);
        }

        onRunDirectory?.Invoke(output);
        await Console.Error.WriteLineAsync($"[CMakeWorkflow] Results: {output}");
        using StandaloneWorkflowEvidence? created = encoded is null
            ? null
            : StandaloneWorkflowEvidence.Open(output, writable: true);
        StandaloneWorkflowEvidence? evidence = retained ?? created;
        if (evidence is null)
        {
            return await WorkflowRunner.RunAsync(plan, jobs, output, ct, extension, json, resume: true,
                toolchains: toolchains);
        }

        StandaloneWorkflowEvidence.Input input = admitted ?? evidence.ReadInput();
        await StandaloneWorkflowAdmission.VerifyPlanAsync(evidence, input, plan, toolchains, ct);
        (int code, _) = await WorkflowRunner.RunWithEventJournalAsync(plan, admitted?.Jobs ?? jobs, output, ct,
            extension, json, resume: admitted is not null, toolchains: toolchains,
            checkpoint: evidence.Persistence(input));
        return code;
    }
}