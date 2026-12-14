using CMakeWorkflow.Tooling.Provisioning;

namespace CMakeWorkflow.Tooling.Tools;

internal static class WindowsSdkLayout
{
    internal const string PackageVersion = "10.0.26100.1742";
    internal const string SdkVersion = "10.0.26100.0";

    internal static void VerifyPackage(ManagedToolRelease release, string root)
    {
        string payload = Path.Combine(root, "c");
        if (release.Id == "windows-sdk-headers")
        {
            string include = Path.Combine(payload, "Include", SdkVersion);
            Require(include, "shared/sdkddkver.h", "um/Windows.h", "ucrt/stdio.h");
            Require(Path.Combine(payload, "bin", SdkVersion, "x64"), "rc.exe", "mt.exe");
            return;
        }

        Require(payload, "um/x64/kernel32.Lib", "ucrt/x64/ucrt.lib");
    }

    internal static IEnumerable<ProvisioningContribution> Contributions(string id, string root)
    {
        string payload = Path.Combine(root, "c");
        if (id == "windows-sdk-headers")
        {
            string include = Path.Combine(payload, "Include", SdkVersion);
            yield return new(ProvisioningContributionKind.SdkRoot, "windows-sdk-headers", payload);
            yield return new(ProvisioningContributionKind.ExecutablePath, id,
                Path.Combine(payload, "bin", SdkVersion, "x64"));
            foreach (string part in new[] { "ucrt", "shared", "um", "winrt", "cppwinrt" })
            {
                yield return new(ProvisioningContributionKind.IncludePath, id + "-" + part,
                    Path.Combine(include, part));
            }
        }
        else
        {
            yield return new(ProvisioningContributionKind.SdkRoot, "windows-sdk", payload);
            yield return new(ProvisioningContributionKind.LibraryPath, id + "-um", Path.Combine(payload, "um", "x64"));
            yield return new(ProvisioningContributionKind.LibraryPath, id + "-ucrt",
                Path.Combine(payload, "ucrt", "x64"));
        }
    }

    private static void Require(string root, params string[] paths)
    {
        foreach (string path in paths)
        {
            if (!File.Exists(Path.Combine(root, path)))
            {
                throw new InvalidDataException($"Windows SDK payload lacks {path} below {root}.");
            }
        }
    }
}