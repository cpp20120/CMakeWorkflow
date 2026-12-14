using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace CMakeWorkflow.Host.Tests.Transport;

internal sealed class RecordingHostLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<Entry> entries = new();

    internal bool Contains(int eventId, string operationId) => entries.Any(entry => entry.EventId == eventId &&
        entry.Properties.Any(item => item.Key == "OperationId" && item.Value is string value && value == operationId));

    internal bool Contains(int eventId) => entries.Any(entry => entry.EventId == eventId);

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(entries);

    public void Dispose()
    {
    }

    private sealed record Entry(int EventId, IReadOnlyList<KeyValuePair<string, object?>> Properties);

    private sealed class RecordingLogger(ConcurrentQueue<Entry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                entries.Enqueue(new(eventId.Id, state is IEnumerable<KeyValuePair<string, object?>> properties
                    ? properties.ToArray()
                    : []));
            }
        }
    }
}