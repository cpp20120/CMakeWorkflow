using System.Diagnostics;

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
            return new(false, null, "invalid-sdk-probe-path", "The managed dotnet executable or workspace directory is missing.");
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
        using Process process = new() { StartInfo = start };
        try
        {
            _ = process.Start();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(timeout.Token);
            string output = await stdout;
            string error = await stderr;
            if (process.ExitCode != 0)
            {
                return new(false, null, "sdk-resolution-failed", error.Trim());
            }

            string? version = output.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("Version:", StringComparison.Ordinal));
            string? baseLine = output.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("Base Path:", StringComparison.Ordinal));
            string resolvedVersion = version is null ? string.Empty : version["Version:".Length..].Trim();
            string resolvedBase = baseLine is null ? string.Empty : baseLine["Base Path:".Length..].Trim();
            string admittedSdkDirectory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "sdk"));
            string actualBase = string.IsNullOrEmpty(resolvedBase) ? string.Empty : Path.GetFullPath(resolvedBase);
            bool insideAdmittedSdk = actualBase.StartsWith(Path.TrimEndingDirectorySeparator(admittedSdkDirectory) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            return Version.TryParse(resolvedVersion, out _) && insideAdmittedSdk
                ? new(true, resolvedVersion, null, null)
                : new(false, null, "sdk-resolution-outside-managed-installation",
                    "The SDK muxer selected a version outside the admitted managed SDK installation or returned invalid resolution data.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new(false, null, "sdk-resolution-timeout", "The managed SDK muxer did not finish SDK resolution within 15 seconds.");
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return new(false, null, "sdk-resolution-failed", error.Message);
        }
    }
}

public sealed record DotNetSdkSelection(bool Ready, string? Version, string? DiagnosticCode, string? DiagnosticMessage);
