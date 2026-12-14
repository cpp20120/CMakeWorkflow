using System.Collections.Immutable;
using System.Diagnostics;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

public enum ProvisioningContributionKind
{
    ExecutablePath,
    Variable,
    SdkRoot,
    Compiler,
    Linker,
    RuntimePath,
    IncludePath,
    LibraryPath,
    PlatformMetadata,
    VerificationFile
}

public sealed record ProvisioningContribution(ProvisioningContributionKind Kind, string Name, string Value);

/// <summary>Verified contributions and their source instances, for a child process on the provisioned host.</summary>
public sealed class ProvisioningBinding
{
    private readonly ToolPlatform platform;

    private ProvisioningBinding(ToolPlatform platform, ImmutableArray<ProvisioningContribution> contributions,
        ImmutableArray<ProvisioningInstance> instances)
    {
        this.platform = platform;
        Contributions = contributions;
        Instances = instances;
    }

    public ImmutableArray<ProvisioningContribution> Contributions { get; }
    public ImmutableArray<ProvisioningInstance> Instances { get; }

    public void ApplyTo(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        foreach (ProvisioningContribution variable in Contributions.Where(x =>
                     x.Kind == ProvisioningContributionKind.Variable))
        {
            startInfo.Environment[variable.Name] = variable.Value;
        }

        if (platform == ToolPlatform.Windows)
        {
            ApplySearchPaths(startInfo, ProvisioningContributionKind.IncludePath, "INCLUDE");
            ApplySearchPaths(startInfo, ProvisioningContributionKind.LibraryPath, "LIB");
        }

        string[] paths =
            [.. Contributions.Where(x => x.Kind == ProvisioningContributionKind.ExecutablePath).Select(x => x.Value)];
        if (paths.Length > 0)
        {
            _ = startInfo.Environment.TryGetValue("PATH", out string? inherited);
            if (!string.IsNullOrEmpty(inherited))
            {
                paths = [.. paths, inherited];
            }

            startInfo.Environment["PATH"] = string.Join(platform == ToolPlatform.Windows ? ';' : ':', paths);
        }
    }

    private void ApplySearchPaths(ProcessStartInfo startInfo, ProvisioningContributionKind kind, string variable)
    {
        string[] paths =
        [
            .. Contributions.Where(item => item.Kind == kind)
                .OrderBy(item => item.Name == "msvc" ? 0 : 1).Select(item => item.Value)
        ];
        if (paths.Length > 0)
        {
            startInfo.Environment[variable] = string.Join(';', paths);
        }
    }

    internal static ProvisioningBinding Compose(ToolPlatform platform,
        IEnumerable<ProvisioningContribution> contributions, ImmutableArray<ProvisioningInstance> instances)
    {
        StringComparer nameComparer =
            platform == ToolPlatform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        List<ProvisioningContribution> values = [];
        foreach (ProvisioningContribution contribution in contributions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(contribution.Name);
            if (contribution.Kind == ProvisioningContributionKind.Variable &&
                (contribution.Name.Contains('=', StringComparison.Ordinal) ||
                 nameComparer.Equals(contribution.Name, "PATH")))
            {
                throw new InvalidDataException(
                    $"Invalid environment variable contribution '{contribution.Name}'. Use executable paths to extend PATH.");
            }

            ProvisioningContribution? existing = values.Find(value => value.Kind == contribution.Kind &&
                                                                      nameComparer.Equals(value.Name,
                                                                          contribution.Name));
            if (existing is null)
            {
                values.Add(contribution);
            }
            else if (!string.Equals(existing.Value, contribution.Value, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Conflicting {contribution.Kind} contributions for '{contribution.Name}'.");
            }
        }

        return new(platform, [.. values], instances);
    }
}