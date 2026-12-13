namespace WingetRedirector.Core.GitHub;

public interface IGitHubTokenProvider
{
    Task<string?> GetTokenAsync(
        string apiBaseUrl,
        string? tokenEnvironmentVariable,
        bool useGhCliAuth,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);
}
