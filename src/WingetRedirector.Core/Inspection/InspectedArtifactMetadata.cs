using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Inspection;

public sealed class InspectedArtifactMetadata
{
    public required string InstallerSha256 { get; init; }

    public long SizeBytes { get; init; }

    public string? InstallerType { get; init; }

    public string? Architecture { get; init; }

    public string? PackageVersion { get; init; }

    public string? PackageName { get; init; }

    public string? Publisher { get; init; }

    public string? MinimumOSVersion { get; init; }

    public string? PackageFamilyName { get; init; }

    public string? SignatureSha256 { get; init; }

    public string? ProductCode { get; init; }

    public string? UpgradeCode { get; init; }

    public IReadOnlyList<string>? Capabilities { get; init; }

    public IReadOnlyList<string>? RestrictedCapabilities { get; init; }

    public IReadOnlyList<AppsAndFeaturesEntryDto>? AppsAndFeaturesEntries { get; init; }

    public string? NestedInstallerType { get; init; }

    public IReadOnlyList<NestedInstallerFileDto>? NestedInstallerFiles { get; init; }
}
