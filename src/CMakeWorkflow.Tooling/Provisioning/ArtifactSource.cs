namespace CMakeWorkflow.Tooling.Provisioning;

public enum ArtifactSourceKind
{
    Https,
    GitHubRelease,
    NuGet,
    Local,
    TrustedMirror
}

/// <summary>Acquisition location. A release must independently pin its content and expanded payload.</summary>
public sealed record ArtifactSource
{
    public ArtifactSource(ArtifactSourceKind kind, Uri location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (!Enum.IsDefined(kind) || !location.IsAbsoluteUri || location.Fragment.Length != 0 ||
            location.UserInfo.Length != 0 || location.Query.Length != 0 ||
            (kind == ArtifactSourceKind.Local
                ? !location.IsFile || location.IsUnc
                : location.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Expected a pinned HTTPS URL or an absolute local file URI.", nameof(location));
        }

        if ((kind == ArtifactSourceKind.GitHubRelease &&
             (location.Host != "github.com" ||
              !location.AbsolutePath.Contains("/releases/download/", StringComparison.Ordinal))) ||
            (kind == ArtifactSourceKind.NuGet &&
             (location.Host != "api.nuget.org" ||
              !location.AbsolutePath.StartsWith("/v3-flatcontainer/", StringComparison.Ordinal) ||
              !location.AbsolutePath.EndsWith(".nupkg", StringComparison.Ordinal))))
        {
            throw new ArgumentException("The artifact URL does not match the official service.", nameof(location));
        }

        Kind = kind;
        Location = new Uri(location.AbsoluteUri, UriKind.Absolute);
    }

    public ArtifactSourceKind Kind { get; }
    public Uri Location { get; }

    internal static ArtifactSource FromRelease(Tools.ManagedToolRelease release)
    {
        Uri location = new(release.Source);
        ArtifactSourceKind kind = location.Host switch
        {
            "github.com" => ArtifactSourceKind.GitHubRelease,
            "api.nuget.org" => ArtifactSourceKind.NuGet,
            _ when location.IsFile => ArtifactSourceKind.Local,
            _ => ArtifactSourceKind.Https
        };
        return new(kind, location);
    }
}