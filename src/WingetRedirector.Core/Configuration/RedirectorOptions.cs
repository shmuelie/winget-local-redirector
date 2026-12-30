namespace WingetRedirector.Core.Configuration;

public sealed class RedirectorOptions
{
    public const string SectionName = "Redirector";

    public const int DefaultPort = 47443;

    public string SourceIdentifier { get; set; } = "Local.AdoRedirector";

    public int Port { get; set; } = DefaultPort;

    public string DefaultOrganization { get; set; } = "https://dev.azure.com/myorg/";

    public string DefaultTenantId { get; set; } = "organizations";

    public int BuildsPerPackage { get; set; } = 5;

    public int MetadataCacheTtlSeconds { get; set; } = 300;

    public int MaxInspectedCacheEntries { get; set; } = 500;

    public string? CallerHeaderSecret { get; set; }

    public bool RequireBranchFilter { get; set; }

    public string MetadataCachePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "winget-local-redirector",
        "metadata-cache.json");

    public HttpsCertificateConfig? HttpsCertificate { get; set; }

    public List<PackageMappingConfig> Packages { get; set; } = [];

    public List<PipelineSourceConfig> PipelineSources { get; set; } = [];

    public List<FeedPackageConfig> FeedPackages { get; set; } = [];

    public List<FeedSourceConfig> FeedSources { get; set; } = [];

    public List<NuGetPackageConfig> NuGetPackages { get; set; } = [];

    public List<NuGetSourceConfig> NuGetSources { get; set; } = [];

    public List<GitHubPackageConfig> GitHubPackages { get; set; } = [];

    public List<GitHubSourceConfig> GitHubSources { get; set; } = [];
}

public sealed class HttpsCertificateConfig
{
    public string? Thumbprint { get; set; }

    public string? Subject { get; set; }

    public string? Store { get; set; }

    public string? Location { get; set; }

    public string? Path { get; set; }

    public string? KeyPath { get; set; }

    public string? PasswordEnvironmentVariable { get; set; }

    public bool AllowInvalid { get; set; }

    public bool HasAnySetting =>
        !string.IsNullOrWhiteSpace(Thumbprint)
        || !string.IsNullOrWhiteSpace(Subject)
        || !string.IsNullOrWhiteSpace(Store)
        || !string.IsNullOrWhiteSpace(Location)
        || !string.IsNullOrWhiteSpace(Path)
        || !string.IsNullOrWhiteSpace(KeyPath)
        || !string.IsNullOrWhiteSpace(PasswordEnvironmentVariable)
        || AllowInvalid;

    public HttpsCertificateConfig Clone() => new()
    {
        Thumbprint = Thumbprint,
        Subject = Subject,
        Store = Store,
        Location = Location,
        Path = Path,
        KeyPath = KeyPath,
        PasswordEnvironmentVariable = PasswordEnvironmentVariable,
        AllowInvalid = AllowInvalid,
    };
}
