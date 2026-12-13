using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

namespace CMakeWorkflow.DotNet.MSBuildWorker;

/// <summary>Replays MSBuild's supported binary log event stream without loading MSBuild into Host.</summary>
internal static class BinlogWorker
{
    private const int MaximumEvents = 500_000;
    private const int MaximumText = 1024;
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

            List<DotNetBinlogEvent> events = [];
            int responseBytes = 0;
            BinaryLogReplayEventSource source = new();
            source.AnyEventRaised += (_, args) =>
            {
                if (events.Count >= MaximumEvents)
                {
                    throw new InvalidDataException("MSBuild binary log exceeds the event limit.");
                }
                DotNetBinlogEvent evidence = Project(args);
                int textSize = (evidence.ProjectFile?.Length ?? 0) + (evidence.TargetName?.Length ?? 0) +
                    (evidence.TaskName?.Length ?? 0) + (evidence.DiagnosticCode?.Length ?? 0) +
                    (evidence.EvaluatedProperties?.Sum(property => property.Key.Length + property.Value.Length + 16) ?? 0);
                responseBytes = checked(responseBytes + (textSize * 6) + 512);
                if (responseBytes > MaximumResponseBytes)
                {
                    throw new InvalidDataException("MSBuild binary log inspection exceeds the 32 MiB response limit.");
                }
                events.Add(evidence);
            };
            source.Replay(path);
            DotNetBinlogInspection inspection = new(1, file.Length, [.. events]);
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
            // MSBuild errors may embed arbitrary event text or command-line values.
            error.WriteLine("binlog-replay-failed");
            return 1;
        }
    }

    private static DotNetBinlogEvent Project(BuildEventArgs args)
    {
        BuildEventContext? context = args.BuildEventContext;
        DotNetBinlogEvent item = new(args.GetType().Name, args.Timestamp, context?.NodeId, context?.ProjectContextId,
            context?.TargetId, context?.TaskId, string.Empty, args is BuildWarningEventArgs or BuildErrorEventArgs)
        {
            SubmissionId = context?.SubmissionId,
            ProjectInstanceId = context?.ProjectInstanceId
        };
        // Avoid projecting free-text event messages, environment records, imported source,
        // arbitrary property values or command lines. These can contain credentials verbatim.
        return args switch
        {
            ProjectStartedEventArgs started => item with
            {
                ProjectFile = Bound(started.ProjectFile),
                ParentProjectContextId = started.ParentProjectBuildEventContext?.ProjectContextId,
                EvaluatedProperties = SelectedProperties(started.Properties)
            },
            ProjectFinishedEventArgs finished => item with { ProjectFile = Bound(finished.ProjectFile), Succeeded = finished.Succeeded },
            TargetStartedEventArgs started => item with { ProjectFile = Bound(started.ProjectFile), TargetName = Bound(started.TargetName) },
            TargetFinishedEventArgs finished => item with
            {
                ProjectFile = Bound(finished.ProjectFile), TargetName = Bound(finished.TargetName), Succeeded = finished.Succeeded
            },
            TargetSkippedEventArgs skipped => item with { TargetName = Bound(skipped.TargetName), TargetSkipReason = skipped.SkipReason.ToString() },
            TaskStartedEventArgs started => item with { ProjectFile = Bound(started.ProjectFile), TaskName = Bound(started.TaskName) },
            TaskFinishedEventArgs finished => item with
            {
                ProjectFile = Bound(finished.ProjectFile), TaskName = Bound(finished.TaskName), Succeeded = finished.Succeeded
            },
            TaskCommandLineEventArgs invocation when invocation.TaskName is "Csc" or "Vbc" or "Fsc" => item with
            {
                TaskName = invocation.TaskName, CompilerInvocationObserved = true
            },
            BuildErrorEventArgs error => item with
            {
                ProjectFile = Bound(error.ProjectFile), DiagnosticCode = Bound(error.Code),
                DiagnosticLine = error.LineNumber, DiagnosticColumn = error.ColumnNumber
            },
            BuildWarningEventArgs warning => item with
            {
                ProjectFile = Bound(warning.ProjectFile), DiagnosticCode = Bound(warning.Code),
                DiagnosticLine = warning.LineNumber, DiagnosticColumn = warning.ColumnNumber
            },
            _ => item
        };
    }

    private static ImmutableSortedDictionary<string, string>? SelectedProperties(IEnumerable? properties)
    {
        if (properties is null)
        {
            return null;
        }

        ImmutableSortedDictionary<string, string>.Builder selected = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (object property in properties)
        {
            if (property is DictionaryEntry { Key: string name, Value: string value } &&
                name is "Configuration" or "Platform" or "TargetFramework" or "RuntimeIdentifier" &&
                value.Length is > 0 and <= 128 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or ' '))
            {
                selected[name] = value;
            }
        }
        return selected.Count > 0 ? selected.ToImmutable() : null;
    }

    private static string? Bound(string? value) => string.IsNullOrEmpty(value) ? null :
        value.Length <= MaximumText ? value : value[..MaximumText];
}
