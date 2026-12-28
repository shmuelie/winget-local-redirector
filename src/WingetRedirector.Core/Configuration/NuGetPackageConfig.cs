namespace WingetRedirector.Core.Configuration;

public sealed class NuGetPackageConfig
{
    public string PackageIdentifier { get; set; } = string.Empty;

    public string? PackageName { get; set; }

    public string? Publisher { get; set; }

    public string? License { get; set; }

    public string? ShortDescription { get; set; }

    public string? Description { get; set; }

    public string? PackageUrl { get; set; }

    public string? PublisherUrl { get; set; }

    public string? LicenseUrl { get; set; }

    public string? Moniker { get; set; }

    public string? PackageLocale { get; set; }

    public List<string>? Tags { get; set; }

    public string ServiceIndexUrl { get; set; } = "https://api.nuget.org/v3/index.json";

    public string NuGetPackageId { get; set; } = string.Empty;

    public string? TokenEnvironmentVariable { get; set; }

    public string? UsernameEnvironmentVariable { get; set; }

    public string? ApiKeyHeaderName { get; set; }

    public bool UseGhCliAuth { get; set; } = true;

    public string? TargetFramework { get; set; }

    public string? Channel { get; set; }

    public int? VersionsCount { get; set; }

    public string? VersionPattern { get; set; }

    public string? ExcludeVersionPattern { get; set; }

    public string? VersionFilterRegex { get; set; }

    public bool IncludePrerelease { get; set; }

    public bool IncludeUnlisted { get; set; }

    public VersionSourceMode VersionSource { get; set; } = VersionSourceMode.PackageMetadata;

    public string? VersionRegex { get; set; }

    public string? YamlManifestPath { get; set; }

    public bool TrustManifestHashes { get; set; } = true;

    public List<FeedInstallerMappingConfig> Installers { get; set; } = [];
}
