using CMakeWorkflow.Contracts.DotNet;

namespace CMakeWorkflow.Host.Execution;

internal static class DotNetRestoreContract
{
    internal static void Validate(DotNetExecutionSpec spec)
    {
        if (spec.Offline && spec.GlobalProperties?.Keys.Any(ControlsPackageAcquisition) == true)
        {
            throw new InvalidDataException("Offline restore cannot override NuGet package acquisition properties.");
        }

        if (spec.RestoreCredentials.IsDefaultOrEmpty)
        {
            return;
        }

        if (spec.RestoreCredentials.Length > 16 || spec.Kind != DotNetOperationKind.Restore ||
            spec.NuGetConfig is null ||
            spec.Offline || spec.Binlog is not null || spec.Profile != DotNetDiagnosticProfile.None ||
            spec.Cache || !spec.Artifacts.IsDefaultOrEmpty || !spec.PackageSources.IsDefaultOrEmpty ||
            spec.Project.EndsWith("dotnet-tools.json", StringComparison.OrdinalIgnoreCase) ||
            spec.GlobalProperties?.Keys.Any(ControlsPackageAcquisition) == true)
        {
            throw new InvalidDataException(
                "NuGet credential references require an online project or solution restore with an explicit NuGet config, without source overrides, diagnostics, caching, or artifact publication.");
        }

        if (!spec.Inputs.Any(input => string.Equals(input.Path, spec.NuGetConfig, StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                "Authenticated restore requires a fingerprint for the selected NuGet config file.");
        }

        HashSet<string> sources = new(StringComparer.OrdinalIgnoreCase);
        foreach (DotNetNuGetCredentialReference reference in spec.RestoreCredentials)
        {
            if (reference is null || !ValidKey(reference.SourceName) || !ValidKey(reference.BindingKey) ||
                !sources.Add(reference.SourceName))
            {
                throw new InvalidDataException(
                    "NuGet credential references require unique source names and valid host binding identifiers.");
            }
        }
    }

    private static bool ValidKey(string? value) => value is { Length: > 0 and <= 64 } && char.IsAsciiLetter(value[0]) &&
                                                   value.All(character =>
                                                       char.IsAsciiLetterOrDigit(character) ||
                                                       character is '_' or '-' or '.');

    private static bool ControlsPackageAcquisition(string name) =>
        name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("NuGet", StringComparison.OrdinalIgnoreCase);
}