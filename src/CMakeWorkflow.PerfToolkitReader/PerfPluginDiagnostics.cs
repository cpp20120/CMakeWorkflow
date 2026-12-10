using System.Globalization;
using Microsoft.Performance.SDK.Runtime;

namespace CMakeWorkflow.PerfToolkitReader;

internal sealed class PerfPluginDiagnostics() : Logger(typeof(PerfPluginDiagnostics))
{
    private string? failure;

    public string? Failure => Volatile.Read(ref failure);

    protected override void Write(Type type, Level level, Exception? e, string fmt, params object[] args)
    {
        if (level < Level.Error || Failure is not null)
        {
            return;
        }

        string message = string.Format(CultureInfo.InvariantCulture, fmt, args);
        _ = Interlocked.CompareExchange(ref failure, message[..Math.Min(message.Length, 1024)], null);
    }
}
