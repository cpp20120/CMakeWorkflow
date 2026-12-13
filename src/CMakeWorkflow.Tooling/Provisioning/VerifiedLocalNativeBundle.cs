using System.Collections.Immutable;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

/// <summary>A locally supplied bundle with identities and a reference to the caller's license review.</summary>
public sealed record VerifiedLocalNativeBundle(
    string ArchivePath,
    string Version,
    string ArchiveSha256,
    string TreeSha256,
    string LicenseReviewReference)
{
    internal (IProvisioningProvider Provider, ProvisioningCandidate Candidate) Register(
        string component, string providerId, ProvisioningHost host, ProvisioningTarget target,
        ImmutableArray<ProvisioningRequirement> dependencies)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(LicenseReviewReference);
        if (!Path.IsPathFullyQualified(ArchivePath) || !System.Version.TryParse(Version, out _))
        {
            throw new ArgumentException(
                "A local toolchain bundle requires an absolute archive path and a numerical version.");
        }

        ManagedEnvironmentLocks.RequireDigest(ArchiveSha256);
        ManagedEnvironmentLocks.RequireDigest(TreeSha256);
        ArtifactSource source = new(ArtifactSourceKind.Local, new Uri(ArchivePath, UriKind.Absolute));
        string platform = ManagedComponentCatalog.Rid(ManagedComponentCatalog.Host(host.Platform, host.Architecture));
        ManagedToolRelease release = new(component, Version, platform, source.Location.AbsoluteUri, ArchiveSha256,
            TreeSha256, null);
        ManagedArchiveProvider provider = new(new SystemToolingRuntime(), new VerifiedCMakeInstaller(),
            ManagedToolStore.GetRoot(), [release], new(providerId));
        ProvisioningCandidate candidate = provider.Candidate(release);
        return (provider, candidate with
        {
            Host = host,
            Target = target,
            Dependencies = dependencies,
            Inputs = candidate.Inputs.Add(new("license-review", LicenseReviewReference))
        });
    }
}