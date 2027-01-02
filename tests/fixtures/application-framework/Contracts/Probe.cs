using System.Collections.Concurrent;

namespace ApplicationFramework.TestContracts;

public interface IPluginProbe
{
    string PrivateVersion { get; }
}

public static class ProbeEvents
{
    private static readonly ConcurrentQueue<string> Events = new();

    public static string? FailStarting { get; set; }
    public static string? FailStopping { get; set; }
    public static string? FailServiceDisposing { get; set; }
    public static string? FailModuleDisposing { get; set; }
    public static string? FailScopeDisposing { get; set; }

    public static void Record(string value) => Events.Enqueue(value);
    public static string[] Snapshot() => [.. Events];
    public static void Clear() => Events.Clear();
}

public interface IMefProbe
{
    Task<int> ReadAsync(CancellationToken cancellationToken);
}

public interface IMefValue
{
    int Value { get; }
}
