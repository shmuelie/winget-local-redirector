using System.Net;
using System.Net.Http.Headers;
using System.IO.Enumeration;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Ado;

namespace WingetRedirector.Core.GitHub;

internal sealed class GitHubReleasesClient : IGitHubReleasesClient, IDisposable
{
    private const string ApiVersionHeader = "2022-11-28";
    private const string UserAgentValue = "winget-local-redirector/1.0";
    private const int MaxRedirects = 5;

    private readonly IGitHubTokenProvider _tokenProvider;
    private readonly ILogger<GitHubReleasesClient> _logger;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public GitHubReleasesClient(
        IGitHubTokenProvider tokenProvider,
        ILogger<GitHubReleasesClient> logger)
        : this(tokenProvider, logger, CreateDefaultHttpClient(), ownsHttp: true)
    {
    }

    internal GitHubReleasesClient(
        IGitHubTokenProvider tokenProvider,
        ILogger<GitHubReleasesClient> logger,
        HttpClient http,
        bool ownsHttp = false)
    {
        _tokenProvider = tokenProvider;
        _logger = logger;
        _http = http;
        _ownsHttp = ownsHttp;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async Task<IReadOnlyList<GitHubReleaseInfo>> GetReleasesAsync(
        GitHubRepoContext repo,
        int maxReleases,
        bool includePrerelease,
        bool includeDraft,
        GitHubReleaseFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        List<GitHubReleaseInfo> results = [];
        int perPage = Math.Clamp(Math.Max(maxReleases * 3, 20), 1, 100);
        bool usePagination = !includeDraft || !includePrerelease || filter?.HasCriteria == true;
        int maxPages = usePagination ? 8 : 1;
        Uri? nextUri = new($"{repo.NormalizedApiBaseUrl}repos/{Uri.EscapeDataString(repo.Owner)}/{Uri.EscapeDataString(repo.Repo)}/releases?per_page={perPage}&page=1");

        for (int page = 1; page <= maxPages && nextUri is not null; page++)
        {
            using HttpResponseMessage response = await SendAuthenticatedAsync(
                repo,
                nextUri,
                accept: "application/vnd.github+json",
                completionOption: HttpCompletionOption.ResponseContentRead,
                cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogWarning("GitHub repository '{Repo}' releases endpoint returned 404.", repo.FullName);
                return [];
            }

            response.EnsureSuccessStatusCode();

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            List<GitHubReleaseDto>? dtos = await JsonSerializer
                .DeserializeAsync(stream, GitHubJsonContext.Default.ListGitHubReleaseDto, cancellationToken)
                .ConfigureAwait(false);

            if (dtos is null || dtos.Count == 0)
            {
                break;
            }

            foreach (GitHubReleaseDto dto in dtos)
            {
                if (string.IsNullOrWhiteSpace(dto.TagName))
                {
                    continue;
                }

                if (dto.Draft && !includeDraft)
                {
                    continue;
                }

                if (dto.Prerelease && !includePrerelease)
                {
                    continue;
                }

                if (!MatchesFilter(dto, filter))
                {
                    continue;
                }

                List<GitHubReleaseAssetInfo> assets = [];
                if (dto.Assets is not null)
                {
                    foreach (GitHubReleaseAssetDto a in dto.Assets)
                    {
                        if (string.IsNullOrWhiteSpace(a.Name) || string.IsNullOrWhiteSpace(a.Url))
                        {
                            continue;
                        }

                        assets.Add(new GitHubReleaseAssetInfo(
                            a.Id,
                            a.Name,
                            a.Size,
                            a.Url,
                            a.BrowserDownloadUrl,
                            ParseSha256Digest(a.Digest)));
                    }
                }

                results.Add(new GitHubReleaseInfo(
                    dto.Id,
                    dto.TagName,
                    dto.Name,
                    dto.Draft,
                    dto.Prerelease,
                    dto.PublishedAt ?? dto.CreatedAt,
                    dto.HtmlUrl,
                    assets,
                    dto.TargetCommitish));

                if (results.Count >= maxReleases)
                {
                    return results;
                }
            }

            if (TryGetNextPageUri(nextUri, response.Headers, out Uri? parsedNext))
            {
                nextUri = parsedNext;
                continue;
            }

            if (dtos.Count >= perPage && TryIncrementPageUri(nextUri, out Uri? incrementedNext))
            {
                nextUri = incrementedNext;
                continue;
            }

            if (dtos.Count < perPage)
            {
                break;
            }

            break;
        }

        return results;
    }

    private static bool MatchesFilter(GitHubReleaseDto dto, GitHubReleaseFilter? filter)
    {
        if (filter is null || !filter.HasCriteria)
        {
            return true;
        }

        string tag = dto.TagName ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(filter.TagPattern)
            && !FileSystemName.MatchesSimpleExpression(filter.TagPattern, tag, ignoreCase: true))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.ExcludeTagPattern)
            && FileSystemName.MatchesSimpleExpression(filter.ExcludeTagPattern, tag, ignoreCase: true))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.TagRegex)
            && !Regex.IsMatch(tag, filter.TagRegex, RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.ReleaseNamePattern)
            && !FileSystemName.MatchesSimpleExpression(filter.ReleaseNamePattern, dto.Name ?? string.Empty, ignoreCase: true))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.TargetBranch))
        {
            string target = dto.TargetCommitish ?? string.Empty;
            if (!FileSystemName.MatchesSimpleExpression(filter.TargetBranch, target, ignoreCase: true))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetNextPageUri(Uri currentUri, HttpResponseHeaders headers, out Uri? nextUri)
    {
        nextUri = null;
        if (!headers.TryGetValues("Link", out IEnumerable<string>? values))
        {
            return false;
        }

        foreach (string raw in values)
        {
            foreach (string segment in raw.Split(','))
            {
                string part = segment.Trim();
                bool isNextLink = part.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)
                    || part.Contains("rel=next", StringComparison.OrdinalIgnoreCase);
                if (!isNextLink)
                {
                    continue;
                }

                int start = part.IndexOf('<');
                int end = part.IndexOf('>');
                if (start < 0 || end <= start)
                {
                    continue;
                }

                string link = part[(start + 1)..end];
                Uri? candidate = null;
                if (Uri.TryCreate(link, UriKind.Absolute, out Uri? absolute))
                {
                    candidate = absolute;
                }
                else if (Uri.TryCreate(currentUri, link, out Uri? relative))
                {
                    candidate = relative;
                }

                if (candidate is not null
                    && string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(candidate.Host, currentUri.Host, StringComparison.OrdinalIgnoreCase))
                {
                    nextUri = candidate;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryIncrementPageUri(Uri currentUri, out Uri? nextUri)
    {
        string text = currentUri.ToString();
        Match pageMatch = Regex.Match(text, @"([?&])page=(\d+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (!pageMatch.Success || !int.TryParse(pageMatch.Groups[2].Value, out int currentPage))
        {
            nextUri = null;
            return false;
        }

        string nextPageValue = (currentPage + 1).ToString(CultureInfo.InvariantCulture);
        int valueStart = pageMatch.Groups[2].Index;
        int valueLength = pageMatch.Groups[2].Length;
        string updated = text[..valueStart] + nextPageValue + text[(valueStart + valueLength)..];
        return Uri.TryCreate(updated, UriKind.Absolute, out nextUri);
    }

    public async Task<string> DownloadAssetTextAsync(
        GitHubRepoContext repo,
        GitHubReleaseAssetInfo asset,
        CancellationToken cancellationToken = default)
    {
        (Stream content, _) = await OpenAssetStreamAsync(repo, asset, cancellationToken).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        using (var reader = new StreamReader(content))
        {
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<(Stream Content, long? ContentLength)> OpenAssetStreamAsync(
        GitHubRepoContext repo,
        GitHubReleaseAssetInfo asset,
        CancellationToken cancellationToken = default)
    {
        Uri initialUri = new(asset.ApiUrl);
        HttpResponseMessage response = await SendAuthenticatedAsync(
            repo,
            initialUri,
            accept: "application/octet-stream",
            completionOption: HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        try
        {
            response.EnsureSuccessStatusCode();
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            long? length = response.Content.Headers.ContentLength ?? (asset.Size > 0 ? asset.Size : null);
            return (new ResponseOwningStream(body, response), length);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        GitHubRepoContext repo,
        Uri uri,
        string accept,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        string? token = await _tokenProvider.GetTokenAsync(
            repo.NormalizedApiBaseUrl,
            repo.TokenEnvironmentVariable,
            repo.UseGhCliAuth,
            forceRefresh: false,
            cancellationToken).ConfigureAwait(false);

        HttpResponseMessage response = await SendFollowingRedirectsAsync(
            uri,
            accept,
            token,
            completionOption,
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized && !string.IsNullOrWhiteSpace(token))
        {
            response.Dispose();
            string? refreshed = await _tokenProvider.GetTokenAsync(
                repo.NormalizedApiBaseUrl,
                repo.TokenEnvironmentVariable,
                repo.UseGhCliAuth,
                forceRefresh: true,
                cancellationToken).ConfigureAwait(false);

            response = await SendFollowingRedirectsAsync(
                uri,
                accept,
                refreshed,
                completionOption,
                cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private async Task<HttpResponseMessage> SendFollowingRedirectsAsync(
        Uri initialUri,
        string accept,
        string? bearerToken,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        Uri currentUri = initialUri;
        string initialHost = initialUri.Host;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.Accept.ParseAdd(accept);
            request.Headers.UserAgent.ParseAdd(UserAgentValue);

            bool sameHost = string.Equals(currentUri.Host, initialHost, StringComparison.OrdinalIgnoreCase);
            if (sameHost)
            {
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", ApiVersionHeader);
                if (!string.IsNullOrWhiteSpace(bearerToken))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                }
            }

            HttpResponseMessage response = await _http
                .SendAsync(request, completionOption, cancellationToken)
                .ConfigureAwait(false);

            if (!IsRedirect(response.StatusCode) || response.Headers.Location is null || hop == MaxRedirects)
            {
                return response;
            }

            Uri nextUri = response.Headers.Location.IsAbsoluteUri
                ? response.Headers.Location
                : new Uri(currentUri, response.Headers.Location);
            response.Dispose();

            if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Refusing non-HTTPS redirect to '{nextUri.Scheme}://{nextUri.Host}'.");
            }

            currentUri = nextUri;
        }

        throw new InvalidOperationException($"Exceeded {MaxRedirects} HTTP redirects fetching '{initialUri}'.");
    }

    private static bool IsRedirect(HttpStatusCode code)
        => code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    internal static string? ParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        string trimmed = digest.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            string hex = trimmed["sha256:".Length..].Trim();
            if (hex.Length == 64 && hex.All(Uri.IsHexDigit))
            {
                return hex.ToUpperInvariant();
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private sealed class ResponseOwningStream(Stream innerStream, HttpResponseMessage response) : DelegatingStream(innerStream)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                response.Dispose();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync().ConfigureAwait(false);
            response.Dispose();
        }
    }
}
