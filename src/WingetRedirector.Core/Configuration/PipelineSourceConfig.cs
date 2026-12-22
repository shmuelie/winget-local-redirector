namespace WingetRedirector.Core.Configuration;

public sealed class PipelineSourceConfig
{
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

    public string ManifestArtifactName { get; set; } = string.Empty;

    public string ManifestRootPath { get; set; } = "/";

    public string? InstallerArtifactName { get; set; }

    public VersionSourceMode VersionSource { get; set; } = VersionSourceMode.PackageMetadata;

    public string? VersionRegex { get; set; }

    public bool TrustManifestHashes { get; set; } = true;

    public List<string>? AllowedPackageIdentifiers { get; set; }
}
