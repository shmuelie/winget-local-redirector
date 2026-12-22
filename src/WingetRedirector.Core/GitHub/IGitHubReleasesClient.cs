namespace WingetRedirector.Core.GitHub;

public sealed record GitHubRepoContext(
    string Owner,
    string Repo,
    string ApiBaseUrl,
    string? TokenEnvironmentVariable,
    bool UseGhCliAuth)
{
    public const string DefaultApiBaseUrl = "https://api.github.com/";

    public string FullName => $"{Owner}/{Repo}";

    public string NormalizedApiBaseUrl
    {
        get
        {
            string value = string.IsNullOrWhiteSpace(ApiBaseUrl) ? DefaultApiBaseUrl : ApiBaseUrl.Trim();
            return value.EndsWith('/') ? value : value + "/";
        }
    }

    public static GitHubRepoContext Parse(
        string repository,
        string? apiBaseUrl,
        string? tokenEnvironmentVariable,
        bool useGhCliAuth)
    {
        string trimmed = repository.Trim();
        int slash = trimmed.IndexOf('/');
        if (slash <= 0 || slash >= trimmed.Length - 1 || trimmed.IndexOf('/', slash + 1) >= 0)
        {
            throw new ArgumentException($"GitHub repository '{repository}' must be in 'owner/repo' format.", nameof(repository));
        }

        string owner = trimmed[..slash];
        string repo = trimmed[(slash + 1)..];
        return new GitHubRepoContext(
            owner,
            repo,
            string.IsNullOrWhiteSpace(apiBaseUrl) ? DefaultApiBaseUrl : apiBaseUrl.Trim(),
            tokenEnvironmentVariable,
            useGhCliAuth);
    }
}

public sealed record GitHubReleaseInfo(
    long Id,
    string TagName,
    string? Name,
    bool Draft,
    bool Prerelease,
    DateTimeOffset? PublishedAt,
    string? HtmlUrl,
    IReadOnlyList<GitHubReleaseAssetInfo> Assets,
    string? TargetCommitish = null);

public sealed record GitHubReleaseAssetInfo(
    long Id,
    string Name,
    long Size,
    string ApiUrl,
    string? BrowserDownloadUrl,
    string? Sha256Digest);

public sealed record GitHubReleaseFilter(
    string? TagPattern = null,
    string? ExcludeTagPattern = null,
    string? TagRegex = null,
    string? ReleaseNamePattern = null,
    string? TargetBranch = null)
{
    public bool HasCriteria =>
        !string.IsNullOrWhiteSpace(TagPattern)
        || !string.IsNullOrWhiteSpace(ExcludeTagPattern)
        || !string.IsNullOrWhiteSpace(TagRegex)
        || !string.IsNullOrWhiteSpace(ReleaseNamePattern)
        || !string.IsNullOrWhiteSpace(TargetBranch);
}

public interface IGitHubReleasesClient
{
    Task<IReadOnlyList<GitHubReleaseInfo>> GetReleasesAsync(
        GitHubRepoContext repo,
        int maxReleases,
        bool includePrerelease,
        bool includeDraft,
        GitHubReleaseFilter? filter = null,
        CancellationToken cancellationToken = default);

    Task<string> DownloadAssetTextAsync(
        GitHubRepoContext repo,
        GitHubReleaseAssetInfo asset,
        CancellationToken cancellationToken = default);

    Task<(Stream Content, long? ContentLength)> OpenAssetStreamAsync(
        GitHubRepoContext repo,
        GitHubReleaseAssetInfo asset,
        CancellationToken cancellationToken = default);
}
