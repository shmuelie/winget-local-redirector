using System.Text.Json.Serialization;

namespace WingetRedirector.Core.Configuration;

[JsonConverter(typeof(JsonStringEnumConverter<FeedProtocol>))]
public enum FeedProtocol
{
    Auto = 0,
    NuGet = 1,
    Npm = 2,
    PyPi = 3,
    Cargo = 4,
}

public sealed class FeedPackageConfig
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

    public string? Organization { get; set; }

    public string? TenantId { get; set; }

    public string? Project { get; set; }

    public string Feed { get; set; } = string.Empty;

    public string FeedPackageName { get; set; } = string.Empty;

    public FeedProtocol Protocol { get; set; } = FeedProtocol.Auto;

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

public sealed class FeedInstallerMappingConfig
{
    public string? FilePath { get; set; }

    public string? FilePattern { get; set; }

    public string? FolderPath { get; set; }

    public string FolderFilePattern { get; set; } = "*";

    public bool StripArchiveRoot { get; set; }

    public string? InstallerType { get; set; }

    public string? NestedInstallerType { get; set; }

    public List<NestedInstallerFileConfig>? NestedInstallerFiles { get; set; }

    public string? Architecture { get; set; }

    public string? Scope { get; set; }

    public string? InstallerLocale { get; set; }

    public List<string>? Platform { get; set; }

    public string? MinimumOSVersion { get; set; }

    public List<string>? InstallModes { get; set; }

    public Models.InstallerSwitchesDto? InstallerSwitches { get; set; }

    public List<long>? InstallerSuccessCodes { get; set; }

    public List<Models.ExpectedReturnCodeDto>? ExpectedReturnCodes { get; set; }

    public string? UpgradeBehavior { get; set; }

    public string? RepairBehavior { get; set; }

    public string? ElevationRequirement { get; set; }

    public List<string>? Commands { get; set; }

    public List<string>? Protocols { get; set; }

    public List<string>? FileExtensions { get; set; }

    public string? PackageFamilyName { get; set; }

    public string? ProductCode { get; set; }

    public string? UpgradeCode { get; set; }

    public List<string>? Capabilities { get; set; }

    public List<string>? RestrictedCapabilities { get; set; }

    public List<Models.AppsAndFeaturesEntryDto>? AppsAndFeaturesEntries { get; set; }

    public Models.DependenciesDto? Dependencies { get; set; }

    public bool? ArchiveBinariesDependOnPath { get; set; }

    public Models.DesiredStateConfigurationDto? DesiredStateConfiguration { get; set; }
}
