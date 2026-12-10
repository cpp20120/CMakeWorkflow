using Microsoft.Extensions.Logging;

namespace CMakeWorkflow.Host.Transport;

// Composition-only logging policy. All console diagnostics go to stderr, including Trace.
internal static class HostLogging
{
    internal static ILoggerFactory CreateFactory() => LoggerFactory.Create(builder => Configure(builder,
        Environment.GetEnvironmentVariable("CMAKEWORKFLOW_HOST_LOG_LEVEL"),
        Environment.GetEnvironmentVariable("CMAKEWORKFLOW_HOST_LOG_FORMAT")));

    internal static void Configure(ILoggingBuilder builder, string? configuredLevel, string? configuredFormat)
    {
        LogLevel level = LogLevel.Information;
        if (configuredLevel is not null &&
            (!Enum.TryParse(configuredLevel, ignoreCase: true, out level) || !Enum.IsDefined(level)))
        {
            throw new ArgumentException("Invalid CMAKEWORKFLOW_HOST_LOG_LEVEL.");
        }

        string format = configuredFormat ?? "simple";
        if (!string.Equals(format, "simple", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Invalid CMAKEWORKFLOW_HOST_LOG_FORMAT; expected simple or json.");
        }

        _ = builder.SetMinimumLevel(level);
        _ = builder.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        _ = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
            ? builder.AddJsonConsole(options =>
            {
                options.IncludeScopes = true;
                options.TimestampFormat = "O";
                options.UseUtcTimestamp = true;
            })
            : builder.AddSimpleConsole(options =>
            {
                options.IncludeScopes = true;
                options.SingleLine = true;
                options.TimestampFormat = "O ";
                options.UseUtcTimestamp = true;
            });
    }
}
