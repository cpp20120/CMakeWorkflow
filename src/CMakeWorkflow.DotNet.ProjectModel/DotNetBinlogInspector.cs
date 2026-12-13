using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Ecosystems;

namespace CMakeWorkflow.DotNet.ProjectModel;

/// <summary>Replays a binlog in the isolated framework-dependent worker bound to the selected SDK.</summary>
public static class DotNetBinlogInspector
{
    private const int MaximumResponseBytes = 32 * 1024 * 1024;
    private const int MaximumEvents = 500_000;

    /// <summary>Returns the bounded MSBuild event stream. Project and build metadata can contain sensitive values.</summary>
    public static Task<DotNetBinlogInspection> InspectAsync(EcosystemWorkspace workspace, string binlog,
        string dotnetExecutable, IReadOnlyDictionary<string, string> environment, string sdkVersion,
        CancellationToken cancellationToken = default) =>
        InspectAsync(workspace, binlog, dotnetExecutable, environment, sdkVersion, includeProjectMetadata: true,
            cancellationToken);

    /// <summary>Returns event kinds, IDs, timings and outcomes with workspace-controlled text omitted.</summary>
    public static Task<DotNetBinlogInspection> SummarizeAsync(EcosystemWorkspace workspace, string binlog,
        string dotnetExecutable, IReadOnlyDictionary<string, string> environment, string sdkVersion,
        CancellationToken cancellationToken = default) =>
        InspectAsync(workspace, binlog, dotnetExecutable, environment, sdkVersion, includeProjectMetadata: false,
            cancellationToken);

    private static async Task<DotNetBinlogInspection> InspectAsync(EcosystemWorkspace workspace, string binlog,
        string dotnetExecutable, IReadOnlyDictionary<string, string> environment, string sdkVersion,
        bool includeProjectMetadata, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sdkVersion);
        (string json, long bytes, string sha256) = await DotNetDiagnosticWorker.RunAsync(workspace, binlog,
            dotnetExecutable,
            environment, sdkVersion, includeProjectMetadata ? "--binlog" : "--binlog-metadata",
            512L * 1024 * 1024, MaximumResponseBytes, cancellationToken);
        DotNetBinlogInspection inspection =
            JsonSerializer.Deserialize(json, DotNetWorkflowJson.Default.DotNetBinlogInspection)
            ?? throw new InvalidDataException("MSBuild binary log worker returned no structured response.");
        return inspection.SchemaVersion != 1 || inspection.SourceBytes != bytes || inspection.Events.IsDefault ||
            inspection.Events.Length > MaximumEvents || inspection.Events.Any(item => item is null ||
                string.IsNullOrWhiteSpace(item.Kind) || item.Message is not { Length: 0 } ||
                (!includeProjectMetadata && (item.ProjectFile is not null || item.TargetName is not null ||
                                            item.DiagnosticCode is not null || item.EvaluatedProperties is not null ||
                                            item.TaskName is not (null or "Csc" or "Vbc" or "Fsc"))))
            ? throw new InvalidDataException("MSBuild binary log worker returned invalid structured evidence.")
            : (inspection with { SourceSha256 = sha256 });
    }
}