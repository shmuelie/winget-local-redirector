using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace WingetRedirector.Core.GitHub;

internal sealed class GitHubTokenProvider(ILogger<GitHubTokenProvider> logger) : IGitHubTokenProvider
{
    private static readonly TimeSpan GhCliCacheDuration = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, CachedToken> _ghCliCache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string?> GetTokenAsync(
        string apiBaseUrl,
        string? tokenEnvironmentVariable,
        bool useGhCliAuth,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(tokenEnvironmentVariable))
        {
            string? explicitToken = Environment.GetEnvironmentVariable(tokenEnvironmentVariable.Trim());
            if (!string.IsNullOrWhiteSpace(explicitToken))
            {
                return explicitToken.Trim();
            }
        }

        string ghHost = ResolveGitHubHostname(apiBaseUrl);
        if (string.Equals(ghHost, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            string? envToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                ?? Environment.GetEnvironmentVariable("GH_TOKEN");
            if (!string.IsNullOrWhiteSpace(envToken))
            {
                return envToken.Trim();
            }
        }

        if (!useGhCliAuth)
        {
            return null;
        }

        if (!forceRefresh
            && _ghCliCache.TryGetValue(ghHost, out CachedToken? cached)
            && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cached.Token;
        }

        string? cliToken = await TryRunGhAuthTokenAsync(ghHost, cancellationToken).ConfigureAwait(false);
        _ghCliCache[ghHost] = new CachedToken(cliToken, DateTimeOffset.UtcNow.Add(GhCliCacheDuration));
        return cliToken;
    }

    internal static string ResolveGitHubHostname(string apiBaseUrl)
    {
        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out Uri? uri))
        {
            return "github.com";
        }

        if (string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return "github.com";
        }

        return uri.Host;
    }

    private async Task<string?> TryRunGhAuthTokenAsync(string hostname, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "gh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("auth");
            psi.ArgumentList.Add("token");
            psi.ArgumentList.Add("--hostname");
            psi.ArgumentList.Add(hostname);

            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            string output = (await stdoutTask.ConfigureAwait(false)).Trim();
            _ = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                return output;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "gh auth token unavailable for host {Host}; proceeding anonymously.", hostname);
        }

        return null;
    }

    private sealed record CachedToken(string? Token, DateTimeOffset ExpiresAtUtc);
}
