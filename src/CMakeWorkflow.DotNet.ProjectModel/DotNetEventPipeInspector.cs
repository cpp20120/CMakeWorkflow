using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.DotNet.ProjectModel;

/// <summary>Decodes a private snapshot of a Workspace EventPipe trace in the isolated managed diagnostic worker.</summary>
public static class DotNetEventPipeInspector
{
    public static async Task<DotNetEventPipeInspection> InspectAsync(EcosystemWorkspace workspace, string trace,
        string dotnetExecutable, IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken = default)
    {
        (string json, long bytes, string sha256) = await DotNetDiagnosticWorker.RunAsync(workspace, trace,
            dotnetExecutable,
            environment, sdkVersion: null, "--eventpipe", 256L * 1024 * 1024, 8 * 1024 * 1024, cancellationToken);
        DotNetEventPipeInspection evidence =
            JsonSerializer.Deserialize(json, DotNetWorkflowJson.Default.DotNetEventPipeInspection)
            ?? throw new InvalidDataException("EventPipe worker returned no managed runtime evidence.");
        return evidence.SchemaVersion != 1 || evidence.Format != "nettrace" || evidence.SourceBytes != bytes ||
            evidence.SourceSha256 != sha256 || evidence.EventsRead is < 0 or > 250_000 || evidence.EventsLost < 0 ||
            evidence.EventCounts is null || evidence.CpuStackSamples.IsDefault ||
            evidence.CpuStackSamples.Length > 128 ||
            evidence.RuntimeCounters.IsDefault || evidence.RuntimeCounters.Length > 1024
            ? throw new InvalidDataException("EventPipe worker returned invalid structured evidence.")
            : evidence;
    }
}