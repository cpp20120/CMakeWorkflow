using System.Diagnostics;
using System.Globalization;
using System.Text;
using CMakeWorkflow.Host.Transport;

namespace CMakeWorkflow.Host;

internal sealed class UnixHostServiceManager(HostServiceLayout layout,
    Func<string[], CancellationToken, Task<HostServiceProcessResult>>? testRunner = null)
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string filename = layout.ConfigurationPath ?? throw new ArgumentException("Service configuration path is required.");
    private bool IsSystemd => layout.Platform == HostServicePlatform.Systemd;

    internal async Task ExecuteAsync(string action, HostServiceDefinition? definition, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows() && testRunner is null)
        {
            throw new PlatformNotSupportedException("Unix service management is not available on Windows.");
        }

        if (testRunner is null && IsSystemd)
        {
            HostServiceProcessResult id = await HostServiceProcess.RunAsync("/usr/bin/id", ["-u"], null, false, ct);
            HostServiceProcess.RequireSuccess(id, "id");
            if (id.Output.Trim() == "0")
            {
                throw new InvalidOperationException("Use a dedicated non-root systemd user session.");
            }
        }

        string service = IsSystemd ? HostServiceDefinition.UnitName : await LaunchTargetAsync(ct);
        if (action == "install")
        {
            if (File.Exists(filename) || new FileInfo(filename).LinkTarget is not null)
            {
                throw new InvalidOperationException("Service definition already exists; use upgrade for a managed registration.");
            }

            await RequireUnregisteredAsync(service, ct);
            PrepareDirectory();
            EnsurePrivateEndpoint();
            await WriteDefinitionAsync(definition!, replace: false, ct);
            await EnableAsync(service, ct);
            return;
        }

        await RequireOwnedAsync(ct);
        await RequireMatchingRegistrationAsync(service, ct);
        switch (action)
        {
            case "status":
                await ShowAsync(service, ct);
                break;
            case "start":
                EnsurePrivateEndpoint();
                await StartAsync(service, ct);
                break;
            case "stop":
                await StopAsync(service, ct);
                break;
            case "restart":
                await StopAsync(service, ct);
                EnsurePrivateEndpoint();
                await StartAsync(service, ct);
                break;
            case "upgrade":
                await StopAsync(service, ct);
                EnsurePrivateEndpoint();
                // Retain the previous definition, but do not delete any executable bundle, workspace or ledger.
                string backup = filename + ".previous-" + Guid.NewGuid().ToString("N");
                File.Copy(filename, backup, overwrite: false);
                Console.WriteLine("Previous service definition: " + backup);
                await WriteDefinitionAsync(definition!, replace: true, ct);
                await EnableAsync(service, ct);
                break;
            case "uninstall":
                await StopAsync(service, ct);
                if (IsSystemd)
                {
                    await CheckedAsync(["disable", service], ct);
                }

                await RequireOwnedAsync(ct);
                File.Delete(filename);
                if (IsSystemd)
                {
                    await CheckedAsync(["daemon-reload"], ct);
                }
                break;
            default:
                throw new ArgumentException("Unknown service action.");
        }
    }

    private void PrepareDirectory()
    {
        string directory = Path.GetDirectoryName(filename)!;
        if (new DirectoryInfo(directory).LinkTarget is not null)
        {
            throw new InvalidOperationException("Refusing a symbolic-link service configuration directory.");
        }

        _ = Directory.CreateDirectory(directory);
    }

    private void EnsurePrivateEndpoint()
    {
        if (IsSystemd)
        {
            // RuntimeDirectory is owned and created/removed by systemd, not by the CLI.
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("LaunchAgent directory requires a Unix platform.");
        }

        string directory = Path.GetDirectoryName(layout.Endpoint)!;
        if (!Directory.Exists(directory))
        {
            _ = Directory.CreateDirectory(directory, PrivateDirectory);
        }

        LocalTransport.ValidateUnixEndpoint(layout.Endpoint);
        // Never unlink a stale or occupied socket to force a restart. The operator must inspect ownership first.
        if (Path.Exists(layout.Endpoint))
        {
            throw new InvalidOperationException("Endpoint already exists; inspect ownership and recover uncertain operations before starting.");
        }
    }

    private async Task RequireOwnedAsync(CancellationToken ct)
    {
        if (new FileInfo(filename).LinkTarget is not null || new DirectoryInfo(Path.GetDirectoryName(filename)!).LinkTarget is not null ||
            !File.Exists(filename))
        {
            throw new InvalidOperationException("No regular managed service definition; refusing to modify another registration.");
        }

        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(filename) &
                (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            throw new InvalidOperationException("Refusing a service definition writable by other identities.");
        }

        if (new FileInfo(filename).Length > 64 * 1024)
        {
            throw new InvalidOperationException("Service definition is too large to be a managed registration.");
        }

        string existing = await File.ReadAllTextAsync(filename, ct);
        bool owned = IsSystemd ? (existing.StartsWith("# " + HostServiceDefinition.Ownership + "\n", StringComparison.Ordinal) ||
            existing.StartsWith("# " + HostServiceDefinition.Ownership + "\r\n", StringComparison.Ordinal))
            : existing.Contains("<!--" + HostServiceDefinition.Ownership + "-->", StringComparison.Ordinal);
        if (!owned)
        {
            throw new InvalidOperationException("The service definition was not created by CMakeWorkflow; refusing to modify it.");
        }
    }

    private async Task WriteDefinitionAsync(HostServiceDefinition definition, bool replace, CancellationToken ct)
    {
        string contents = IsSystemd ? definition.RenderSystemd() : definition.RenderLaunchd();
        string temporary = filename + ".new-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(contents), ct);
                await stream.FlushAsync(ct);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            if (replace)
            {
                await RequireOwnedAsync(ct);
            }

            File.Move(temporary, filename, overwrite: replace);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private async Task RequireUnregisteredAsync(string service, CancellationToken ct)
    {
        HostServiceProcessResult found = IsSystemd
            ? await RunAsync(["show", "--property=LoadState", "--value", service], ct)
            : await RunAsync(["print", service], ct);
        if (IsSystemd)
        {
            if (found.Output.Trim() != "not-found")
            {
                throw new InvalidOperationException("Service name is already registered or manager availability could not be established. " + found.Error);
            }
        }
        else if (found.ExitCode == 0)
        {
            throw new InvalidOperationException("LaunchAgent label is already loaded; refusing another registration.");
        }
        else if (!MissingLaunchAgent(found))
        {
            HostServiceProcess.RequireSuccess(found, "print");
        }
    }

    private async Task RequireMatchingRegistrationAsync(string service, CancellationToken ct)
    {
        HostServiceProcessResult result = IsSystemd
            ? await RunAsync(["show", "--property=FragmentPath", "--value", service], ct)
            : await RunAsync(["print", service], ct);
        if (IsSystemd)
        {
            HostServiceProcess.RequireSuccess(result, "show fragment");
            if (result.Output.Trim() != filename)
            {
                throw new InvalidOperationException("The active systemd definition does not match the managed file.");
            }
        }
        else if (result.ExitCode == 0)
        {
            if (!result.Output.Split('\n').Any(line => line.Trim() == "path = " + filename))
            {
                throw new InvalidOperationException("The loaded LaunchAgent does not match the managed file.");
            }
        }
        else if (!MissingLaunchAgent(result))
        {
            HostServiceProcess.RequireSuccess(result, "print");
        }
    }

    private async Task EnableAsync(string service, CancellationToken ct)
    {
        if (IsSystemd)
        {
            await CheckedAsync(["daemon-reload"], ct);
            await CheckedAsync(["enable", "--now", service], ct);
        }
        else
        {
            await CheckedAsync(["bootstrap", LaunchDomain(service), filename], ct);
        }
    }

    private async Task StartAsync(string service, CancellationToken ct)
    {
        if (IsSystemd)
        {
            await CheckedAsync(["start", service], ct);
        }
        else
        {
            HostServiceProcessResult loaded = await RunAsync(["print", service], ct);
            if (loaded.ExitCode == 0)
            {
                await CheckedAsync(["kickstart", service], ct);
            }
            else if (MissingLaunchAgent(loaded))
            {
                await CheckedAsync(["bootstrap", LaunchDomain(service), filename], ct);
            }
            else
            {
                HostServiceProcess.RequireSuccess(loaded, "print");
            }
        }
    }

    private async Task StopAsync(string service, CancellationToken ct)
    {
        if (IsSystemd)
        {
            await CheckedAsync(["stop", service], ct);
        }
        else
        {
            HostServiceProcessResult loaded = await RunAsync(["print", service], ct);
            if (loaded.ExitCode == 0)
            {
                using Process? old = ObserveLaunchAgentProcess(loaded.Output);
                await CheckedAsync(["bootout", service], ct);
                if (old is not null)
                {
                    await old.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromMinutes(3), ct);
                }
            }
            else if (!MissingLaunchAgent(loaded))
            {
                HostServiceProcess.RequireSuccess(loaded, "print");
            }
        }
    }

    private static Process? ObserveLaunchAgentProcess(string output)
    {
        string? value = output.Split('\n').Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("pid = ", StringComparison.Ordinal));
        if (value is null)
        {
            return null;
        }

        if (!int.TryParse(value["pid = ".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
        {
            throw new InvalidDataException("Invalid launchd process identity; inspect the manager before stopping.");
        }

        try
        {
            return Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null; // Already exited before the manager stop request.
        }
    }

    private async Task ShowAsync(string service, CancellationToken ct)
    {
        HostServiceProcessResult result = IsSystemd
            ? await RunAsync(["show", "--property=LoadState,ActiveState,SubState,MainPID,UnitFileState", service], ct)
            : await RunAsync(["print", service], ct);
        if (!IsSystemd && MissingLaunchAgent(result))
        {
            Console.WriteLine("LaunchAgent is not loaded.");
            return;
        }

        HostServiceProcess.RequireSuccess(result, "status");
        Console.WriteLine(result.Output);
    }

    private async Task<string> LaunchTargetAsync(CancellationToken ct)
    {
        HostServiceProcessResult id = await HostServiceProcess.RunAsync("/usr/bin/id", ["-u"], null, false, ct);
        HostServiceProcess.RequireSuccess(id, "id");
        string uid = id.Output.Trim();
        if (uid.Length == 0 || !uid.All(char.IsAsciiDigit) || uid == "0")
        {
            throw new InvalidOperationException("LaunchAgent must be managed from a non-root GUI user session.");
        }

        string domain = "gui/" + uid;
        await CheckedAsync(["print", domain], ct);
        return domain + "/" + HostServiceDefinition.AgentLabel;
    }

    private static string LaunchDomain(string service) => service[..service.LastIndexOf('/')];

    private static bool MissingLaunchAgent(HostServiceProcessResult result) => result.ExitCode != 0 &&
        result.Error.Contains("Could not find service", StringComparison.OrdinalIgnoreCase);

    private Task<HostServiceProcessResult> RunAsync(string[] args, CancellationToken ct) => testRunner is not null
        ? testRunner(args, ct)
        : IsSystemd
        ? HostServiceProcess.RunAsync(File.Exists("/usr/bin/systemctl") ? "/usr/bin/systemctl" : "/bin/systemctl",
            ["--user", .. args], null, false, ct)
        : HostServiceProcess.RunAsync("/bin/launchctl", args, null, false, ct);

    private async Task CheckedAsync(string[] args, CancellationToken ct)
    {
        HostServiceProcessResult result = await RunAsync(args, ct);
        HostServiceProcess.RequireSuccess(result, args[0]);
    }
}
