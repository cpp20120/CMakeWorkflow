using System.Diagnostics;
using System.Globalization;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Execution;
using CMakeWorkflow.Core.Processes;

namespace CMakeWorkflow.Performance;

internal sealed record EngineResult(int Selected, int Succeeded, int Failed, int Blocked, int Canceled,
    int Launched, int PeakActiveProcesses, int ProcessResourceObservations, double? SumSampledChildCpuMs);

internal sealed class Engine(SyntheticDag dag)
{
    private readonly ExecutionPlan<int> plan = new(CreatePlan(dag));

    private static ExecutionNode<int>[] CreatePlan(SyntheticDag dag)
    {
        HashSet<int> selected = [];
        Stack<int> pending = new(dag.Selection);
        while (pending.TryPop(out int index))
        {
            if (selected.Add(index))
            {
                foreach (int parent in dag.Parents[index])
                {
                    pending.Push(parent);
                }
            }
        }

        return [.. dag.Ids.Select((id, index) => new ExecutionNode<int>(id, dag.Dependencies[id], dag.IsExclusive(index), index))
            .Where(node => dag.Selection.Length == 0 || selected.Contains(node.Payload))];
    }

    internal async Task<EngineResult> RunAsync(string? worker, string? directory, CancellationToken ct)
    {
        Workload spec = dag.Spec;
        Dictionary<string, ExecutionStatus> state = plan.Nodes.ToDictionary(node => node.Id,
            _ => ExecutionStatus.Pending, StringComparer.Ordinal);
        using CancellationTokenSource admission = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(admission.Token);
        object processLock = new();
        int active = 0, launched = 0, peak = 0, executions = 0, samples = 0;
        double sampledChildCpuMs = 0;
        await ExecutionScheduler.RunAsync(plan, spec.Jobs, stop,
            new ExecutionSchedulerHooks<int, ExecutionStatus, int>
            {
                GetStatus = id => state[id],
                Conflicts = static (_, _) => false,
                ResourceIds = node => dag.Resource(node.Payload) is int resource ? [resource] : [],
                MarkCanceled = node => state[node.Id] = ExecutionStatus.Canceled,
                MarkBlocked = node => state[node.Id] = ExecutionStatus.Blocked,
                BeforeReserve = static (_, _) => Task.CompletedTask,
                Reserve = node =>
                {
                    state[node.Id] = ExecutionStatus.Running;
                    return node.Payload;
                },
                PersistCheckpoint = static () => Task.CompletedTask,
                ConfirmDispatch = static _ => Task.CompletedTask,
                BeforeExecute = static (_, _) => Task.CompletedTask,
                Execute = worker is null ? ExecuteInProcessAsync : ExecuteProcessAsync,
                AfterExecute = static (_, _) => Task.CompletedTask,
                Complete = Complete,
                DrainInFlight = Complete
            }, admission.Token);

        EngineResult result = new(plan.Nodes.Count, Count(ExecutionStatus.Succeeded), Count(ExecutionStatus.Failed),
            Count(ExecutionStatus.Blocked), Count(ExecutionStatus.Canceled), launched, peak, samples,
            samples == 0 ? null : sampledChildCpuMs);
        return result.Succeeded + result.Failed + result.Blocked + result.Canceled != result.Selected ||
            (spec.FailEvery == 0 && spec.CancelAfter is null && !ct.IsCancellationRequested &&
             (result.Succeeded != result.Selected || (worker is not null && result.Launched != result.Selected))) ||
            active != 0 || peak > spec.Jobs
            ? throw new InvalidDataException("Execution counts or process lifecycle did not match the workload.")
            : result;
        int Count(ExecutionStatus status) => state.Values.Count(value => value == status);
        void Complete(ExecutionNode<int> node, ExecutionStatus status) => state[node.Id] = status;

        void SignalCancellation()
        {
            if (Interlocked.Increment(ref executions) == spec.CancelAfter)
            {
                admission.Cancel();
            }
        }

        async Task<ExecutionStatus> ExecuteInProcessAsync(ExecutionNode<int> node, int index, CancellationToken token)
        {
            SignalCancellation();
            try
            {
                if (spec.DurationMs > 0)
                {
                    await Task.Delay(spec.DurationMs, token);
                }

                return token.IsCancellationRequested ? ExecutionStatus.Canceled :
                    spec.Fails(index) ? ExecutionStatus.Failed : ExecutionStatus.Succeeded;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return ExecutionStatus.Canceled;
            }
        }

        async Task<ExecutionStatus> ExecuteProcessAsync(ExecutionNode<int> node, int index, CancellationToken token)
        {
            ProcessStartInfo info = new(worker!)
            {
                WorkingDirectory = directory!,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string argument in WorkerArguments(dag, directory!, index))
            {
                info.ArgumentList.Add(argument);
            }

            bool running = false;
            try
            {
                WorkflowProcessBackend.Outcome outcome = await WorkflowProcessBackend.RunAsync(
                    new(info, Stream.Null, Stream.Null, ResourcesCompleted: ObserveResources, Observe: ObserveLifecycle),
                    heartbeat: null, static _ => { }, token);
                if (outcome.StartError is { } error)
                {
                    throw new IOException("Worker launch failed.", error);
                }

                int expectedExitCode = spec.Fails(index) ? 1 : 0;
                if (outcome.ExitCode != expectedExitCode)
                {
                    throw new InvalidDataException($"Worker exited {outcome.ExitCode}, expected {expectedExitCode}.");
                }

                if (spec.Artifacts > 0)
                {
                    string artifactDir = Path.Combine(directory!, dag.Ids[index]);
                    FileInfo[] artifacts = new DirectoryInfo(artifactDir).GetFiles();
                    if (artifacts.Length != spec.Artifacts || artifacts.Any(file => file.Length != spec.ArtifactBytes))
                    {
                        throw new InvalidDataException("Unexpected worker artifacts.");
                    }
                }

                return expectedExitCode == 0 ? ExecutionStatus.Succeeded : ExecutionStatus.Failed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return ExecutionStatus.Canceled;
            }
            void ObserveLifecycle(WorkflowProcessBackend.LifecycleObservation observation)
            {
                if (observation.Stage == WorkflowProcessBackend.LifecycleStage.Started)
                {
                    lock (processLock)
                    {
                        running = true;
                        launched++;
                        peak = Math.Max(peak, ++active);
                    }

                    SignalCancellation();
                }
                else if (running && observation.Stage is WorkflowProcessBackend.LifecycleStage.CompletionObserved
                    or WorkflowProcessBackend.LifecycleStage.TerminationConfirmed)
                {
                    lock (processLock)
                    {
                        running = false;
                        active--;
                    }
                }
            }
        }

        void ObserveResources(ProcessResourceUsage? usage)
        {
            if (usage?.CpuSeconds is double cpu)
            {
                lock (processLock)
                {
                    samples++;
                    sampledChildCpuMs += cpu * 1000;
                }
            }
        }
    }

    internal static string[] WorkerArguments(SyntheticDag dag, string directory, int index) =>
    [
        Number(dag.Spec.DurationMs), Number(dag.Spec.PayloadBytes), Number(dag.Spec.Artifacts),
        Number(dag.Spec.ArtifactBytes), Path.Combine(directory, dag.Ids[index]), dag.Spec.Fails(index) ? "1" : "0"
    ];

    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);

    internal static int Plan(SyntheticDag dag, WorkflowDocument document) => WorkflowPlanner.ValidateGraph(
        document, [.. dag.Selection.Select(index => dag.Ids[index])]).Ordered.Count;
}
