using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Shmuelie.Dsc.Json;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Dsc;

[DscResourceSchema(
    Title = "WinGet Local Redirector Settings",
    Description = "Manages top-level Redirector scalar settings in appsettings.json without modifying package or source lists.")]
public sealed partial class DscSettingsResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "WinGet REST Source identifier returned by /information (minimum 3 characters).", MinLength = 3)]
    public string? SourceIdentifier { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Loopback HTTPS listen port (1-65535).", Minimum = 1, Maximum = 65535)]
    public int? Port { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Default Azure DevOps organization HTTPS URI (e.g., https://dev.azure.com/myorg/).")]
    public string? DefaultOrganization { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Default Microsoft Entra tenant ID or 'organizations'.")]
    public string? DefaultTenantId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Default number of recent succeeded builds to expose per configured package.", Minimum = 1)]
    public int? BuildsPerPackage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Metadata cache time-to-live in seconds (0 or greater).", Minimum = 0)]
    public int? MetadataCacheTtlSeconds { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Maximum number of inspected artifact metadata entries retained in the local cache.", Minimum = 1)]
    public int? MaxInspectedCacheEntries { get; set; }

    [DscSchemaProperty(Description = "Optional shared secret expected in the Windows-Package-Manager header and used to sign download URLs.")]
    public string? CallerHeaderSecret { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "When true, every Packages and PipelineSources entry must specify a Branch filter.")]
    public bool? RequireBranchFilter { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Path to the local JSON metadata/hash cache file.")]
    public string? MetadataCachePath { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Optional custom localhost HTTPS certificate configuration (Windows certificate store thumbprint/subject, PFX, or PEM cert+key).")]
    public HttpsCertificateConfig? HttpsCertificate { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector Configuration",
    Description = "Manages the complete Redirector configuration section in appsettings.json.")]
public sealed partial class DscConfigResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "WinGet REST Source identifier returned by /information (minimum 3 characters).", MinLength = 3)]
    public string? SourceIdentifier { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Loopback HTTPS listen port (1-65535).", Minimum = 1, Maximum = 65535)]
    public int? Port { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Default Azure DevOps organization HTTPS URI (e.g., https://dev.azure.com/myorg/).")]
    public string? DefaultOrganization { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Default Microsoft Entra tenant ID or 'organizations'.")]
    public string? DefaultTenantId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Default number of recent succeeded builds to expose per configured package.", Minimum = 1)]
    public int? BuildsPerPackage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Metadata cache time-to-live in seconds (0 or greater).", Minimum = 0)]
    public int? MetadataCacheTtlSeconds { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Maximum number of inspected artifact metadata entries retained in the local cache.", Minimum = 1)]
    public int? MaxInspectedCacheEntries { get; set; }

    [DscSchemaProperty(Description = "Optional shared secret expected in the Windows-Package-Manager header and used to sign download URLs.")]
    public string? CallerHeaderSecret { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "When true, every Packages and PipelineSources entry must specify a Branch filter.")]
    public bool? RequireBranchFilter { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Path to the local JSON metadata/hash cache file.")]
    public string? MetadataCachePath { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Optional custom localhost HTTPS certificate configuration (Windows certificate store thumbprint/subject, PFX, or PEM cert+key).")]
    public HttpsCertificateConfig? HttpsCertificate { get; set; }

    [DscSchemaProperty(Description = "Explicit Azure Pipelines build artifact package mappings.")]
    public List<PackageMappingConfig>? Packages { get; set; }

    [DscSchemaProperty(Description = "Auto-discovered multi-package Azure Pipelines manifest sources.")]
    public List<PipelineSourceConfig>? PipelineSources { get; set; }

    [DscSchemaProperty(Description = "Explicit Azure Artifacts feed package mappings.")]
    public List<FeedPackageConfig>? FeedPackages { get; set; }

    [DscSchemaProperty(Description = "Auto-discovered Azure Artifacts feed sources.")]
    public List<FeedSourceConfig>? FeedSources { get; set; }

    [DscSchemaProperty(Description = "Explicit generic NuGet v3 feed package mappings.")]
    public List<NuGetPackageConfig>? NuGetPackages { get; set; }

    [DscSchemaProperty(Description = "Auto-discovered generic NuGet v3 feed sources.")]
    public List<NuGetSourceConfig>? NuGetSources { get; set; }

    [DscSchemaProperty(Description = "Explicit GitHub Releases package mappings.")]
    public List<GitHubPackageConfig>? GitHubPackages { get; set; }

    [DscSchemaProperty(Description = "Auto-discovered GitHub Releases repository sources.")]
    public List<GitHubSourceConfig>? GitHubSources { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector Package",
    Description = "Manages an individual Azure Pipelines package mapping in Redirector.Packages.")]
public sealed partial class DscPackageResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance should exist.", DefaultJson = "true")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [Required]
    [DscSchemaProperty(Description = "Unique WinGet package identifier (e.g., Contoso.MyApp).")]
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

    [DscSchemaProperty(Description = "Azure DevOps project name.")]
    public string? Project { get; set; }

    [DscSchemaProperty(Description = "Azure Pipelines build definition ID.", Minimum = 1)]
    public int? DefinitionId { get; set; }

    public string? Branch { get; set; }

    [DscSchemaProperty(Description = "Optional list of Azure Pipelines build tags that a build must carry.")]
    public List<string>? BuildTags { get; set; }

    [DscSchemaProperty(Description = "Optional list of Azure Pipelines build reasons to include.")]
    public List<AdoBuildReason>? BuildReasons { get; set; }

    [DscSchemaProperty(Description = "Optional list of completed Azure Pipelines build results to include (defaults to Succeeded).")]
    public List<AdoBuildResult>? BuildResults { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter matched against Azure Pipelines build numbers.")]
    public string? BuildNumberPattern { get; set; }

    [DscSchemaProperty(Description = "Optional regular expression filter matched against Azure Pipelines build numbers.")]
    public string? BuildNumberRegex { get; set; }

    [DscSchemaProperty(Description = "Optional list of Azure Pipelines stage identifiers or names that must complete successfully.")]
    public List<string>? RequiredStages { get; set; }

    [DscSchemaProperty(Description = "When true, RequiredStages also accepts stages completing with result 'succeededWithIssues'.")]
    public bool? AllowStageWarnings { get; set; }

    public string? Channel { get; set; }

    [DscSchemaProperty(Minimum = 1)]
    public int? BuildsCount { get; set; }

    public VersionSourceMode? VersionSource { get; set; }
    public string? VersionRegex { get; set; }
    public string? YamlManifestPath { get; set; }

    [DscSchemaProperty(Description = "Azure Pipelines artifact name containing WinGet YAML/JSON manifests.")]
    public string? ManifestArtifactName { get; set; }

    public string? ArtifactYamlPath { get; set; }
    public bool? TrustManifestHashes { get; set; }
    public List<InstallerMappingConfig>? Installers { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector Pipeline Source",
    Description = "Manages an individual Azure Pipelines manifest auto-discovery source in Redirector.PipelineSources.")]
public sealed partial class DscPipelineSourceResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance should exist.", DefaultJson = "true")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    public string? Organization { get; set; }
    public string? TenantId { get; set; }

    [Required]
    [DscSchemaProperty(Description = "Azure DevOps project name.")]
    public string Project { get; set; } = string.Empty;

    [Required]
    [DscSchemaProperty(Description = "Azure Pipelines build definition ID.", Minimum = 1)]
    public int DefinitionId { get; set; }

    public string? Branch { get; set; }

    [DscSchemaProperty(Description = "Optional list of Azure Pipelines build tags that a build must carry.")]
    public List<string>? BuildTags { get; set; }

    [DscSchemaProperty(Description = "Optional list of Azure Pipelines build reasons to include.")]
    public List<AdoBuildReason>? BuildReasons { get; set; }

    [DscSchemaProperty(Description = "Optional list of completed Azure Pipelines build results to include (defaults to Succeeded).")]
    public List<AdoBuildResult>? BuildResults { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter matched against Azure Pipelines build numbers.")]
    public string? BuildNumberPattern { get; set; }

    [DscSchemaProperty(Description = "Optional regular expression filter matched against Azure Pipelines build numbers.")]
    public string? BuildNumberRegex { get; set; }

    [DscSchemaProperty(Description = "Optional list of Azure Pipelines stage identifiers or names that must complete successfully.")]
    public List<string>? RequiredStages { get; set; }

    [DscSchemaProperty(Description = "When true, RequiredStages also accepts stages completing with result 'succeededWithIssues'.")]
    public bool? AllowStageWarnings { get; set; }

    public string? Channel { get; set; }

    [DscSchemaProperty(Minimum = 1)]
    public int? BuildsCount { get; set; }

    [Required]
    [DscSchemaProperty(Description = "Azure Pipelines artifact name containing WinGet YAML/JSON manifests.")]
    public string ManifestArtifactName { get; set; } = string.Empty;

    [DscSchemaProperty(Description = "Root folder path inside the manifest artifact (default '/').")]
    public string? ManifestRootPath { get; set; }

    public string? InstallerArtifactName { get; set; }
    public VersionSourceMode? VersionSource { get; set; }
    public string? VersionRegex { get; set; }
    public bool? TrustManifestHashes { get; set; }
    public List<string>? AllowedPackageIdentifiers { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector Feed Package",
    Description = "Manages an individual Azure Artifacts feed package mapping in Redirector.FeedPackages.")]
public sealed partial class DscFeedPackageResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance should exist.", DefaultJson = "true")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [Required]
    [DscSchemaProperty(Description = "Unique WinGet package identifier (e.g., Contoso.MyApp).")]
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

    [DscSchemaProperty(Description = "Azure DevOps project name.")]
    public string? Project { get; set; }

    [DscSchemaProperty(Description = "Azure Artifacts feed name (optionally with '@view' suffix).")]
    public string? Feed { get; set; }

    [DscSchemaProperty(Description = "Package name inside the Azure Artifacts feed.")]
    public string? FeedPackageName { get; set; }

    [DscSchemaProperty(Description = "Azure Artifacts feed protocol (Auto, NuGet, Npm, PyPi, or Cargo).")]
    public FeedProtocol? Protocol { get; set; }

    public string? TargetFramework { get; set; }

    public string? Channel { get; set; }

    [DscSchemaProperty(Minimum = 1)]
    public int? VersionsCount { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter applied to discovered feed version strings.")]
    public string? VersionPattern { get; set; }

    [DscSchemaProperty(Description = "Optional glob exclusion filter applied to discovered feed version strings.")]
    public string? ExcludeVersionPattern { get; set; }

    [DscSchemaProperty(Description = "Optional regular expression filter applied to discovered feed version strings.")]
    public string? VersionFilterRegex { get; set; }

    public bool? IncludePrerelease { get; set; }
    public bool? IncludeUnlisted { get; set; }
    public VersionSourceMode? VersionSource { get; set; }
    public string? VersionRegex { get; set; }
    public string? YamlManifestPath { get; set; }
    public bool? TrustManifestHashes { get; set; }
    public List<FeedInstallerMappingConfig>? Installers { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector Feed Source",
    Description = "Manages an individual Azure Artifacts feed auto-discovery source in Redirector.FeedSources.")]
public sealed partial class DscFeedSourceResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance should exist.", DefaultJson = "true")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    public string? Organization { get; set; }
    public string? TenantId { get; set; }

    [DscSchemaProperty(Description = "Azure DevOps project name.")]
    public string? Project { get; set; }

    [Required]
    [DscSchemaProperty(Description = "Azure Artifacts feed name (optionally with '@view' suffix).")]
    public string Feed { get; set; } = string.Empty;

    [DscSchemaProperty(Description = "Azure Artifacts feed protocol (Auto, NuGet, Npm, PyPi, or Cargo).")]
    public FeedProtocol? Protocol { get; set; }

    public string? PackageNameQuery { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter applied to Azure Artifacts feed package names during discovery.")]
    public string? PackageNamePattern { get; set; }

    public string? PackageIdentifierPrefix { get; set; }
    public List<string>? AllowedPackageIdentifiers { get; set; }

    [DscSchemaProperty(Description = "Optional blocklist of PackageIdentifier glob patterns excluded from auto-discovery.")]
    public List<string>? ExcludedPackageIdentifiers { get; set; }

    public string? Channel { get; set; }

    [DscSchemaProperty(Minimum = 1)]
    public int? VersionsCount { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter applied to discovered feed version strings.")]
    public string? VersionPattern { get; set; }

    [DscSchemaProperty(Description = "Optional glob exclusion filter applied to discovered feed version strings.")]
    public string? ExcludeVersionPattern { get; set; }

    [DscSchemaProperty(Description = "Optional regular expression filter applied to discovered feed version strings.")]
    public string? VersionFilterRegex { get; set; }

    [DscSchemaProperty(Minimum = 1)]
    public int? MaxPackages { get; set; }

    public bool? IncludePrerelease { get; set; }
    public bool? IncludeUnlisted { get; set; }
    public bool? TrustManifestHashes { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector GitHub Package",
    Description = "Manages an individual GitHub Releases package mapping in Redirector.GitHubPackages.")]
public sealed partial class DscGitHubPackageResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance should exist.", DefaultJson = "true")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [Required]
    [DscSchemaProperty(Description = "Unique WinGet package identifier (e.g., Contoso.MyApp).")]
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

    [DscSchemaProperty(Description = "GitHub repository in 'owner/repo' format.", Pattern = @"^[^/\s]+/[^/\s]+$")]
    public string? Repository { get; set; }

    [DscSchemaProperty(Description = "Optional GitHub API base HTTPS URI (defaults to https://api.github.com/).")]
    public string? ApiBaseUrl { get; set; }

    [DscSchemaProperty(Description = "Optional environment variable name containing a GitHub token.")]
    public string? TokenEnvironmentVariable { get; set; }

    [DscSchemaProperty(Description = "When true, falls back to 'gh auth token' when no token environment variable is set.")]
    public bool? UseGhCliAuth { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter for GitHub Release tag names (e.g., 'v*').")]
    public string? TagPattern { get; set; }

    [DscSchemaProperty(Description = "Optional glob exclusion filter for GitHub Release tag names.")]
    public string? ExcludeTagPattern { get; set; }

    [DscSchemaProperty(Description = "Optional regular expression filter applied to GitHub Release tag names.")]
    public string? TagRegex { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter for GitHub Release Name values.")]
    public string? ReleaseNamePattern { get; set; }

    [DscSchemaProperty(Description = "Optional exact/glob filter for GitHub Release target_commitish branch values.")]
    public string? TargetBranch { get; set; }

    public bool? IncludePrerelease { get; set; }
    public bool? IncludeDraft { get; set; }
    public string? Channel { get; set; }

    [DscSchemaProperty(Description = "Maximum number of GitHub Releases to expose.", Minimum = 1)]
    public int? ReleasesCount { get; set; }

    public VersionSourceMode? VersionSource { get; set; }
    public string? VersionRegex { get; set; }
    public string? YamlManifestPath { get; set; }

    [DscSchemaProperty(Description = "Optional glob matching release-attached WinGet YAML/JSON manifest assets.")]
    public string? ManifestAssetPattern { get; set; }

    public bool? TrustManifestHashes { get; set; }
    public List<GitHubInstallerMappingConfig>? Installers { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector GitHub Source",
    Description = "Manages an individual GitHub Releases auto-discovery source in Redirector.GitHubSources.")]
public sealed partial class DscGitHubSourceResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance should exist.", DefaultJson = "true")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [Required]
    [DscSchemaProperty(Description = "GitHub repository in 'owner/repo' format.", Pattern = @"^[^/\s]+/[^/\s]+$")]
    public string Repository { get; set; } = string.Empty;

    [DscSchemaProperty(Description = "Optional GitHub API base HTTPS URI (defaults to https://api.github.com/).")]
    public string? ApiBaseUrl { get; set; }

    [DscSchemaProperty(Description = "Optional environment variable name containing a GitHub token.")]
    public string? TokenEnvironmentVariable { get; set; }

    [DscSchemaProperty(Description = "When true, falls back to 'gh auth token' when no token environment variable is set.")]
    public bool? UseGhCliAuth { get; set; }

    [DscSchemaProperty(Description = "Unique WinGet package identifier (e.g., Contoso.MyApp).")]
    public string? PackageIdentifier { get; set; }

    public string? PackageIdentifierPrefix { get; set; }
    public List<string>? AllowedPackageIdentifiers { get; set; }

    [DscSchemaProperty(Description = "Optional blocklist of PackageIdentifier glob patterns excluded from auto-discovery.")]
    public List<string>? ExcludedPackageIdentifiers { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter for GitHub Release tag names (e.g., 'v*').")]
    public string? TagPattern { get; set; }

    [DscSchemaProperty(Description = "Optional glob exclusion filter for GitHub Release tag names.")]
    public string? ExcludeTagPattern { get; set; }

    [DscSchemaProperty(Description = "Optional regular expression filter applied to GitHub Release tag names.")]
    public string? TagRegex { get; set; }

    [DscSchemaProperty(Description = "Optional glob filter for GitHub Release Name values.")]
    public string? ReleaseNamePattern { get; set; }

    [DscSchemaProperty(Description = "Optional exact/glob filter for GitHub Release target_commitish branch values.")]
    public string? TargetBranch { get; set; }

    [DscSchemaProperty(Description = "Optional glob matching release-attached WinGet YAML/JSON manifest assets.")]
    public string? ManifestAssetPattern { get; set; }

    public string? Channel { get; set; }

    [DscSchemaProperty(Description = "Maximum number of GitHub Releases to expose.", Minimum = 1)]
    public int? ReleasesCount { get; set; }

    public bool? IncludePrerelease { get; set; }
    public bool? IncludeDraft { get; set; }
    public bool? TrustManifestHashes { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector NuGet Package",
    Description = "Manages an individual generic NuGet v3 feed package mapping in Redirector.NuGetPackages.")]
public sealed partial class DscNuGetPackageResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance should exist.", DefaultJson = "true")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [Required]
    [DscSchemaProperty(Description = "Unique WinGet package identifier (e.g., Contoso.MyTool).")]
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

    [DscSchemaProperty(Description = "NuGet v3 service index HTTPS URI (defaults to https://api.nuget.org/v3/index.json).")]
    public string? ServiceIndexUrl { get; set; }

    [DscSchemaProperty(Description = "NuGet package ID on the NuGet v3 feed.")]
    public string? NuGetPackageId { get; set; }

    public string? TokenEnvironmentVariable { get; set; }
    public string? UsernameEnvironmentVariable { get; set; }
    public string? ApiKeyHeaderName { get; set; }
    public bool? UseGhCliAuth { get; set; }
    public string? TargetFramework { get; set; }
    public string? Channel { get; set; }

    [DscSchemaProperty(Minimum = 1)]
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

[DscResourceSchema(
    Title = "WinGet Local Redirector NuGet Source",
    Description = "Manages an individual generic NuGet v3 feed auto-discovery source in Redirector.NuGetSources.")]
public sealed partial class DscNuGetSourceResource
{
    [DscSchemaProperty(Description = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.")]
    public string? ConfigPath { get; set; }

    [JsonPropertyName("_exist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance should exist.", DefaultJson = "true")]
    public bool? Exist { get; set; }

    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [Required]
    [DscSchemaProperty(Description = "NuGet v3 service index HTTPS URI (e.g., https://api.nuget.org/v3/index.json).")]
    public string ServiceIndexUrl { get; set; } = string.Empty;

    public string? TokenEnvironmentVariable { get; set; }
    public string? UsernameEnvironmentVariable { get; set; }
    public string? ApiKeyHeaderName { get; set; }
    public bool? UseGhCliAuth { get; set; }
    public string? PackageNameQuery { get; set; }
    public string? PackageNamePattern { get; set; }
    public string? PackageIdentifierPrefix { get; set; }
    public List<string>? AllowedPackageIdentifiers { get; set; }
    public List<string>? ExcludedPackageIdentifiers { get; set; }
    public string? TargetFramework { get; set; }
    public string? Channel { get; set; }

    [DscSchemaProperty(Minimum = 1)]
    public int? VersionsCount { get; set; }

    public string? VersionPattern { get; set; }
    public string? ExcludeVersionPattern { get; set; }
    public string? VersionFilterRegex { get; set; }

    [DscSchemaProperty(Minimum = 1)]
    public int? MaxPackages { get; set; }

    public bool? IncludePrerelease { get; set; }
    public bool? IncludeUnlisted { get; set; }
    public bool? TrustManifestHashes { get; set; }
}

[DscResourceSchema(
    Title = "WinGet Local Redirector Startup",
    Description = "Manages automatic startup with Windows via the MSIX StartupTask (WingetLocalRedirectorTray).")]
public sealed partial class DscStartupResource
{
    [JsonPropertyName("_inDesiredState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Indicates whether the resource instance is in the desired state.", ReadOnly = true)]
    public bool? InDesiredState { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Desired auto-start state for the MSIX StartupTask.")]
    public bool? Enabled { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [DscSchemaProperty(Description = "Current Windows StartupTaskState (Enabled, Disabled, DisabledByUser, DisabledByPolicy, EnabledByPolicy, or Unpackaged).", ReadOnly = true)]
    public AppStartupState? State { get; set; }
}
