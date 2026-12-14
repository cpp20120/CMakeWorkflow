using System.Diagnostics;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Host.Execution;

internal static class VsCodeProcessAdapter
{
    private const string Xvfb = "/usr/bin/xvfb-run";

    private static readonly string[] DesktopEnvironment =
        ["DISPLAY", "WAYLAND_DISPLAY", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS", "XAUTHORITY"];

    internal static async Task<ProcessStartInfo> PrepareAsync(ProcessWorkflowNode step, VsCodeExecutionSpec spec,
        string project, string session, WorkspaceReadPaths paths, CancellationToken cancellationToken)
    {
        bool cli = step.Node!.Kind == NodeOperationKind.VsCodeCli;
        bool headless = !cli && spec.Display == VsCodeDisplayPolicy.HeadlessXvfb;
        if (headless && (!OperatingSystem.IsLinux() || !File.Exists(Xvfb)))
        {
            throw new PlatformNotSupportedException(
                "This VS Code operation requires an available Host xvfb-run display provider.");
        }

        if (!cli && !headless && OperatingSystem.IsLinux() &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            throw new PlatformNotSupportedException(
                "This VS Code operation requires an available Host graphical session.");
        }

        VsCodeToolchainStatus distribution =
            await new VsCodeToolchainService().VerifyAsync(spec.DistributionLock, cancellationToken);
        string profile = paths.Require(Path.Combine(session, "user-data"));
        string extensions = paths.Require(Path.Combine(session, "extensions"));
        _ = Directory.CreateDirectory(profile);
        _ = Directory.CreateDirectory(extensions);
        ProcessStartInfo launch = new(headless ? Xvfb : distribution.Executable!)
        {
            WorkingDirectory = project,
            UseShellExecute = false
        };
        launch.Environment.Clear();
        launch.Environment["HOME"] = session;
        launch.Environment["PATH"] = "/usr/bin:/bin";
        if (!headless)
        {
            foreach (string key in DesktopEnvironment)
            {
                if (Environment.GetEnvironmentVariable(key) is { } value)
                {
                    launch.Environment[key] = value;
                }
            }
        }
        else
        {
            launch.ArgumentList.Add("-a");
            launch.ArgumentList.Add(distribution.Executable!);
        }

        if (cli)
        {
            launch.Environment["ELECTRON_RUN_AS_NODE"] = "1";
            string cliScript = Path.Combine(Path.GetDirectoryName(distribution.Executable!)!, "resources", "app", "out",
                "cli.js");
            if (!File.Exists(cliScript))
            {
                throw new InvalidDataException("Verified VS Code distribution lacks its CLI entry point.");
            }

            launch.ArgumentList.Add(cliScript);
        }

        launch.ArgumentList.Add("--user-data-dir=" + profile);
        launch.ArgumentList.Add("--extensions-dir=" + extensions);
        launch.ArgumentList.Add("--disable-telemetry");
        launch.ArgumentList.Add("--disable-updates");
        if (cli)
        {
            switch (step.Arguments)
            {
                case ["--list-extensions"]:
                    launch.ArgumentList.Add("--list-extensions");
                    break;
                case ["--install-extension", string file]
                    when file.EndsWith(".vsix", StringComparison.OrdinalIgnoreCase):
                    launch.ArgumentList.Add("--install-extension");
                    string source = paths.Require(Path.Combine(paths.WorkspaceDirectory, file));
                    string relative = Path.GetRelativePath(paths.WorkspaceDirectory, source)
                        .Replace(Path.DirectorySeparatorChar, '/');
                    if (!step.Node.Inputs.Any(input => input.Path == relative))
                    {
                        throw new InvalidDataException(
                            "VS Code extension installation requires a pinned local VSIX input.");
                    }

                    launch.ArgumentList.Add(source);
                    break;
                default:
                    throw new InvalidDataException(
                        "Isolated VS Code CLI supports listing extensions and installing a pinned VSIX.");
            }
        }
        else
        {
            if (step.Arguments is { Count: > 0 })
            {
                throw new InvalidDataException("Extension tests use the typed launch and isolation options.");
            }

            launch.ArgumentList.Add("--skip-welcome");
            launch.ArgumentList.Add("--skip-release-notes");
            launch.ArgumentList.Add("--extensionDevelopmentPath=" + project);
            launch.ArgumentList.Add("--extensionTestsPath=" +
                                    paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.TestEntry!)));
            launch.ArgumentList.Add(paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.TestWorkspace)));
        }

        return launch;
    }
}