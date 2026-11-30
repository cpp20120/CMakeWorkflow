using System.Diagnostics;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Client;
using CMakeWorkflow.Client.Transport;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Performance;

internal static class SshCampaign
{
    internal static async Task<object> RunAsync(SyntheticDag dag, Options options, CancellationToken ct)
    {
        SshHostOptions connection = options.Ssh!;
        string workspace = connection.Workspace.TrimEnd('/');
        string runId = "p5-" + Guid.NewGuid().ToString("N");
        long start = Stopwatch.GetTimestamp();
        await using CMakeWorkflowClient client = await CMakeWorkflowClient.ConnectSshAsync(connection, ct);
        double sessionMs = Measurement.ElapsedMs(start);
        start = Stopwatch.GetTimestamp();
        byte[] frame = CapnpWire.Frame(CapnpWire.Canonicalize(ProductionWorkflowCodec.Encode(dag.Document(options.RemoteBuild!))));
        double encodeMs = Measurement.ElapsedMs(start);
        int expected = dag.Selection.Length == 0 ? dag.Spec.Nodes : Engine.Plan(dag, dag.Document(options.RemoteBuild!));
        List<HostOperationSample> operations = [];
        for (int i = options.Cache == "warm" ? -1 : 0; i < options.Operations; i++)
        {
            string requestId = FormattableString.Invariant($"{runId}-{i}");
            string results = workspace + "/" + requestId;
            start = Stopwatch.GetTimestamp();
            PreparedWorkflow prepared = await client.Workflows.PrepareBinaryManifestAsync(frame, results, ct: ct);
            ExecutionStartOptions request = new(BinaryWorkflowSubmission.Domain, requestId, prepared.Manifest,
                prepared.ManifestSha256, dag.Spec.Jobs, prepared.ResultsDirectory)
            {
                Only = dag.Selection.Length == 0 ? null : [.. dag.Selection.Select(index => dag.Ids[index])],
                HistoryPolicy = new(HistoryPolicyMode.ExplicitDatabase, workspace + "/" + runId + "-history.sqlite")
            };
            double prepareMs = Measurement.ElapsedMs(start);
            start = Stopwatch.GetTimestamp();
            WorkflowOperation operation = await client.Executions.StartAsync(request, ct);
            double admissionMs = Measurement.ElapsedMs(start);
            HostOperationSample sample = await HostCampaign.ObserveAsync(operation, client.History, i, expected, frame.Length,
                prepareMs, admissionMs, start, ct);
            if (i >= 0)
            {
                operations.Add(sample);
            }

            if (i == 0 && options.Reconnect)
            {
                await using CMakeWorkflowClient resumed = await CMakeWorkflowClient.ConnectSshAsync(connection, ct);
                OperationSnapshot found = await resumed.Operations.FindAsync(requestId, ct);
                if (found.OperationId != sample.OperationId)
                {
                    throw new InvalidDataException("The SSH reconnect did not find the accepted operation.");
                }
            }
        }

        return new
        {
            sessionMs,
            encodeMs,
            client.Host.ProtocolVersion,
            operations,
            hostResources = (ResourceSample?)null,
            startupMs = (double?)null,
            storageEpoch = (int?)null,
            cache = "Persistent remote application and OS cache state is uncontrolled."
        };
    }
}
