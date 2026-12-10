using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Ado;

internal sealed class AdoFeedClient : IAdoFeedClient, IDisposable
{
    private readonly IAdoTokenProvider _tokenProvider;
    private readonly ILogger<AdoFeedClient> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHandler;
    private readonly HttpMessageHandler? _handler;
    private readonly ConcurrentDictionary<string, CachedFeedArchive> _archiveCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _archiveLocks = new(StringComparer.Ordinal);

    public AdoFeedClient(
        IAdoTokenProvider tokenProvider,
        ILogger<AdoFeedClient> logger,
        HttpMessageHandler? httpMessageHandler = null)
    {
        _tokenProvider = tokenProvider;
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
    }

    public async Task<IReadOnlyList<FeedPackageSummary>> ListFeedPackagesAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedProtocol protocol,
        string? packageNameQuery,
        int top,
        CancellationToken cancellationToken = default)
    {
        (string feedName, string? viewName) = SplitFeedAndView(feed);
        string feedsBase = BuildFeedsApiBase(org.OrganizationUrl, project);
        var url = new StringBuilder($"{feedsBase}/Feeds/{Uri.EscapeDataString(feedName)}/packages?includeAllVersions=true&$top={Math.Max(1, top)}&api-version=7.1");
        if (!string.IsNullOrWhiteSpace(packageNameQuery))
        {
            url.Append($"&packageNameQuery={Uri.EscapeDataString(packageNameQuery)}");
        }

        if (protocol != FeedProtocol.Auto)
        {
            url.Append($"&protocolType={Uri.EscapeDataString(ToAdoProtocolType(protocol))}");
        }

        using HttpResponseMessage response = await SendAuthenticatedGetAsync(org, url.ToString(), HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParsePackagesResponse(json, protocol, viewName);
    }

    public async Task<IReadOnlyList<FeedPackageVersionInfo>> GetPackageVersionsAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        string feedPackageName,
        FeedProtocol protocol,
        bool includePrerelease,
        bool includeUnlisted,
        int top,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FeedPackageSummary> candidates = await ListFeedPackagesAsync(
            org,
            project,
            feed,
            protocol,
            feedPackageName,
            top: 50,
            cancellationToken).ConfigureAwait(false);

        FeedPackageSummary? matched = candidates.FirstOrDefault(p =>
            string.Equals(p.Name, feedPackageName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.NormalizedName, feedPackageName, StringComparison.OrdinalIgnoreCase));

        if (matched is null)
        {
            return [];
        }

        return matched.Versions
            .Where(v => includeUnlisted || v.IsListed)
            .Where(v => includePrerelease || !IsPrereleaseVersion(matched.Protocol, v.NormalizedVersion))
            .OrderByDescending(v => v.PublishDate ?? DateTimeOffset.MinValue)
            .Take(Math.Max(1, top))
            .ToList();
    }

    public async Task<FeedPackageMetadata?> GetPackageMetadataAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken = default)
    {
        string pkgsBase = BuildPkgsBase(org.OrganizationUrl, project, feed);

        if (versionInfo.Protocol == FeedProtocol.NuGet)
        {
            string idLower = versionInfo.PackageName.ToLowerInvariant();
            string verLower = versionInfo.NormalizedVersion.ToLowerInvariant();
            string nuspecUrl = $"{pkgsBase}/nuget/v3/flat2/{Uri.EscapeDataString(idLower)}/{Uri.EscapeDataString(verLower)}/{Uri.EscapeDataString(idLower)}.nuspec";

            using HttpResponseMessage response = await SendAuthenticatedGetAsync(org, nuspecUrl, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return FeedArchiveHelper.ParseNuspec(xml);
        }

        if (versionInfo.Protocol == FeedProtocol.Npm)
        {
            string regUrl = $"{pkgsBase}/npm/registry/{EscapeNpmPackagePath(versionInfo.PackageName)}";
            using HttpResponseMessage response = await SendAuthenticatedGetAsync(org, regUrl, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("versions", out JsonElement versionsObj)
                    && versionsObj.TryGetProperty(versionInfo.Version, out JsonElement verObj))
                {
                    return FeedArchiveHelper.ParsePackageJson(verObj.GetRawText());
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed parsing npm registry metadata for {Package}@{Version}.", versionInfo.PackageName, versionInfo.Version);
            }
        }

        return null;
    }

    public async Task<IReadOnlyList<FeedArchiveFileEntry>> ListArchiveFilesAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken = default)
    {
        using FeedArchiveLease lease = await GetOrDownloadArchiveAsync(org, project, feed, versionInfo, cancellationToken)
            .ConfigureAwait(false);
        return await FeedArchiveHelper.ListEntriesAsync(lease.ArchivePath, lease.Kind, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<FeedArchiveKind> GetArchiveKindAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken = default)
    {
        if (versionInfo.ArchiveKind.HasValue)
        {
            return versionInfo.ArchiveKind.Value;
        }

        using FeedArchiveLease lease = await GetOrDownloadArchiveAsync(org, project, feed, versionInfo, cancellationToken)
            .ConfigureAwait(false);
        return lease.Kind;
    }

    public async Task<AdoFileStreamResult> OpenPackageArchiveStreamAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken = default)
    {
        FeedArchiveLease lease = await GetOrDownloadArchiveAsync(org, project, feed, versionInfo, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var fs = new FileStream(lease.ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return new AdoFileStreamResult(new LeaseOwnedStream(fs, lease), fs.Length);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public async Task<AdoFileStreamResult> OpenArchiveEntryStreamAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        string entryPath,
        CancellationToken cancellationToken = default)
    {
        FeedArchiveLease lease = await GetOrDownloadArchiveAsync(org, project, feed, versionInfo, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            Stream stream = await FeedArchiveHelper.OpenEntryStreamAsync(
                lease.ArchivePath,
                lease.Kind,
                entryPath,
                lease,
                cancellationToken).ConfigureAwait(false);
            long? len = stream.CanSeek ? stream.Length : null;
            return new AdoFileStreamResult(stream, len);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private async Task<FeedArchiveLease> GetOrDownloadArchiveAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken)
    {
        string token = await _tokenProvider.GetAccessTokenAsync(org.TenantId, cancellationToken).ConfigureAwait(false);
        string tokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..12];
        string key = $"feedarchive|{org.OrganizationUrl}|{org.TenantId}|{tokenHash}|{project ?? ""}|{feed}|{versionInfo.Protocol}|{versionInfo.PackageName}|{versionInfo.NormalizedVersion}";

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_archiveCache.TryGetValue(key, out CachedFeedArchive? cached)
            && cached.ExpiresAt > now
            && File.Exists(cached.ArchivePath)
            && cached.TryAcquireLease(out FeedArchiveLease? fastLease))
        {
            return fastLease;
        }

        SemaphoreSlim gate = _archiveLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_archiveCache.TryGetValue(key, out cached)
                && cached.ExpiresAt > now
                && File.Exists(cached.ArchivePath)
                && cached.TryAcquireLease(out FeedArchiveLease? existingLease))
            {
                return existingLease;
            }

            PruneExpiredArchives(now);
            (string downloadUrl, string hintFileName) = await ResolveDownloadUrlAsync(org, project, feed, versionInfo, cancellationToken)
                .ConfigureAwait(false);
            string tempPath = await DownloadToTempFileAsync(org, downloadUrl, hintFileName, cancellationToken)
                .ConfigureAwait(false);
            FeedArchiveKind kind = versionInfo.ArchiveKind ?? FeedArchiveHelper.DetectArchiveKind(tempPath, hintFileName);

            var created = new CachedFeedArchive(tempPath, kind, now.AddSeconds(60));
            _archiveCache[key] = created;
            if (!created.TryAcquireLease(out FeedArchiveLease? newLease))
            {
                throw new InvalidOperationException("Failed to acquire lease on newly downloaded feed archive.");
            }
            return newLease;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(string DownloadUrl, string HintFileName)> ResolveDownloadUrlAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(versionInfo.DownloadUrl))
        {
            return (versionInfo.DownloadUrl, Path.GetFileName(new Uri(versionInfo.DownloadUrl, UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(versionInfo.DownloadUrl).AbsolutePath : versionInfo.DownloadUrl));
        }

        string pkgsBase = BuildPkgsBase(org.OrganizationUrl, project, feed);

        switch (versionInfo.Protocol)
        {
            case FeedProtocol.NuGet:
            {
                string idLower = versionInfo.PackageName.ToLowerInvariant();
                string verLower = versionInfo.NormalizedVersion.ToLowerInvariant();
                string fileName = $"{idLower}.{verLower}.nupkg";
                return ($"{pkgsBase}/nuget/v3/flat2/{Uri.EscapeDataString(idLower)}/{Uri.EscapeDataString(verLower)}/{Uri.EscapeDataString(fileName)}", fileName);
            }

            case FeedProtocol.Npm:
            {
                string regUrl = $"{pkgsBase}/npm/registry/{EscapeNpmPackagePath(versionInfo.PackageName)}";
                using HttpResponseMessage resp = await SendAuthenticatedGetAsync(org, regUrl, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("versions", out JsonElement versionsObj)
                        && (versionsObj.TryGetProperty(versionInfo.Version, out JsonElement verObj)
                            || versionsObj.TryGetProperty(versionInfo.NormalizedVersion, out verObj))
                        && verObj.TryGetProperty("dist", out JsonElement distObj)
                        && distObj.TryGetProperty("tarball", out JsonElement tarballEl)
                        && tarballEl.GetString() is { Length: > 0 } tarball)
                    {
                        return (tarball, $"{UnscopedNpmName(versionInfo.PackageName)}-{versionInfo.Version}.tgz");
                    }
                }

                string unscoped = UnscopedNpmName(versionInfo.PackageName);
                string fallbackFile = $"{unscoped}-{versionInfo.Version}.tgz";
                return ($"{pkgsBase}/npm/registry/{EscapeNpmPackagePath(versionInfo.PackageName)}/-/{Uri.EscapeDataString(fallbackFile)}", fallbackFile);
            }

            case FeedProtocol.PyPi:
            {
                string normalizedPyPi = Regex.Replace(versionInfo.PackageName.ToLowerInvariant(), @"[-_.]+", "-");
                string simpleUrl = $"{pkgsBase}/pypi/simple/{Uri.EscapeDataString(normalizedPyPi)}/";
                using var req = new HttpRequestMessage(HttpMethod.Get, simpleUrl);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.pypi.simple.v1+json"));
                using HttpResponseMessage resp = await SendAuthenticatedRequestAsync(org, simpleUrl, HttpCompletionOption.ResponseContentRead, acceptHeader: "application/vnd.pypi.simple.v1+json", cancellationToken)
                    .ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("files", out JsonElement filesEl) && filesEl.ValueKind == JsonValueKind.Array)
                {
                    List<(string Filename, string Url)> matches = [];
                    foreach (JsonElement fileEl in filesEl.EnumerateArray())
                    {
                        string? name = fileEl.TryGetProperty("filename", out JsonElement fn) ? fn.GetString() : null;
                        string? url = fileEl.TryGetProperty("url", out JsonElement u) ? u.GetString() : null;
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                        {
                            continue;
                        }

                        if (name.Contains($"-{versionInfo.Version}-", StringComparison.OrdinalIgnoreCase)
                            || name.Contains($"-{versionInfo.Version}.tar.gz", StringComparison.OrdinalIgnoreCase)
                            || name.Contains($"-{versionInfo.NormalizedVersion}-", StringComparison.OrdinalIgnoreCase)
                            || name.Contains($"-{versionInfo.NormalizedVersion}.tar.gz", StringComparison.OrdinalIgnoreCase))
                        {
                            string absolute = Uri.TryCreate(url, UriKind.Absolute, out _) ? url : new Uri(new Uri(simpleUrl), url).ToString();
                            matches.Add((name, absolute));
                        }
                    }

                    (string Filename, string Url) chosen = matches
                        .OrderBy(m => m.Filename.EndsWith(".whl", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                        .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(chosen.Url))
                    {
                        return (chosen.Url, chosen.Filename);
                    }
                }

                throw new FileNotFoundException($"No PyPI distribution file found for '{versionInfo.PackageName}' version '{versionInfo.Version}'.");
            }

            case FeedProtocol.Cargo:
            {
                string fileName = $"{versionInfo.PackageName}-{versionInfo.NormalizedVersion}.crate";
                return ($"{pkgsBase}/cargo/api/v1/crates/{Uri.EscapeDataString(versionInfo.PackageName)}/{Uri.EscapeDataString(versionInfo.NormalizedVersion)}/download", fileName);
            }

            default:
                throw new NotSupportedException($"Azure Artifacts feed protocol '{versionInfo.Protocol}' is not supported.");
        }
    }

    private async Task<string> DownloadToTempFileAsync(
        AdoOrgContext org,
        string downloadUrl,
        string hintFileName,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAuthenticatedGetAsync(
            org,
            downloadUrl,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        string ext = hintFileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            ? ".tar.gz"
            : Path.GetExtension(hintFileName);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".bin";
        }

        string tempPath = Path.Combine(Path.GetTempPath(), $"winget-feed-{Guid.NewGuid():N}{ext}");
        try
        {
            await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using FileStream file = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            return tempPath;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private Task<HttpResponseMessage> SendAuthenticatedGetAsync(
        AdoOrgContext org,
        string url,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
        => SendAuthenticatedRequestAsync(org, url, completionOption, acceptHeader: null, cancellationToken);

    private async Task<HttpResponseMessage> SendAuthenticatedRequestAsync(
        AdoOrgContext org,
        string url,
        HttpCompletionOption completionOption,
        string? acceptHeader,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string token = await _tokenProvider.GetAccessTokenAsync(org.TenantId, cancellationToken).ConfigureAwait(false);
            string currentUrl = url;
            bool sendBearer = true;

            for (int redirectHop = 0; redirectHop < 5; redirectHop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                if (sendBearer && IsAdoHost(currentUrl))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                if (!string.IsNullOrWhiteSpace(acceptHeader))
                {
                    request.Headers.Accept.ParseAdd(acceptHeader);
                }

                HttpResponseMessage response = await _httpClient.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);

                if (attempt == 0 && (response.StatusCode == HttpStatusCode.Unauthorized || IsSignInRedirect(response)))
                {
                    response.Dispose();
                    _logger.LogWarning("Azure Artifacts feed request returned {StatusCode}; refreshing WAM token.", response.StatusCode);
                    _tokenProvider.Invalidate(org.TenantId);
                    goto RetryLoop;
                }

                if (IsRedirect(response.StatusCode) && response.Headers.Location is Uri location)
                {
                    Uri currentUri = new(currentUrl, UriKind.Absolute);
                    Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    bool sameOriginAdo = string.Equals(currentUri.Host, nextUri.Host, StringComparison.OrdinalIgnoreCase) && IsAdoHost(nextUri);
                    // Drop Authorization header when following redirects to external SAS blob hosts (e.g. *.vsblob.vsassets.io).
                    sendBearer = sameOriginAdo;
                    currentUrl = nextUri.ToString();
                    response.Dispose();
                    continue;
                }

                return response;
            }

            throw new HttpRequestException($"Too many redirects accessing Azure Artifacts feed '{url}'.");

        RetryLoop:;
        }

        throw new InvalidOperationException($"Unreachable retry termination accessing Azure Artifacts feed '{url}'.");
    }

    private static IReadOnlyList<FeedPackageSummary> ParsePackagesResponse(
        string json,
        FeedProtocol requestedProtocol,
        string? requiredView)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("value", out JsonElement valueEl) || valueEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<FeedPackageSummary> results = [];
        foreach (JsonElement pkgEl in valueEl.EnumerateArray())
        {
            string? name = pkgEl.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            string normalizedName = pkgEl.TryGetProperty("normalizedName", out JsonElement nnEl) && nnEl.GetString() is { Length: > 0 } nn
                ? nn
                : name.ToLowerInvariant();

            string? protoStr = pkgEl.TryGetProperty("protocolType", out JsonElement ptEl) ? ptEl.GetString() : null;
            if (!TryParseProtocol(protoStr, out FeedProtocol parsedProtocol))
            {
                continue;
            }

            if (requestedProtocol != FeedProtocol.Auto && parsedProtocol != requestedProtocol)
            {
                continue;
            }

            List<FeedPackageVersionInfo> versions = [];
            if (pkgEl.TryGetProperty("versions", out JsonElement versEl) && versEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement verEl in versEl.EnumerateArray())
                {
                    bool isDeleted = verEl.TryGetProperty("isDeleted", out JsonElement delEl) && delEl.ValueKind == JsonValueKind.True;
                    if (isDeleted)
                    {
                        continue;
                    }

                    string? ver = verEl.TryGetProperty("version", out JsonElement vEl) ? vEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(ver))
                    {
                        continue;
                    }

                    string normVer = verEl.TryGetProperty("normalizedVersion", out JsonElement nvEl) && nvEl.GetString() is { Length: > 0 } nv
                        ? nv
                        : ver;
                    bool isListed = !verEl.TryGetProperty("isListed", out JsonElement listedEl) || listedEl.ValueKind != JsonValueKind.False;

                    DateTimeOffset? publishDate = null;
                    if (verEl.TryGetProperty("publishDate", out JsonElement pdEl)
                        && pdEl.GetString() is { Length: > 0 } pdStr
                        && DateTimeOffset.TryParse(pdStr, out DateTimeOffset parsedDate))
                    {
                        publishDate = parsedDate;
                    }

                    List<string> views = [];
                    if (verEl.TryGetProperty("views", out JsonElement viewsEl) && viewsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement vwEl in viewsEl.EnumerateArray())
                        {
                            if (vwEl.TryGetProperty("name", out JsonElement vwName) && vwName.GetString() is { Length: > 0 } vName)
                            {
                                views.Add(vName);
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(requiredView)
                        && !views.Any(vw => string.Equals(vw, requiredView, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    versions.Add(new FeedPackageVersionInfo(
                        name,
                        parsedProtocol,
                        ver,
                        normVer,
                        publishDate,
                        isListed,
                        views));
                }
            }

            if (versions.Count > 0)
            {
                results.Add(new FeedPackageSummary(name, normalizedName, parsedProtocol, versions));
            }
        }

        return results;
    }

    internal static (string FeedName, string? ViewName) SplitFeedAndView(string feed)
    {
        int atIdx = feed.IndexOf('@', StringComparison.Ordinal);
        if (atIdx < 0)
        {
            return (feed.Trim(), null);
        }

        return (feed[..atIdx].Trim(), feed[(atIdx + 1)..].Trim());
    }

    internal static string BuildFeedsApiBase(string organizationUrl, string? project)
    {
        string orgName = ExtractOrganizationName(organizationUrl);
        string projectSegment = string.IsNullOrWhiteSpace(project)
            ? string.Empty
            : $"{Uri.EscapeDataString(project.Trim())}/";
        return $"https://feeds.dev.azure.com/{Uri.EscapeDataString(orgName)}/{projectSegment}_apis/packaging";
    }

    internal static string BuildPkgsBase(string organizationUrl, string? project, string feed)
    {
        string orgName = ExtractOrganizationName(organizationUrl);
        string projectSegment = string.IsNullOrWhiteSpace(project)
            ? string.Empty
            : $"{Uri.EscapeDataString(project.Trim())}/";
        return $"https://pkgs.dev.azure.com/{Uri.EscapeDataString(orgName)}/{projectSegment}_packaging/{Uri.EscapeDataString(feed.Trim())}";
    }

    internal static string ExtractOrganizationName(string organizationUrl)
    {
        var uri = new Uri(organizationUrl, UriKind.Absolute);
        if (uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.Host.Split('.')[0];
        }

        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 0)
        {
            if (string.Equals(segments[0], "DefaultCollection", StringComparison.OrdinalIgnoreCase) && segments.Length > 1)
            {
                return segments[1];
            }

            return segments[0];
        }

        throw new InvalidOperationException($"Unable to extract Azure DevOps organization name from '{organizationUrl}'.");
    }

    private static string EscapeNpmPackagePath(string packageName)
    {
        if (packageName.StartsWith('@') && packageName.Contains('/'))
        {
            string[] parts = packageName.Split('/', 2);
            return $"{Uri.EscapeDataString(parts[0])}/{Uri.EscapeDataString(parts[1])}";
        }

        return Uri.EscapeDataString(packageName);
    }

    private static string UnscopedNpmName(string packageName)
    {
        int slash = packageName.LastIndexOf('/');
        return slash >= 0 ? packageName[(slash + 1)..] : packageName;
    }

    private static bool TryParseProtocol(string? value, out FeedProtocol protocol)
    {
        protocol = value?.ToLowerInvariant() switch
        {
            "nuget" => FeedProtocol.NuGet,
            "npm" => FeedProtocol.Npm,
            "pypi" => FeedProtocol.PyPi,
            "cargo" => FeedProtocol.Cargo,
            _ => FeedProtocol.Auto,
        };
        return protocol != FeedProtocol.Auto;
    }

    private static string ToAdoProtocolType(FeedProtocol protocol) => protocol switch
    {
        FeedProtocol.NuGet => "NuGet",
        FeedProtocol.Npm => "Npm",
        FeedProtocol.PyPi => "PyPi",
        FeedProtocol.Cargo => "Cargo",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
    };

    internal static bool IsPrereleaseVersion(FeedProtocol protocol, string version)
    {
        if (protocol == FeedProtocol.PyPi)
        {
            return Regex.IsMatch(version, @"(?:a|b|rc|dev)\d*", RegexOptions.IgnoreCase);
        }

        string withoutBuild = version.Split('+', 2)[0];
        return withoutBuild.Contains('-', StringComparison.Ordinal);
    }

    private static bool IsAdoHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && IsAdoHost(uri);

    private static bool IsAdoHost(Uri uri)
        => uri.Host.EndsWith(".dev.azure.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsRedirect(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsSignInRedirect(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Found || response.Headers.Location is not Uri loc)
        {
            return false;
        }

        return loc.Host.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase)
            || loc.AbsolutePath.Contains("_signin", StringComparison.OrdinalIgnoreCase);
    }

    private void PruneExpiredArchives(DateTimeOffset now)
    {
        foreach (KeyValuePair<string, CachedFeedArchive> kvp in _archiveCache)
        {
            if (kvp.Value.ExpiresAt <= now && _archiveCache.TryRemove(kvp))
            {
                kvp.Value.MarkEvicted();
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        if (_ownsHandler)
        {
            _handler?.Dispose();
        }

        foreach (CachedFeedArchive cached in _archiveCache.Values)
        {
            cached.MarkEvicted();
        }
        _archiveCache.Clear();
    }

    private sealed class CachedFeedArchive(string archivePath, FeedArchiveKind kind, DateTimeOffset expiresAt)
    {
        private readonly Lock _lock = new();
        private int _activeLeases;
        private bool _evicted;

        public string ArchivePath { get; } = archivePath;
        public FeedArchiveKind Kind { get; } = kind;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public bool TryAcquireLease([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FeedArchiveLease? lease)
        {
            lock (_lock)
            {
                if (_evicted)
                {
                    lease = null;
                    return false;
                }

                _activeLeases++;
                lease = new FeedArchiveLease(this);
                return true;
            }
        }

        public void ReleaseLease()
        {
            bool deleteNow;
            lock (_lock)
            {
                _activeLeases--;
                deleteNow = _evicted && _activeLeases == 0;
            }

            if (deleteNow)
            {
                TryDelete(ArchivePath);
            }
        }

        public void MarkEvicted()
        {
            bool deleteNow;
            lock (_lock)
            {
                _evicted = true;
                deleteNow = _activeLeases == 0;
            }

            if (deleteNow)
            {
                TryDelete(ArchivePath);
            }
        }
    }

    private sealed class FeedArchiveLease(CachedFeedArchive owner) : IDisposable
    {
        private int _disposed;
        public string ArchivePath => owner.ArchivePath;
        public FeedArchiveKind Kind => owner.Kind;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseLease();
            }
        }
    }

    private sealed class LeaseOwnedStream(Stream inner, IDisposable lease) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                lease.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            lease.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
