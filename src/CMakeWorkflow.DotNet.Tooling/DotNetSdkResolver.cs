using System.Diagnostics;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.DotNet.Tooling;

/// <summary>Asks the admitted dotnet muxer to apply global.json SDK selection.</summary>
public static class DotNetSdkResolver
{
    public static async Task<DotNetSdkSelection> ResolveAsync(string dotNetExecutable, string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dotNetExecutable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        string executable = Path.GetFullPath(dotNetExecutable);
        string directory = Path.GetFullPath(workingDirectory);
        if (!File.Exists(executable) || !Directory.Exists(directory))
        {
            return new(false, null, "invalid-sdk-probe-path",
                "The managed dotnet executable or workspace directory is missing.");
        }

        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory
        };
        start.ArgumentList.Add("--info");
        start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(executable)!;
        try
        {
            ManagedToolStore.CheckDirectoryPath(Path.GetDirectoryName(executable)!);
            ManagedToolStore.RejectLink(new FileInfo(executable));
            ToolCommandResult result =
                await SystemToolingRuntime.RunAsync(start, TimeSpan.FromSeconds(15), cancellationToken);
            if (result.ExitCode != 0)
            {
                return new(false, null, "sdk-resolution-failed", result.Error.Trim());
            }

            string version = InfoField(result.Output, "Version:");
            string basePath = InfoField(result.Output, "Base Path:");
            if (IsSdkVersion(version) && Path.IsPathFullyQualified(basePath))
            {
                string admitted = Path.Combine(Path.GetDirectoryName(executable)!, "sdk", version);
                string selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));
                if (string.Equals(selected, admitted,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    ManagedToolStore.CheckDirectoryPath(selected);
                    return new(true, version, null, null);
                }
            }

            return new(false, null, "sdk-resolution-outside-managed-installation",
                "The admitted muxer found no compatible SDK in its verified installation. Check global.json version, rollForward, allowPrerelease, and paths.");
        }
        catch (TimeoutException)
        {
            return new(false, null, "sdk-resolution-timeout",
                "The managed SDK muxer did not finish SDK resolution within 15 seconds.");
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or IOException or UnauthorizedAccessException)
        {
            return new(false, null, "sdk-resolution-failed", error.Message);
        }
    }

    private static string InfoField(string output, string prefix) => output.Split('\n')
        .Select(line => line.Trim())
        .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..].Trim() ?? "";

    private static bool IsSdkVersion(string value)
    {
        int separator = value.IndexOf('-', StringComparison.Ordinal);
        string version = separator < 0 ? value : value[..separator];
        return value is { Length: > 0 and <= 128 } && Version.TryParse(version, out Version? parsed) &&
               parsed.Build >= 0 && parsed.Revision < 0 && (separator < 0 || value[(separator + 1)..].Split('.')
                   .All(part =>
                       part.Length > 0 &&
                       part.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')));
    }
}

public sealed record DotNetSdkSelection(bool Ready, string? Version, string? DiagnosticCode, string? DiagnosticMessage);