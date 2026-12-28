namespace WingetRedirector.Core.Configuration;

public sealed class NuGetSourceConfig
{
    public string ServiceIndexUrl { get; set; } = "https://api.nuget.org/v3/index.json";

    public string? TokenEnvironmentVariable { get; set; }

    public string? UsernameEnvironmentVariable { get; set; }

    public string? ApiKeyHeaderName { get; set; }

    public bool UseGhCliAuth { get; set; } = true;

    public string? PackageNameQuery { get; set; }

    public string? PackageNamePattern { get; set; }

    public string? PackageIdentifierPrefix { get; set; }

    public List<string>? AllowedPackageIdentifiers { get; set; }

    public List<string>? ExcludedPackageIdentifiers { get; set; }

    public string? TargetFramework { get; set; }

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
