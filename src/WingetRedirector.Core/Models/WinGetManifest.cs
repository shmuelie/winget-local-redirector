using System.Text.Json.Serialization;

namespace WingetRedirector.Core.Models;

public sealed class ManifestSingleResponseDto
{
    [JsonPropertyName("Data")]
    public PackageManifestDto? Data { get; init; }

    [JsonPropertyName("ContinuationToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContinuationToken { get; init; }

    [JsonPropertyName("UnsupportedQueryParameters")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnsupportedQueryParameters { get; init; }

    [JsonPropertyName("RequiredQueryParameters")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiredQueryParameters { get; init; }
}

public sealed class PackageManifestDto
{
    [JsonPropertyName("PackageIdentifier")]
    public required string PackageIdentifier { get; init; }

    [JsonPropertyName("Versions")]
    public required IReadOnlyList<PackageVersionDto> Versions { get; init; }
}

public sealed class PackageVersionDto
{
    [JsonPropertyName("PackageVersion")]
    public required string PackageVersion { get; init; }

    [JsonPropertyName("Channel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Channel { get; init; }

    [JsonPropertyName("DefaultLocale")]
    public required DefaultLocaleDto DefaultLocale { get; init; }

    [JsonPropertyName("Locales")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<OptionalLocaleDto>? Locales { get; init; }

    [JsonPropertyName("Installers")]
    public required IReadOnlyList<InstallerDto> Installers { get; init; }
}

public sealed class DefaultLocaleDto
{
    [JsonPropertyName("PackageLocale")]
    public required string PackageLocale { get; init; }

    [JsonPropertyName("Publisher")]
    public required string Publisher { get; init; }

    [JsonPropertyName("PublisherUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PublisherUrl { get; init; }

    [JsonPropertyName("PackageName")]
    public required string PackageName { get; init; }

    [JsonPropertyName("PackageUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackageUrl { get; init; }

    [JsonPropertyName("License")]
    public required string License { get; init; }

    [JsonPropertyName("LicenseUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LicenseUrl { get; init; }

    [JsonPropertyName("ShortDescription")]
    public required string ShortDescription { get; init; }

    [JsonPropertyName("Description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("Moniker")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Moniker { get; init; }

    [JsonPropertyName("Tags")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Tags { get; init; }
}

public sealed class OptionalLocaleDto
{
    [JsonPropertyName("PackageLocale")]
    public required string PackageLocale { get; init; }

    [JsonPropertyName("Publisher")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Publisher { get; init; }

    [JsonPropertyName("PackageName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackageName { get; init; }

    [JsonPropertyName("License")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? License { get; init; }

    [JsonPropertyName("ShortDescription")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShortDescription { get; init; }

    [JsonPropertyName("Description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("Tags")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Tags { get; init; }
}

public sealed class InstallerDto
{
    [JsonPropertyName("InstallerIdentifier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstallerIdentifier { get; init; }

    [JsonPropertyName("InstallerSha256")]
    public required string InstallerSha256 { get; init; }

    [JsonPropertyName("InstallerUrl")]
    public required string InstallerUrl { get; init; }

    [JsonPropertyName("Architecture")]
    public required string Architecture { get; init; }

    [JsonPropertyName("InstallerLocale")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstallerLocale { get; init; }

    [JsonPropertyName("Platform")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Platform { get; init; }

    [JsonPropertyName("MinimumOSVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MinimumOSVersion { get; init; }

    [JsonPropertyName("InstallerType")]
    public required string InstallerType { get; init; }

    [JsonPropertyName("Scope")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; init; }

    [JsonPropertyName("SignatureSha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SignatureSha256 { get; init; }

    [JsonPropertyName("InstallModes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? InstallModes { get; init; }

    [JsonPropertyName("InstallerSwitches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InstallerSwitchesDto? InstallerSwitches { get; init; }

    [JsonPropertyName("InstallerSuccessCodes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<long>? InstallerSuccessCodes { get; init; }

    [JsonPropertyName("ExpectedReturnCodes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ExpectedReturnCodeDto>? ExpectedReturnCodes { get; init; }

    [JsonPropertyName("UpgradeBehavior")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpgradeBehavior { get; init; }

    [JsonPropertyName("Commands")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Commands { get; init; }

    [JsonPropertyName("Protocols")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Protocols { get; init; }

    [JsonPropertyName("FileExtensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? FileExtensions { get; init; }

    [JsonPropertyName("Dependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DependenciesDto? Dependencies { get; init; }

    [JsonPropertyName("PackageFamilyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackageFamilyName { get; init; }

    [JsonPropertyName("ProductCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProductCode { get; init; }

    [JsonPropertyName("Capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Capabilities { get; init; }

    [JsonPropertyName("RestrictedCapabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RestrictedCapabilities { get; init; }

    [JsonPropertyName("ReleaseDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReleaseDate { get; init; }

    [JsonPropertyName("ElevationRequirement")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ElevationRequirement { get; init; }

    [JsonPropertyName("AppsAndFeaturesEntries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AppsAndFeaturesEntryDto>? AppsAndFeaturesEntries { get; init; }

    [JsonPropertyName("NestedInstallerType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NestedInstallerType { get; init; }

    [JsonPropertyName("NestedInstallerFiles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<NestedInstallerFileDto>? NestedInstallerFiles { get; init; }

    [JsonPropertyName("RepairBehavior")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RepairBehavior { get; init; }

    [JsonPropertyName("ArchiveBinariesDependOnPath")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ArchiveBinariesDependOnPath { get; init; }

    [JsonPropertyName("DesiredStateConfiguration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesiredStateConfigurationDto? DesiredStateConfiguration { get; init; }
}

public sealed class InstallerSwitchesDto
{
    [JsonPropertyName("Silent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Silent { get; set; }

    [JsonPropertyName("SilentWithProgress")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SilentWithProgress { get; set; }

    [JsonPropertyName("Interactive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Interactive { get; set; }

    [JsonPropertyName("InstallLocation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstallLocation { get; set; }

    [JsonPropertyName("Log")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Log { get; set; }

    [JsonPropertyName("Upgrade")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Upgrade { get; set; }

    [JsonPropertyName("Custom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Custom { get; set; }

    [JsonPropertyName("Repair")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repair { get; set; }
}

public sealed class ExpectedReturnCodeDto
{
    [JsonPropertyName("InstallerReturnCode")]
    public long InstallerReturnCode { get; set; }

    [JsonPropertyName("ReturnResponse")]
    public string ReturnResponse { get; set; } = string.Empty;

    [JsonPropertyName("ReturnResponseUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReturnResponseUrl { get; set; }
}

public sealed class DependenciesDto
{
    [JsonPropertyName("WindowsFeatures")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? WindowsFeatures { get; set; }

    [JsonPropertyName("WindowsLibraries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? WindowsLibraries { get; set; }

    [JsonPropertyName("PackageDependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PackageDependencyDto>? PackageDependencies { get; set; }

    [JsonPropertyName("ExternalDependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ExternalDependencies { get; set; }
}

public sealed class PackageDependencyDto
{
    [JsonPropertyName("PackageIdentifier")]
    public string PackageIdentifier { get; set; } = string.Empty;

    [JsonPropertyName("MinimumVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MinimumVersion { get; set; }
}

public sealed class AppsAndFeaturesEntryDto
{
    [JsonPropertyName("DisplayName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; set; }

    [JsonPropertyName("Publisher")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Publisher { get; set; }

    [JsonPropertyName("DisplayVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayVersion { get; set; }

    [JsonPropertyName("ProductCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProductCode { get; set; }

    [JsonPropertyName("UpgradeCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpgradeCode { get; set; }

    [JsonPropertyName("InstallerType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstallerType { get; set; }
}

public sealed class NestedInstallerFileDto
{
    [JsonPropertyName("RelativeFilePath")]
    public required string RelativeFilePath { get; init; }

    [JsonPropertyName("PortableCommandAlias")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortableCommandAlias { get; init; }
}

public sealed class DesiredStateConfigurationDto
{
    [JsonPropertyName("PowerShell")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PowerShellDscModuleDto>? PowerShell { get; set; }

    [JsonPropertyName("DSCv3")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DscV3ConfigurationDto? DSCv3 { get; set; }
}

public sealed class PowerShellDscModuleDto
{
    [JsonPropertyName("RepositoryUrl")]
    public string RepositoryUrl { get; set; } = string.Empty;

    [JsonPropertyName("ModuleName")]
    public string ModuleName { get; set; } = string.Empty;

    [JsonPropertyName("Resources")]
    public List<PowerShellDscResourceDto> Resources { get; set; } = [];
}

public sealed class PowerShellDscResourceDto
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;
}

public sealed class DscV3ConfigurationDto
{
    [JsonPropertyName("Resources")]
    public List<DscV3ResourceDto> Resources { get; set; } = [];
}

public sealed class DscV3ResourceDto
{
    [JsonPropertyName("Type")]
    public string Type { get; set; } = string.Empty;
}
