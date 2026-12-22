namespace WingetRedirector.Core.Configuration;

public sealed class GitHubSourceConfig
{
    public string Repository { get; set; } = string.Empty;

    public string? ApiBaseUrl { get; set; }

    public string? TokenEnvironmentVariable { get; set; }

    public bool UseGhCliAuth { get; set; } = true;

    public string? PackageIdentifier { get; set; }

    public string? PackageIdentifierPrefix { get; set; }

    public List<string>? AllowedPackageIdentifiers { get; set; }

    public List<string>? ExcludedPackageIdentifiers { get; set; }

    public string? TagPattern { get; set; }

    public string? ExcludeTagPattern { get; set; }

    public string? TagRegex { get; set; }

    public string? ReleaseNamePattern { get; set; }

    public string? TargetBranch { get; set; }

    public string? ManifestAssetPattern { get; set; }

    public string? Channel { get; set; }

    public int? ReleasesCount { get; set; }

    public bool IncludePrerelease { get; set; }

    public bool IncludeDraft { get; set; }

    public bool TrustManifestHashes { get; set; } = true;
}
