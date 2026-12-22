using System.Text.Json.Serialization;

namespace WingetRedirector.Core.Configuration;

[JsonConverter(typeof(JsonStringEnumConverter<VersionSourceMode>))]
public enum VersionSourceMode
{
    BuildNumber = 0,
    BuildNumberRegex = 1,
    PackageMetadata = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<AdoBuildReason>))]
public enum AdoBuildReason
{
    Manual = 0,
    IndividualCI = 1,
    BatchedCI = 2,
    Schedule = 3,
    PullRequest = 4,
    BuildCompletion = 5,
    ResourceTrigger = 6,
    ValidateShelveset = 7,
    CheckInShelveset = 8,
    Triggered = 9,
    All = 10,
}

[JsonConverter(typeof(JsonStringEnumConverter<AdoBuildResult>))]
public enum AdoBuildResult
{
    Succeeded = 0,
    PartiallySucceeded = 1,
    Failed = 2,
    Canceled = 3,
}

public sealed class PackageMappingConfig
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

    public string Project { get; set; } = string.Empty;

    public int DefinitionId { get; set; }

    public string? Branch { get; set; }

    public List<string>? BuildTags { get; set; }

    public List<AdoBuildReason>? BuildReasons { get; set; }

    public List<AdoBuildResult>? BuildResults { get; set; }

    public string? BuildNumberPattern { get; set; }

    public string? BuildNumberRegex { get; set; }

    public List<string>? RequiredStages { get; set; }

    public bool AllowStageWarnings { get; set; } = false;

    public string? Channel { get; set; }

    public int? BuildsCount { get; set; }

    public VersionSourceMode VersionSource { get; set; } = VersionSourceMode.BuildNumber;

    public string? VersionRegex { get; set; }

    public string? YamlManifestPath { get; set; }

    public string? ManifestArtifactName { get; set; }

    public string? ArtifactYamlPath { get; set; }

    public bool TrustManifestHashes { get; set; } = true;

    public List<InstallerMappingConfig> Installers { get; set; } = [];
}
