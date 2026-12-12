using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

namespace CMakeWorkflow.DotNet.MSBuildWorker;

/// <summary>Replays MSBuild's supported binary log event stream without loading MSBuild into Host.</summary>
internal static class BinlogWorker
{
    private const int MaximumEvents = 500_000;
    private const int MaximumText = 32_768;
    private const int MaximumResponseBytes = 32 * 1024 * 1024;

    internal static int Run(string binlogPath, TextWriter output, TextWriter error)
    {
        try
        {
            string path = Path.GetFullPath(binlogPath);
            FileInfo file = new(path);
            if (!file.Exists || file.Length is < 1 or > 512L * 1024 * 1024)
            {
                throw new InvalidDataException("MSBuild binary log must exist and be at most 512 MiB.");
            }

            List<BinlogEvent> events = [];
            int responseBytes = 0;
            BinaryLogReplayEventSource source = new();
            source.AnyEventRaised += (_, args) =>
            {
                if (events.Count >= MaximumEvents)
                {
                    throw new InvalidDataException("MSBuild binary log exceeds the event limit.");
                }
                string message = args.Message ?? string.Empty;
                responseBytes = checked(responseBytes + (Math.Min(message.Length, MaximumText) * 6) + 512);
                if (responseBytes > MaximumResponseBytes)
                {
                    throw new InvalidDataException("MSBuild binary log inspection exceeds the 32 MiB response limit.");
                }
                events.Add(new(args.GetType().Name, args.Timestamp, args.BuildEventContext?.NodeId,
                    args.BuildEventContext?.ProjectContextId, args.BuildEventContext?.TargetId,
                    args.BuildEventContext?.TaskId, Truncate(message), args is BuildWarningEventArgs or BuildErrorEventArgs));
            };
            source.Replay(path);
            DotNetBinlogInspection inspection = new(1, file.Length, [.. events.Select(item => new DotNetBinlogEvent(
                item.Kind, item.Timestamp, item.NodeId, item.ProjectContextId, item.TargetId, item.TaskId, item.Message, item.Diagnostic))]);
            byte[] response = JsonSerializer.SerializeToUtf8Bytes(inspection,
                DotNetWorkflowJson.Default.DotNetBinlogInspection);
            if (response.Length > MaximumResponseBytes)
            {
                throw new InvalidDataException("MSBuild binary log inspection exceeds the 32 MiB response limit.");
            }
            output.Write(System.Text.Encoding.UTF8.GetString(response));
            return 0;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            error.WriteLine(JsonSerializer.Serialize(new BinlogDiagnostic("binlog-replay-failed", Truncate(exception.Message))));
            return 1;
        }
    }

    private static string Truncate(string? value) => string.IsNullOrEmpty(value) ? string.Empty :
        value.Length <= MaximumText ? value : value[..MaximumText];

    private sealed record BinlogEvent(string Kind, DateTime Timestamp, int? NodeId, int? ProjectContextId,
        int? TargetId, int? TaskId, string Message, bool Diagnostic);
    private sealed record BinlogDiagnostic(string Code, string Message);
}
