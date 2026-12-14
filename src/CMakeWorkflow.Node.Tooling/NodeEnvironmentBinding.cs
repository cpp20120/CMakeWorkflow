using System.Collections.Immutable;
using System.Diagnostics;
using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.Node.Tooling;

/// <summary>Exact managed executable and JavaScript launcher with a minimal process environment.</summary>
public sealed class NodeEnvironmentBinding
{
    internal NodeEnvironmentBinding(string runtime, string manager, ProvisioningBinding binding)
    {
        RuntimeExecutable = runtime;
        PackageManagerEntryPoint = manager;
        Binding = binding;
    }

    public string RuntimeExecutable { get; }
    public string PackageManagerEntryPoint { get; }
    public ProvisioningBinding Binding { get; }

    /// <summary>Builds a direct Node invocation. The manager runs through the pinned runtime on every platform.</summary>
    public ProcessStartInfo CreateStartInfo(bool packageManager, string workingDirectory, IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ProcessStartInfo start = new(RuntimeExecutable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetFullPath(workingDirectory)
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
        {
            start.Environment["SystemRoot"] = systemRoot;
        }

        // Package scripts and executable shebangs need the host's standard Unix
        // utilities. Never inherit the user's PATH; managed executables come first.
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            start.Environment["PATH"] = "/usr/bin:/bin";
        }

        Binding.ApplyTo(start);
        if (packageManager)
        {
            start.ArgumentList.Add(PackageManagerEntryPoint);
        }

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    internal static ImmutableArray<ProvisioningContribution> Contributions(string runtime) =>
    [
        new(ProvisioningContributionKind.ExecutablePath, "node", Path.GetDirectoryName(runtime)!),
        new(ProvisioningContributionKind.Variable, "LC_ALL", "C"),
        new(ProvisioningContributionKind.Variable, "YARN_IGNORE_PATH", "1"),
        new(ProvisioningContributionKind.Variable, "YARN_ENABLE_TELEMETRY", "0")
    ];
}