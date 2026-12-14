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

    internal static int Run(string binlogPath, bool includeProjectMetadata, TextWriter output, TextWriter error)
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

                DotNetBinlogEvent evidence = Project(args, includeProjectMetadata);
                int textSize = (evidence.ProjectFile?.Length ?? 0) + (evidence.TargetName?.Length ?? 0) +
                               (evidence.TaskName?.Length ?? 0) + (evidence.DiagnosticCode?.Length ?? 0) +
                               (evidence.EvaluatedProperties?.Sum(property =>
                                   property.Key.Length + property.Value.Length + 16) ?? 0);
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
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException
                                              or InvalidOperationException)
        {
            // MSBuild errors may embed arbitrary event text or command-line values.
            error.WriteLine("binlog-replay-failed");
            return 1;
        }
    }

    private static DotNetBinlogEvent Project(BuildEventArgs args, bool includeProjectMetadata)
    {
        BuildEventContext? context = args.BuildEventContext;
        DotNetBinlogEvent item = new(EventKind(args), args.Timestamp, context?.NodeId, context?.ProjectContextId,
            context?.TargetId, context?.TaskId, string.Empty, args is BuildWarningEventArgs or BuildErrorEventArgs)
        {
            SubmissionId = context?.SubmissionId,
            ProjectInstanceId = context?.ProjectInstanceId
        };

        // A workflow artifact includes only fixed event labels, IDs and outcomes.
        // The separate explicit inspection can show bounded names and selected properties.
        string? ReadMetadata(string? value) => includeProjectMetadata ? Bound(value) : null;
        return args switch
        {
            ProjectStartedEventArgs started => item with
            {
                ProjectFile = ReadMetadata(started.ProjectFile),
                ParentProjectContextId = started.ParentProjectBuildEventContext?.ProjectContextId,
                EvaluatedProperties = includeProjectMetadata ? SelectedProperties(started.Properties) : null
            },
            ProjectFinishedEventArgs finished => item with
            {
                ProjectFile = ReadMetadata(finished.ProjectFile),
                Succeeded = finished.Succeeded
            },
            TargetStartedEventArgs started => item with
            {
                ProjectFile = ReadMetadata(started.ProjectFile),
                TargetName = ReadMetadata(started.TargetName)
            },
            TargetFinishedEventArgs finished => item with
            {
                ProjectFile = ReadMetadata(finished.ProjectFile),
                TargetName = ReadMetadata(finished.TargetName),
                Succeeded = finished.Succeeded
            },
            TargetSkippedEventArgs skipped => item with
            {
                TargetName = ReadMetadata(skipped.TargetName),
                TargetSkipReason = skipped.SkipReason.ToString()
            },
            TaskStartedEventArgs started => item with
            {
                ProjectFile = ReadMetadata(started.ProjectFile),
                TaskName = ReadMetadata(started.TaskName)
            },
            TaskFinishedEventArgs finished => item with
            {
                ProjectFile = ReadMetadata(finished.ProjectFile),
                TaskName = ReadMetadata(finished.TaskName),
                Succeeded = finished.Succeeded
            },
            TaskCommandLineEventArgs invocation when invocation.TaskName is "Csc" or "Vbc" or "Fsc" => item with
            {
                TaskName = invocation.TaskName,
                CompilerInvocationObserved = true
            },
            BuildErrorEventArgs error => item with
            {
                ProjectFile = ReadMetadata(error.ProjectFile),
                DiagnosticCode = ReadMetadata(error.Code),
                DiagnosticLine = error.LineNumber,
                DiagnosticColumn = error.ColumnNumber
            },
            BuildWarningEventArgs warning => item with
            {
                ProjectFile = ReadMetadata(warning.ProjectFile),
                DiagnosticCode = ReadMetadata(warning.Code),
                DiagnosticLine = warning.LineNumber,
                DiagnosticColumn = warning.ColumnNumber
            },
            _ => item
        };
    }

    private static string EventKind(BuildEventArgs args) => args switch
    {
        BuildStartedEventArgs => nameof(BuildStartedEventArgs),
        BuildFinishedEventArgs => nameof(BuildFinishedEventArgs),
        ProjectStartedEventArgs => nameof(ProjectStartedEventArgs),
        ProjectFinishedEventArgs => nameof(ProjectFinishedEventArgs),
        TargetStartedEventArgs => nameof(TargetStartedEventArgs),
        TargetFinishedEventArgs => nameof(TargetFinishedEventArgs),
        TargetSkippedEventArgs => nameof(TargetSkippedEventArgs),
        TaskStartedEventArgs => nameof(TaskStartedEventArgs),
        TaskFinishedEventArgs => nameof(TaskFinishedEventArgs),
        TaskCommandLineEventArgs => nameof(TaskCommandLineEventArgs),
        BuildWarningEventArgs => nameof(BuildWarningEventArgs),
        BuildErrorEventArgs => nameof(BuildErrorEventArgs),
        BuildMessageEventArgs => nameof(BuildMessageEventArgs),
        _ => nameof(BuildEventArgs)
    };

    private static ImmutableSortedDictionary<string, string>? SelectedProperties(IEnumerable? properties)
    {
        if (properties is null)
        {
            return null;
        }

        ImmutableSortedDictionary<string, string>.Builder selected =
            ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (object property in properties)
        {
            if (property is DictionaryEntry { Key: string name, Value: string value } &&
                name is "Configuration" or "Platform" or "TargetFramework" or "RuntimeIdentifier" &&
                value.Length is > 0 and <= 128 && value.All(character =>
                    char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or ' '))
            {
                selected[name] = value;
            }
        }

        return selected.Count > 0 ? selected.ToImmutable() : null;
    }

    private static string? Bound(string? value) => string.IsNullOrEmpty(value) ? null :
        value.Length <= MaximumText ? value : value[..MaximumText];
}