using System.Globalization;
using System.Text;
using System.Xml.Linq;
using CMakeWorkflow.Host.Transport;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host;

internal enum HostServicePlatform
{
    Systemd,
    Launchd,
    Windows
}

// Registration is separate from the installed executable bundle and durable workspace data.
internal sealed record HostServiceDefinition(string Executable, string Endpoint, HostResourceOptions? Resources)
{
    internal const string UnitName = "cmakeworkflow.service";
    internal const string AgentLabel = "org.cmakeworkflow.host";
    internal const string WindowsName = "CMakeWorkflow";
    internal const string WindowsEndpoint = @"\\.\pipe\cmakeworkflow-daemon";
    internal const string Ownership = "Managed by CMakeWorkflow host service deployment v1";

    internal string[] Arguments(string endpoint)
    {
        List<string> args = ["host", "serve", "--endpoint", endpoint];
        if (Resources is { } resources)
        {
            args.AddRange(["--cpu-budget", resources.CpuBudget.ToString(CultureInfo.InvariantCulture),
                "--build-parallelism", resources.BuildParallelism.ToString(CultureInfo.InvariantCulture),
                "--queue-permits", resources.QueuePermits.ToString(CultureInfo.InvariantCulture)]);
        }

        return [.. args];
    }

    internal string RenderSystemd()
    {
        // %t is the user manager's runtime directory, not an expansion of an arbitrary input.
        string command = string.Join(' ', new[] { QuoteSystemd(Executable) }.Concat(
            Arguments("%t/cmw/rpc.sock").Select((value, index) => index == 3
                ? "\"%t/cmw/rpc.sock\""
                : QuoteSystemd(value))));
        return $"""
                # {Ownership}
                [Unit]
                Description=CMakeWorkflow persistent build Host

                [Service]
                Type=simple
                RuntimeDirectory=cmw
                RuntimeDirectoryMode=0700
                ExecStart={command}
                KillMode=mixed
                TimeoutStopSec=infinity
                Restart=no

                [Install]
                WantedBy=default.target
                """ + "\n";
    }

    internal string RenderLaunchd()
    {
        XDocument plist = new(new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN",
                "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XComment(Ownership),
            new XElement("plist", new XAttribute("version", "1.0"),
                new XElement("dict", new XElement("key", "Label"), new XElement("string", AgentLabel),
                    new XElement("key", "ProgramArguments"),
                    new XElement("array", new[] { Executable }.Concat(Arguments(Endpoint)).Select(a => new XElement("string", a))),
                    new XElement("key", "RunAtLoad"), new XElement("true"),
                    new XElement("key", "KeepAlive"), new XElement("false"))));
        return plist.Declaration + "\n" + plist + "\n";
    }

    internal string RenderWindowsCommand() => string.Join(' ', new[] { Executable }.Concat(Arguments(Endpoint))
        .Select(QuoteWindows));

    // systemd performs specifier and environment expansion even inside double quotes.
    private static string QuoteSystemd(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal)
        .Replace("$", "$$", StringComparison.Ordinal) + "\"";

    internal static string QuoteWindows(string value)
    {
        // CommandLineToArgvW-compatible quoting, including trailing backslashes before the closing quote.
        StringBuilder quoted = new("\"");
        int slashes = 0;
        foreach (char character in value)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }

            _ = quoted.Append('\\', character == '"' ? (slashes * 2) + 1 : slashes).Append(character);
            slashes = 0;
        }

        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    internal static string VerifyExecutable(string input)
    {
        if (!Path.IsPathFullyQualified(input) || input.Any(char.IsControl) || input.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException("Supply the absolute path to the installed CMakeWorkflow executable.");
        }

        string executable = Path.GetFullPath(input);
        return !File.Exists(executable) || string.Equals(Path.GetExtension(executable), ".dll", StringComparison.OrdinalIgnoreCase) ||
               (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(executable) & UnixFileMode.UserExecute) == 0)
            ? throw new ArgumentException("Supply an existing, executable published apphost or NativeAOT binary, not a DLL.")
            : executable;
    }
}

internal sealed record HostServiceLayout(HostServicePlatform Platform, string Endpoint, string? ConfigurationPath)
{
    internal static HostServiceLayout Current()
    {
        if (OperatingSystem.IsWindows())
        {
            return new(HostServicePlatform.Windows, HostServiceDefinition.WindowsEndpoint, null);
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(home))
        {
            throw new InvalidOperationException("A service deployment requires an absolute user profile path.");
        }

        if (OperatingSystem.IsMacOS())
        {
            return new(HostServicePlatform.Launchd, Path.Combine(home, ".cmw", "rpc.sock"),
                Path.Combine(home, "Library", "LaunchAgents", HostServiceDefinition.AgentLabel + ".plist"));
        }

        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Service deployment supports Linux, macOS and Windows only.");
        }

        string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "";
        string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config");
        return !Path.IsPathFullyQualified(runtime) || !Path.IsPathFullyQualified(config)
            ? throw new InvalidOperationException("Use a systemd user session with absolute XDG_RUNTIME_DIR and XDG_CONFIG_HOME.")
            : new(HostServicePlatform.Systemd, Path.Combine(runtime, "cmw", "rpc.sock"),
                Path.Combine(config, "systemd", "user", HostServiceDefinition.UnitName));
    }

    internal void ValidateEndpoint()
    {
        if (Platform == HostServicePlatform.Windows)
        {
            _ = LocalTransport.PipeName(Endpoint);
        }
        else if (!Path.IsPathFullyQualified(Endpoint) || Encoding.UTF8.GetByteCount(Endpoint) > 100 ||
                 Endpoint.Any(char.IsControl))
        {
            throw new ArgumentException("The private Unix socket path must be absolute and at most 100 UTF-8 bytes.");
        }
    }
}
