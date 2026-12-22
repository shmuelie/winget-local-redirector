namespace WingetRedirector.Core.Configuration;

public sealed class FeedSourceConfig
{
    public string? Organization { get; set; }

    public string? TenantId { get; set; }

    public string? Project { get; set; }

    public string Feed { get; set; } = string.Empty;

    public FeedProtocol Protocol { get; set; } = FeedProtocol.Auto;

    public string? PackageNameQuery { get; set; }

    public string? PackageNamePattern { get; set; }

    public string? PackageIdentifierPrefix { get; set; }

    public List<string>? AllowedPackageIdentifiers { get; set; }

    public List<string>? ExcludedPackageIdentifiers { get; set; }

    public string? Channel { get; set; }

    public int? VersionsCount { get; set; }

    public string? VersionPattern { get; set; }

    public string? ExcludeVersionPattern { get; set; }

    public string? VersionFilterRegex { get; set; }

    public int MaxPackages { get; set; } = 25;

    public bool IncludePrerelease { get; set; }

    public bool IncludeUnlisted { get; set; }

    public bool TrustManifestHashes { get; set; } = true;
}
