using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.GitHub;

namespace WingetRedirector.Core.NuGet;

internal sealed class NuGetV3Client : INuGetV3Client, IDisposable
{
    private const int MaxRedirects = 5;

    private readonly IGitHubTokenProvider _gitHubTokenProvider;
    private readonly ILogger<NuGetV3Client> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHandler;
    private readonly HttpMessageHandler? _handler;
    private readonly ConcurrentDictionary<string, CachedServiceEndpoints> _serviceIndexCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedArchive> _archiveCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _archiveLocks = new(StringComparer.Ordinal);

    public NuGetV3Client(
        IGitHubTokenProvider gitHubTokenProvider,
        ILogger<NuGetV3Client> logger,
        HttpMessageHandler? httpMessageHandler = null)
    {
        _gitHubTokenProvider = gitHubTokenProvider;
        _logger = logger;
        if (httpMessageHandler is null)
        {
            _handler = new HttpClientHandler { AllowAutoRedirect = false };
            _httpClient = new HttpClient(_handler, disposeHandler: false);
            _ownsHandler = true;
        }
        else
        {
            _httpClient = new HttpClient(httpMessageHandler, disposeHandler: false);
            _ownsHandler = false;
        }

        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("WinGetLocalRedirector/1.0");
    }

    public async Task<IReadOnlyList<NuGetPackageSummary>> SearchPackagesAsync(
        NuGetFeedContext feed,
        string? query,
        bool includePrerelease,
        int top,
        CancellationToken cancellationToken = default)
    {
        CachedServiceEndpoints endpoints = await GetServiceEndpointsAsync(feed, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(endpoints.SearchQueryService))
        {
            return [];
        }

        string separator = endpoints.SearchQueryService.Contains('?') ? "&" : "?";
        var url = new StringBuilder(endpoints.SearchQueryService);
        url.Append(separator);
        url.Append($"prerelease={(includePrerelease ? "true" : "false")}&take={Math.Max(1, top)}&semVerLevel=2.0.0");
        if (!string.IsNullOrWhiteSpace(query))
        {
            url.Append($"&q={Uri.EscapeDataString(query.Trim())}");
        }

        using HttpResponseMessage response = await SendGetAsync(feed, url.ToString(), HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        NuGetSearchResponseDto? parsed = JsonSerializer.Deserialize(json, NuGetJsonContext.Default.NuGetSearchResponseDto);
        if (parsed?.Data is null)
        {
            return [];
        }

        List<NuGetPackageSummary> results = [];
        foreach (NuGetSearchPackageDto item in parsed.Data)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                continue;
            }

            List<string> versions = item.Versions?
                .Select(v => v.Version?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .Reverse()
                .ToList() ?? [];

            if (versions.Count == 0 && !string.IsNullOrWhiteSpace(item.Version))
            {
                versions.Add(item.Version.Trim());
            }

            List<string>? packageTypes = item.PackageTypes?
                .Select(pt => pt.Name?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var meta = new FeedPackageMetadata(
                PackageName: string.IsNullOrWhiteSpace(item.Title) ? item.Id : item.Title.Trim(),
                Publisher: item.Authors is { Count: > 0 } ? string.Join(", ", item.Authors) : null,
                License: null,
                LicenseUrl: item.LicenseUrl,
                PackageUrl: item.ProjectUrl,
                ShortDescription: string.IsNullOrWhiteSpace(item.Summary) ? item.Description : item.Summary,
                Description: item.Description,
                Tags: item.Tags is { Count: > 0 } ? item.Tags : null,
                PackageTypes: packageTypes is { Count: > 0 } ? packageTypes : null);

            results.Add(new NuGetPackageSummary(item.Id.Trim(), versions, packageTypes, meta));
        }

        return results;
    }

    public async Task<IReadOnlyList<NuGetPackageVersionInfo>> GetPackageVersionsAsync(
        NuGetFeedContext feed,
        string packageId,
        bool includePrerelease,
        int top,
        CancellationToken cancellationToken = default)
    {
        CachedServiceEndpoints endpoints = await GetServiceEndpointsAsync(feed, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(endpoints.PackageBaseAddress))
        {
            return [];
        }

        string idLower = packageId.Trim().ToLowerInvariant();
        string url = $"{endpoints.PackageBaseAddress.TrimEnd('/')}/{Uri.EscapeDataString(idLower)}/index.json";

        using HttpResponseMessage response = await SendGetAsync(feed, url, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        NuGetFlatVersionsDto? parsed = JsonSerializer.Deserialize(json, NuGetJsonContext.Default.NuGetFlatVersionsDto);
        if (parsed?.Versions is not { Count: > 0 })
        {
            return [];
        }

        // PackageBaseAddress index.json lists versions in ascending NuGet version order; reverse for newest-first.
        return parsed.Versions
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Where(v => includePrerelease || !AdoFeedClient.IsPrereleaseVersion(Configuration.FeedProtocol.NuGet, v))
            .Reverse()
            .Take(Math.Max(1, top))
            .Select(v => new NuGetPackageVersionInfo(packageId.Trim(), v, v))
            .ToList();
    }

    public async Task<FeedPackageMetadata?> GetPackageMetadataAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken = default)
    {
        CachedServiceEndpoints endpoints = await GetServiceEndpointsAsync(feed, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(endpoints.PackageBaseAddress))
        {
            return null;
        }

        string idLower = packageId.Trim().ToLowerInvariant();
        string verLower = version.Trim().ToLowerInvariant();
        string url = $"{endpoints.PackageBaseAddress.TrimEnd('/')}/{Uri.EscapeDataString(idLower)}/{Uri.EscapeDataString(verLower)}/{Uri.EscapeDataString(idLower)}.nuspec";

        using HttpResponseMessage response = await SendGetAsync(feed, url, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        string xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return FeedArchiveHelper.ParseNuspec(xml);
    }

    public async Task<IReadOnlyList<FeedArchiveFileEntry>> ListArchiveFilesAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken = default)
    {
        using ArchiveLease lease = await EnsureArchiveDownloadedAsync(feed, packageId, version, cancellationToken).ConfigureAwait(false);
        return await FeedArchiveHelper.ListEntriesAsync(lease.FilePath, FeedArchiveKind.Zip, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AdoFileStreamResult> OpenPackageArchiveStreamAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken = default)
    {
        ArchiveLease lease = await EnsureArchiveDownloadedAsync(feed, packageId, version, cancellationToken).ConfigureAwait(false);
        try
        {
            FileStream fs = new(lease.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            return new AdoFileStreamResult(new NuGetLeaseOwnedStream(fs, lease), fs.Length);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<AdoFileStreamResult> OpenArchiveEntryStreamAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        string entryPath,
        CancellationToken cancellationToken = default)
    {
        ArchiveLease lease = await EnsureArchiveDownloadedAsync(feed, packageId, version, cancellationToken).ConfigureAwait(false);
        try
        {
            Stream entryStream = await FeedArchiveHelper
                .OpenEntryStreamAsync(lease.FilePath, FeedArchiveKind.Zip, entryPath, lease, cancellationToken)
                .ConfigureAwait(false);
            long? len = entryStream.CanSeek ? entryStream.Length : null;
            return new AdoFileStreamResult(entryStream, len);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private async Task<CachedServiceEndpoints> GetServiceEndpointsAsync(NuGetFeedContext feed, CancellationToken cancellationToken)
    {
        string key = feed.ServiceIndexUrl.Trim();
        if (_serviceIndexCache.TryGetValue(key, out CachedServiceEndpoints? cached)
            && cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cached;
        }

        using HttpResponseMessage response = await SendGetAsync(feed, key, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        NuGetServiceIndexDto? index = JsonSerializer.Deserialize(json, NuGetJsonContext.Default.NuGetServiceIndexDto);

        string? search = FindResource(index?.Resources, "SearchQueryService/3.5.0", "SearchQueryService/3.0.0-rc", "SearchQueryService/3.0.0-beta", "SearchQueryService");
        string? flat = FindResource(index?.Resources, "PackageBaseAddress/3.0.0", "PackageBaseAddress");

        var resolved = new CachedServiceEndpoints(search, flat, DateTimeOffset.UtcNow.AddMinutes(15));
        _serviceIndexCache[key] = resolved;
        return resolved;
    }

    private static string? FindResource(List<NuGetServiceResourceDto>? resources, params string[] preferredTypes)
    {
        if (resources is null)
        {
            return null;
        }

        foreach (string type in preferredTypes)
        {
            NuGetServiceResourceDto? match = resources.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(r.Id)
                && string.Equals(r.Type, type, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match.Id!.Trim();
            }
        }

        return null;
    }

    private async Task<ArchiveLease> EnsureArchiveDownloadedAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken)
    {
        string idLower = packageId.Trim().ToLowerInvariant();
        string verLower = version.Trim().ToLowerInvariant();
        string cacheKey = $"{feed.ServiceIndexUrl.Trim().ToLowerInvariant()}|{idLower}|{verLower}";

        if (TryAcquireExistingLease(cacheKey, out ArchiveLease? existing))
        {
            return existing!;
        }

        SemaphoreSlim gate = _archiveLocks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryAcquireExistingLease(cacheKey, out existing))
            {
                return existing!;
            }

            CachedServiceEndpoints endpoints = await GetServiceEndpointsAsync(feed, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(endpoints.PackageBaseAddress))
            {
                throw new InvalidOperationException($"NuGet v3 service index '{feed.ServiceIndexUrl}' does not advertise PackageBaseAddress.");
            }

            string url = $"{endpoints.PackageBaseAddress.TrimEnd('/')}/{Uri.EscapeDataString(idLower)}/{Uri.EscapeDataString(verLower)}/{Uri.EscapeDataString(idLower)}.{Uri.EscapeDataString(verLower)}.nupkg";

            string dir = Path.Combine(Path.GetTempPath(), "winget-nuget-cache");
            Directory.CreateDirectory(dir);
            string hashKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)))[..16];
            string destPath = Path.Combine(dir, $"{hashKey}.nupkg");
            string tempPath = destPath + $".{Guid.NewGuid():N}.tmp";

            try
            {
                using HttpResponseMessage response = await SendGetAsync(feed, url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using (Stream remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    await remote.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
                }

                File.Move(tempPath, destPath, overwrite: true);
            }
            catch
            {
                try { File.Delete(tempPath); } catch { }
                throw;
            }

            var entry = new CachedArchive(destPath);
            _archiveCache[cacheKey] = entry;
            return entry.AcquireLease();
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryAcquireExistingLease(string cacheKey, out ArchiveLease? lease)
    {
        lease = null;
        if (_archiveCache.TryGetValue(cacheKey, out CachedArchive? cached))
        {
            if (File.Exists(cached.FilePath) && cached.TryAcquireLease(out lease))
            {
                return true;
            }

            _archiveCache.TryRemove(cacheKey, out _);
        }

        return false;
    }

    private async Task<HttpResponseMessage> SendGetAsync(
        NuGetFeedContext feed,
        string url,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        Uri initialUri = new(url, UriKind.Absolute);
        Uri currentUri = initialUri;
        (string? HeaderName, AuthenticationHeaderValue? AuthHeader, string? CustomHeaderValue) auth =
            await ResolveAuthAsync(feed, initialUri, cancellationToken).ConfigureAwait(false);

        for (int redirect = 0; redirect <= MaxRedirects; redirect++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            bool sameHost = string.Equals(currentUri.Host, initialUri.Host, StringComparison.OrdinalIgnoreCase);
            if (sameHost)
            {
                if (auth.AuthHeader is not null)
                {
                    req.Headers.Authorization = auth.AuthHeader;
                }
                else if (!string.IsNullOrWhiteSpace(auth.HeaderName) && !string.IsNullOrWhiteSpace(auth.CustomHeaderValue))
                {
                    req.Headers.TryAddWithoutValidation(auth.HeaderName, auth.CustomHeaderValue);
                }
            }

            HttpResponseMessage resp = await _httpClient.SendAsync(req, completionOption, cancellationToken).ConfigureAwait(false);
            if (IsRedirect(resp.StatusCode) && resp.Headers.Location is not null && redirect < MaxRedirects)
            {
                Uri nextUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(currentUri, resp.Headers.Location);
                resp.Dispose();
                if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Refusing insecure redirect to '{nextUri.Scheme}://' while querying NuGet feed.");
                }

                currentUri = nextUri;
                continue;
            }

            return resp;
        }

        throw new HttpRequestException($"Too many redirects while requesting NuGet feed URL '{url}'.");
    }

    private async Task<(string? HeaderName, AuthenticationHeaderValue? AuthHeader, string? CustomHeaderValue)> ResolveAuthAsync(
        NuGetFeedContext feed,
        Uri requestUri,
        CancellationToken cancellationToken)
    {
        string? token = null;
        if (!string.IsNullOrWhiteSpace(feed.TokenEnvironmentVariable))
        {
            string? envVal = Environment.GetEnvironmentVariable(feed.TokenEnvironmentVariable.Trim());
            if (!string.IsNullOrWhiteSpace(envVal))
            {
                token = envVal.Trim();
            }
        }

        string? username = null;
        if (!string.IsNullOrWhiteSpace(feed.UsernameEnvironmentVariable))
        {
            string? envUser = Environment.GetEnvironmentVariable(feed.UsernameEnvironmentVariable.Trim());
            if (!string.IsNullOrWhiteSpace(envUser))
            {
                username = envUser.Trim();
            }
        }

        if (token is null && feed.UseGhCliAuth && IsGitHubPackagesHost(requestUri.Host))
        {
            token = await _gitHubTokenProvider
                .GetTokenAsync("https://api.github.com/", tokenEnvironmentVariable: null, useGhCliAuth: true, forceRefresh: false, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                username ??= "x-access-token";
            }
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return (null, null, null);
        }

        if (!string.IsNullOrWhiteSpace(feed.ApiKeyHeaderName))
        {
            return (feed.ApiKeyHeaderName.Trim(), null, token);
        }

        if (!string.IsNullOrWhiteSpace(username))
        {
            string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{token}"));
            return (null, new AuthenticationHeaderValue("Basic", basic), null);
        }

        return (null, new AuthenticationHeaderValue("Bearer", token), null);
    }

    private static bool IsGitHubPackagesHost(string host)
        => string.Equals(host, "nuget.pkg.github.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsRedirect(HttpStatusCode code)
        => code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    public void Dispose()
    {
        foreach (CachedArchive item in _archiveCache.Values)
        {
            item.MarkForDeletion();
        }

        foreach (SemaphoreSlim gate in _archiveLocks.Values)
        {
            gate.Dispose();
        }

        _httpClient.Dispose();
        if (_ownsHandler)
        {
            _handler?.Dispose();
        }
    }

    private sealed record CachedServiceEndpoints(
        string? SearchQueryService,
        string? PackageBaseAddress,
        DateTimeOffset ExpiresAtUtc);

    private sealed class CachedArchive(string filePath)
    {
        private readonly Lock _lock = new();
        private int _refCount;
        private bool _markedForDeletion;

        public string FilePath { get; } = filePath;

        public ArchiveLease AcquireLease()
        {
            lock (_lock)
            {
                _refCount++;
                return new ArchiveLease(this);
            }
        }

        public bool TryAcquireLease(out ArchiveLease? lease)
        {
            lock (_lock)
            {
                if (_markedForDeletion)
                {
                    lease = null;
                    return false;
                }

                _refCount++;
                lease = new ArchiveLease(this);
                return true;
            }
        }

        public void ReleaseLease()
        {
            bool deleteNow;
            lock (_lock)
            {
                _refCount--;
                deleteNow = _markedForDeletion && _refCount <= 0;
            }

            if (deleteNow)
            {
                TryDeleteFile();
            }
        }

        public void MarkForDeletion()
        {
            bool deleteNow;
            lock (_lock)
            {
                _markedForDeletion = true;
                deleteNow = _refCount <= 0;
            }

            if (deleteNow)
            {
                TryDeleteFile();
            }
        }

        private void TryDeleteFile()
        {
            try { File.Delete(FilePath); } catch { }
        }
    }

    private sealed class ArchiveLease(CachedArchive owner) : IDisposable
    {
        private int _disposed;

        public string FilePath => owner.FilePath;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseLease();
            }
        }
    }

    private sealed class NuGetLeaseOwnedStream(Stream inner, IDisposable lease) : DelegatingStream(inner)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lease.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync().ConfigureAwait(false);
            lease.Dispose();
        }
    }
}
