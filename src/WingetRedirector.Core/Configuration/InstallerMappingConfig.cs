using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Configuration;

public sealed class InstallerMappingConfig
{
    public string ArtifactName { get; set; } = string.Empty;

    public string? FilePath { get; set; }

    public string? FilePattern { get; set; }

    public string? FolderPath { get; set; }

    public string FolderFilePattern { get; set; } = "*";

    public string? InstallerType { get; set; }

    public string? NestedInstallerType { get; set; }

    public List<NestedInstallerFileConfig>? NestedInstallerFiles { get; set; }

    public string? Architecture { get; set; }

    public string? Scope { get; set; }

    public string? InstallerLocale { get; set; }

    public List<string>? Platform { get; set; }

    public string? MinimumOSVersion { get; set; }

    public List<string>? InstallModes { get; set; }

    public InstallerSwitchesDto? InstallerSwitches { get; set; }

    public List<long>? InstallerSuccessCodes { get; set; }

    public List<ExpectedReturnCodeDto>? ExpectedReturnCodes { get; set; }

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

    public List<AppsAndFeaturesEntryDto>? AppsAndFeaturesEntries { get; set; }

    public DependenciesDto? Dependencies { get; set; }

    public bool? ArchiveBinariesDependOnPath { get; set; }

    public DesiredStateConfigurationDto? DesiredStateConfiguration { get; set; }
}

public sealed class NestedInstallerFileConfig
{
    public string RelativeFilePath { get; set; } = string.Empty;

    public string? PortableCommandAlias { get; set; }
}
