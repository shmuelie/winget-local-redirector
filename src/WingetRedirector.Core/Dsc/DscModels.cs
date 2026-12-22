using System.Text.Json.Serialization;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Dsc;

public sealed class DscSettingsResource
{
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_inDesiredState")]
    public bool? InDesiredState { get; set; }

    public string? SourceIdentifier { get; set; }
    public int? Port { get; set; }
    public string? DefaultOrganization { get; set; }
    public string? DefaultTenantId { get; set; }
    public int? BuildsPerPackage { get; set; }
    public int? MetadataCacheTtlSeconds { get; set; }
    public int? MaxInspectedCacheEntries { get; set; }
    public string? CallerHeaderSecret { get; set; }
    public bool? RequireBranchFilter { get; set; }
    public string? MetadataCachePath { get; set; }
}

public sealed class DscConfigResource
{
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_inDesiredState")]
    public bool? InDesiredState { get; set; }

    public string? SourceIdentifier { get; set; }
    public int? Port { get; set; }
    public string? DefaultOrganization { get; set; }
    public string? DefaultTenantId { get; set; }
    public int? BuildsPerPackage { get; set; }
    public int? MetadataCacheTtlSeconds { get; set; }
    public int? MaxInspectedCacheEntries { get; set; }
    public string? CallerHeaderSecret { get; set; }
    public bool? RequireBranchFilter { get; set; }
    public string? MetadataCachePath { get; set; }
    public List<PackageMappingConfig>? Packages { get; set; }
    public List<PipelineSourceConfig>? PipelineSources { get; set; }
    public List<FeedPackageConfig>? FeedPackages { get; set; }
    public List<FeedSourceConfig>? FeedSources { get; set; }
    public List<GitHubPackageConfig>? GitHubPackages { get; set; }
    public List<GitHubSourceConfig>? GitHubSources { get; set; }
}

public sealed class DscPackageResource
{
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    public bool? InDesiredState { get; set; }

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
    public string? Organization { get; set; }
    public string? TenantId { get; set; }
    public string? Project { get; set; }
    public int? DefinitionId { get; set; }
    public string? Branch { get; set; }
    public List<string>? BuildTags { get; set; }
    public List<AdoBuildReason>? BuildReasons { get; set; }
    public List<AdoBuildResult>? BuildResults { get; set; }
    public string? BuildNumberPattern { get; set; }
    public string? BuildNumberRegex { get; set; }
    public List<string>? RequiredStages { get; set; }
    public bool? AllowStageWarnings { get; set; }
    public string? Channel { get; set; }
    public int? BuildsCount { get; set; }
    public VersionSourceMode? VersionSource { get; set; }
    public string? VersionRegex { get; set; }
    public string? YamlManifestPath { get; set; }
    public string? ManifestArtifactName { get; set; }
    public string? ArtifactYamlPath { get; set; }
    public bool? TrustManifestHashes { get; set; }
    public List<InstallerMappingConfig>? Installers { get; set; }
}

public sealed class DscPipelineSourceResource
{
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    public bool? InDesiredState { get; set; }

    public string? Organization { get; set; }
    public string? TenantId { get; set; }
    public string Project { get; set; } = string.Empty;
    public int DefinitionId { get; set; }
    public string? Branch { get; set; }
    public List<string>? BuildTags { get; set; }
    public List<AdoBuildReason>? BuildReasons { get; set; }
    public List<AdoBuildResult>? BuildResults { get; set; }
    public string? BuildNumberPattern { get; set; }
    public string? BuildNumberRegex { get; set; }
    public List<string>? RequiredStages { get; set; }
    public bool? AllowStageWarnings { get; set; }
    public string? Channel { get; set; }
    public int? BuildsCount { get; set; }
    public string ManifestArtifactName { get; set; } = string.Empty;
    public string? ManifestRootPath { get; set; }
    public string? InstallerArtifactName { get; set; }
    public VersionSourceMode? VersionSource { get; set; }
    public string? VersionRegex { get; set; }
    public bool? TrustManifestHashes { get; set; }
    public List<string>? AllowedPackageIdentifiers { get; set; }
}

public sealed class DscFeedPackageResource
{
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    public bool? InDesiredState { get; set; }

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
    public string? Organization { get; set; }
    public string? TenantId { get; set; }
    public string? Project { get; set; }
    public string? Feed { get; set; }
    public string? FeedPackageName { get; set; }
    public FeedProtocol? Protocol { get; set; }
    public string? Channel { get; set; }
    public int? VersionsCount { get; set; }
    public string? VersionPattern { get; set; }
    public string? ExcludeVersionPattern { get; set; }
    public string? VersionFilterRegex { get; set; }
    public bool? IncludePrerelease { get; set; }
    public bool? IncludeUnlisted { get; set; }
    public VersionSourceMode? VersionSource { get; set; }
    public string? VersionRegex { get; set; }
    public string? YamlManifestPath { get; set; }
    public bool? TrustManifestHashes { get; set; }
    public List<FeedInstallerMappingConfig>? Installers { get; set; }
}

public sealed class DscFeedSourceResource
{
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    public bool? InDesiredState { get; set; }

    public string? Organization { get; set; }
    public string? TenantId { get; set; }
    public string? Project { get; set; }
    public string Feed { get; set; } = string.Empty;
    public FeedProtocol? Protocol { get; set; }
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
    public int? MaxPackages { get; set; }
    public bool? IncludePrerelease { get; set; }
    public bool? IncludeUnlisted { get; set; }
    public bool? TrustManifestHashes { get; set; }
}

public sealed class DscGitHubPackageResource
{
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    public bool? InDesiredState { get; set; }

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
    public string? Repository { get; set; }
    public string? ApiBaseUrl { get; set; }
    public string? TokenEnvironmentVariable { get; set; }
    public bool? UseGhCliAuth { get; set; }
    public string? TagPattern { get; set; }
    public string? ExcludeTagPattern { get; set; }
    public string? TagRegex { get; set; }
    public string? ReleaseNamePattern { get; set; }
    public string? TargetBranch { get; set; }
    public bool? IncludePrerelease { get; set; }
    public bool? IncludeDraft { get; set; }
    public string? Channel { get; set; }
    public int? ReleasesCount { get; set; }
    public VersionSourceMode? VersionSource { get; set; }
    public string? VersionRegex { get; set; }
    public string? YamlManifestPath { get; set; }
    public string? ManifestAssetPattern { get; set; }
    public bool? TrustManifestHashes { get; set; }
    public List<GitHubInstallerMappingConfig>? Installers { get; set; }
}

public sealed class DscGitHubSourceResource
{
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    public bool? InDesiredState { get; set; }

    public string Repository { get; set; } = string.Empty;
    public string? ApiBaseUrl { get; set; }
    public string? TokenEnvironmentVariable { get; set; }
    public bool? UseGhCliAuth { get; set; }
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
    public bool? IncludePrerelease { get; set; }
    public bool? IncludeDraft { get; set; }
    public bool? TrustManifestHashes { get; set; }
}
