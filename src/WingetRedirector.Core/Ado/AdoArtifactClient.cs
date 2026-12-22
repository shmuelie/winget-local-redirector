using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Ado;

internal sealed class AdoArtifactClient : IAdoArtifactClient, IDisposable
{
    private readonly IAdoTokenProvider _tokenProvider;
    private readonly ILogger<AdoArtifactClient> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHandler;
    private readonly HttpMessageHandler? _handler;
    private readonly Func<AdoOrgContext, string, int, string, CancellationToken, Task<bool>>? _verifyArtifactAccessAsync;
    private readonly ConcurrentDictionary<string, CachedContainerArchive> _containerCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _containerLocks = new(StringComparer.Ordinal);

    public AdoArtifactClient(
        IAdoTokenProvider tokenProvider,
        ILogger<AdoArtifactClient> logger,
        HttpMessageHandler? downloadHandler = null,
        Func<AdoOrgContext, string, int, string, CancellationToken, Task<bool>>? verifyArtifactAccessAsync = null)
    {
        _tokenProvider = tokenProvider;
        _logger = logger;
        _verifyArtifactAccessAsync = verifyArtifactAccessAsync;

        if (downloadHandler is null)
        {
            _handler = new HttpClientHandler { AllowAutoRedirect = false };
            _httpClient = new HttpClient(_handler, disposeHandler: false);
            _ownsHandler = true;
        }
        else
        {
            _httpClient = new HttpClient(downloadHandler, disposeHandler: false);
            _ownsHandler = false;
        }
    }

    public async Task<IReadOnlyList<AdoBuildInfo>> GetSucceededBuildsAsync(
        AdoOrgContext org,
        AdoBuildQuery query,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = BuildProjectApiBase(org.OrganizationUrl, query.Project);
        List<string> buildResults = query.BuildResults?
            .Distinct()
            .Select(ToAdoResultFilterValue)
            .ToList() ?? [];
        if (buildResults.Count == 0)
        {
            buildResults = ["succeeded"];
        }

        var url = new StringBuilder($"{baseUrl}/_apis/build/builds?definitions={query.DefinitionId}&statusFilter=completed&resultFilter={Uri.EscapeDataString(string.Join(",", buildResults))}&$top={Math.Max(1, query.Top)}&queryOrder=finishTimeDescending&api-version=7.1");
        string? normalizedBranch = NormalizeBranch(query.BranchName);
        if (!string.IsNullOrWhiteSpace(normalizedBranch))
        {
            url.Append($"&branchName={Uri.EscapeDataString(normalizedBranch)}");
        }

        List<string> buildTags = query.BuildTags?
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => tag.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        if (buildTags.Count > 0)
        {
            url.Append($"&tagFilters={Uri.EscapeDataString(string.Join(",", buildTags))}");
        }

        List<string> buildReasons = query.BuildReasons?
            .Distinct()
            .Select(ToAdoReasonFilterValue)
            .ToList() ?? [];
        if (buildReasons.Count > 0)
        {
            url.Append($"&reasonFilter={Uri.EscapeDataString(string.Join(",", buildReasons))}");
        }

        if (!string.IsNullOrWhiteSpace(query.BuildNumberPattern))
        {
            string trimmedPattern = query.BuildNumberPattern.Trim();
            if (IsAdoServerSideBuildNumberPattern(trimmedPattern))
            {
                url.Append($"&buildNumber={Uri.EscapeDataString(trimmedPattern)}");
            }
        }

        using HttpResponseMessage response = await SendAuthenticatedGetAsync(
            org,
            url.ToString(),
            HttpCompletionOption.ResponseContentRead,
            acceptHeader: "application/json",
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        AdoBuildsResponse? parsed = await response.Content
            .ReadFromJsonAsync(AdoJsonContext.Default.AdoBuildsResponse, cancellationToken)
            .ConfigureAwait(false);

        return parsed?.Value?
            .Select(b => new AdoBuildInfo(b.Id, b.BuildNumber ?? b.Id.ToString(), b.FinishTime, b.SourceBranch))
            .ToList() ?? [];
    }

    public async Task<IReadOnlyList<AdoTimelineRecord>> GetBuildTimelineAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = BuildProjectApiBase(org.OrganizationUrl, project);
        string url = $"{baseUrl}/_apis/build/builds/{buildId}/timeline?api-version=7.1";

        using HttpResponseMessage response = await SendAuthenticatedGetAsync(
            org,
            url,
            HttpCompletionOption.ResponseContentRead,
            acceptHeader: "application/json",
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        AdoTimelineResponse? parsed = await response.Content
            .ReadFromJsonAsync(AdoJsonContext.Default.AdoTimelineResponse, cancellationToken)
            .ConfigureAwait(false);

        return parsed?.Records?
            .Select(r => new AdoTimelineRecord(r.Id, r.Type, r.Identifier, r.Name, r.State, r.Result))
            .ToList() ?? [];
    }

    public async Task<AdoArtifactDescriptor?> GetArtifactAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        string artifactName,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = BuildProjectApiBase(org.OrganizationUrl, project);
        string url = $"{baseUrl}/_apis/build/builds/{buildId}/artifacts?artifactName={Uri.EscapeDataString(artifactName)}&api-version=7.1";

        using HttpResponseMessage response = await SendAuthenticatedGetAsync(
            org,
            url,
            HttpCompletionOption.ResponseContentRead,
            acceptHeader: "application/json",
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        AdoArtifactDto? artifact = await response.Content
            .ReadFromJsonAsync(AdoJsonContext.Default.AdoArtifactDto, cancellationToken)
            .ConfigureAwait(false);

        if (artifact is null || string.IsNullOrWhiteSpace(artifact.Name))
        {
            return null;
        }

        return new AdoArtifactDescriptor(
            artifact.Name,
            artifact.Resource?.Type,
            artifact.Resource?.Data,
            artifact.Resource?.DownloadUrl);
    }

    public async Task<IReadOnlyList<AdoArtifactDescriptor>> ListArtifactsAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = BuildProjectApiBase(org.OrganizationUrl, project);
        string url = $"{baseUrl}/_apis/build/builds/{buildId}/artifacts?api-version=7.1";

        using HttpResponseMessage response = await SendAuthenticatedGetAsync(
            org,
            url,
            HttpCompletionOption.ResponseContentRead,
            acceptHeader: "application/json",
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        AdoArtifactsListResponse? parsed = await response.Content
            .ReadFromJsonAsync(AdoJsonContext.Default.AdoArtifactsListResponse, cancellationToken)
            .ConfigureAwait(false);

        return parsed?.Value?
            .Where(a => !string.IsNullOrWhiteSpace(a.Name)
                && !string.Equals(a.Resource?.Type, "SymbolRequest", StringComparison.OrdinalIgnoreCase))
            .Select(a => new AdoArtifactDescriptor(
                a.Name!,
                a.Resource?.Type,
                a.Resource?.Data,
                a.Resource?.DownloadUrl))
            .ToList() ?? [];
    }

    public async Task<IReadOnlyList<AdoArtifactFileEntry>> ListArtifactFilesAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        AdoArtifactDescriptor artifact,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(artifact.FileId) &&
            !string.Equals(artifact.Type, "Container", StringComparison.OrdinalIgnoreCase))
        {
            string baseUrl = BuildProjectApiBase(org.OrganizationUrl, project);
            string url = $"{baseUrl}/_apis/build/builds/{buildId}/artifacts?artifactName={Uri.EscapeDataString(artifact.Name)}&fileId={Uri.EscapeDataString(artifact.FileId)}&fileName=&api-version=7.1";

            using HttpResponseMessage response = await SendAuthenticatedGetAsync(
                org,
                url,
                HttpCompletionOption.ResponseContentRead,
                acceptHeader: "application/json",
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            AdoBuildArtifactFilesResponse? parsed = await response.Content
                .ReadFromJsonAsync(AdoJsonContext.Default.AdoBuildArtifactFilesResponse, cancellationToken)
                .ConfigureAwait(false);

            return parsed?.Items?
                .Where(f => !string.IsNullOrWhiteSpace(f.Path))
                .Select(f => new AdoArtifactFileEntry(NormalizeArtifactPath(f.Path!), f.Blob?.Id, f.Blob?.Size))
                .ToList() ?? [];
        }

        // Classic Container artifacts do not expose a PipelineArtifact fileId manifest; share a short-lived leased zip.
        if (!string.IsNullOrWhiteSpace(artifact.DownloadUrl))
        {
            using ContainerArchiveLease lease = await GetOrDownloadContainerArchiveAsync(org, project, buildId, artifact, cancellationToken).ConfigureAwait(false);
            using ZipArchive archive = ZipFile.OpenRead(lease.ZipPath);
            return archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .Select(e => new AdoArtifactFileEntry(NormalizeArtifactPath(e.FullName), null, e.Length))
                .ToList();
        }

        return [];
    }

    public async Task<AdoFileStreamResult> OpenArtifactFileStreamAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        AdoArtifactDescriptor artifact,
        AdoArtifactFileEntry file,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(artifact.FileId) &&
            !string.Equals(artifact.Type, "Container", StringComparison.OrdinalIgnoreCase))
        {
            string baseUrl = BuildProjectApiBase(org.OrganizationUrl, project);
            string fileId = file.BlobId ?? artifact.FileId!;
            string url = $"{baseUrl}/_apis/build/builds/{buildId}/artifacts?artifactName={Uri.EscapeDataString(artifact.Name)}&fileId={Uri.EscapeDataString(fileId)}&fileName={Uri.EscapeDataString(file.Path)}&api-version=7.1";

            HttpResponseMessage response = await SendAuthenticatedGetAsync(
                org,
                url,
                HttpCompletionOption.ResponseHeadersRead,
                acceptHeader: "application/octet-stream",
                cancellationToken).ConfigureAwait(false);

            try
            {
                response.EnsureSuccessStatusCode();
                long? length = response.Content.Headers.ContentLength ?? file.Size;
                Stream rawStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

                if (response.Content.Headers.ContentEncoding.Contains("gzip", StringComparer.OrdinalIgnoreCase))
                {
                    Stream decompressed = new GZipStream(rawStream, CompressionMode.Decompress);
                    return new AdoFileStreamResult(new ResponseOwnedStream(decompressed, response), null);
                }

                return new AdoFileStreamResult(new ResponseOwnedStream(rawStream, response), length);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        if (!string.IsNullOrWhiteSpace(artifact.DownloadUrl))
        {
            ContainerArchiveLease lease = await GetOrDownloadContainerArchiveAsync(org, project, buildId, artifact, cancellationToken).ConfigureAwait(false);
            ZipArchive? archive = null;
            try
            {
                archive = ZipFile.OpenRead(lease.ZipPath);
                string normalizedTarget = file.Path.TrimStart('/');
                ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), normalizedTarget, StringComparison.OrdinalIgnoreCase));

                if (entry is null)
                {
                    throw new FileNotFoundException($"File '{file.Path}' not found in artifact '{artifact.Name}' of build {buildId}.");
                }

                Stream entryStream = entry.Open();
                return new AdoFileStreamResult(new ZipArchiveOwnedStream(entryStream, archive, lease), entry.Length);
            }
            catch
            {
                archive?.Dispose();
                lease.Dispose();
                throw;
            }
        }

        throw new InvalidOperationException($"Artifact '{artifact.Name}' of build {buildId} has neither a FileId nor a DownloadUrl.");
    }

    private async Task<ContainerArchiveLease> GetOrDownloadContainerArchiveAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        AdoArtifactDescriptor artifact,
        CancellationToken cancellationToken)
    {
        string token = await _tokenProvider.GetAccessTokenAsync(org.TenantId, cancellationToken).ConfigureAwait(false);
        string tokenKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..12];
        string key = $"container|{org.OrganizationUrl}|{org.TenantId}|{tokenKey}|{project}|{buildId}|{artifact.Name}";

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_containerCache.TryGetValue(key, out CachedContainerArchive? cached)
            && cached.ExpiresAt > now
            && File.Exists(cached.ZipPath))
        {
            await VerifyArtifactAccessAsync(org, project, buildId, artifact.Name, cancellationToken).ConfigureAwait(false);
            if (cached.TryAcquireLease(out ContainerArchiveLease? fastLease))
            {
                return fastLease;
            }
        }

        SemaphoreSlim gate = _containerLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_containerCache.TryGetValue(key, out cached)
                && cached.ExpiresAt > now
                && File.Exists(cached.ZipPath))
            {
                await VerifyArtifactAccessAsync(org, project, buildId, artifact.Name, cancellationToken).ConfigureAwait(false);
                if (cached.TryAcquireLease(out ContainerArchiveLease? existingLease))
                {
                    return existingLease;
                }
            }

            PruneExpiredContainers(now);
            string zipPath = await DownloadArchiveToTempAsync(org, artifact.DownloadUrl!, cancellationToken).ConfigureAwait(false);
            var created = new CachedContainerArchive(zipPath, now.AddSeconds(60));
            _containerCache[key] = created;
            if (!created.TryAcquireLease(out ContainerArchiveLease? newLease))
            {
                throw new InvalidOperationException("Failed to acquire lease on newly downloaded container archive.");
            }
            return newLease;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task VerifyArtifactAccessAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        string artifactName,
        CancellationToken cancellationToken)
    {
        bool allowed = _verifyArtifactAccessAsync is not null
            ? await _verifyArtifactAccessAsync(org, project, buildId, artifactName, cancellationToken).ConfigureAwait(false)
            : await GetArtifactAsync(org, project, buildId, artifactName, cancellationToken).ConfigureAwait(false) is not null;

        if (!allowed)
        {
            throw new FileNotFoundException($"Artifact '{artifactName}' of build {buildId} is no longer accessible.");
        }
    }

    private async Task<string> DownloadArchiveToTempAsync(AdoOrgContext org, string downloadUrl, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAuthenticatedGetAsync(
            org,
            downloadUrl,
            HttpCompletionOption.ResponseHeadersRead,
            acceptHeader: null,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        string zipPath = Path.Combine(Path.GetTempPath(), $"winget-redirector-{Guid.NewGuid():N}.zip");
        try
        {
            await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using FileStream file = new(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            return zipPath;
        }
        catch
        {
            TryDelete(zipPath);
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendAuthenticatedGetAsync(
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
                    _logger.LogWarning("ADO request returned {StatusCode} for {Org}; refreshing WAM token.", response.StatusCode, org.OrganizationUrl);
                    _tokenProvider.Invalidate(org.TenantId);
                    goto RetryLoop;
                }

                if (IsRedirect(response.StatusCode) && response.Headers.Location is Uri location)
                {
                    Uri currentUri = new(currentUrl, UriKind.Absolute);
                    Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    // Drop Authorization header when following cross-host redirects to SAS blob storage.
                    sendBearer = string.Equals(currentUri.Host, nextUri.Host, StringComparison.OrdinalIgnoreCase) && IsAdoHost(nextUri);
                    currentUrl = nextUri.ToString();
                    response.Dispose();
                    continue;
                }

                return response;
            }

            throw new HttpRequestException($"Too many redirects accessing Azure DevOps URL '{url}'.");

        RetryLoop:;
        }

        throw new InvalidOperationException($"Unreachable retry termination for {org.OrganizationUrl}.");
    }

    private void PruneExpiredContainers(DateTimeOffset now)
    {
        foreach (KeyValuePair<string, CachedContainerArchive> kvp in _containerCache)
        {
            if (kvp.Value.ExpiresAt <= now && _containerCache.TryRemove(kvp))
            {
                kvp.Value.MarkEvicted();
            }
        }
    }

    private static string BuildProjectApiBase(string organizationUrl, string project)
        => $"{organizationUrl.TrimEnd('/')}/{Uri.EscapeDataString(project.Trim())}";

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

    private static string? NormalizeBranch(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return null;
        }

        return branch.StartsWith("refs/", StringComparison.OrdinalIgnoreCase) ? branch : $"refs/heads/{branch}";
    }

    private static bool IsAdoServerSideBuildNumberPattern(string pattern)
    {
        if (pattern.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        int starIndex = pattern.IndexOf('*', StringComparison.Ordinal);
        return starIndex < 0 || starIndex == pattern.Length - 1;
    }

    private static string ToAdoReasonFilterValue(AdoBuildReason reason)
        => reason switch
        {
            AdoBuildReason.IndividualCI => "individualCI",
            AdoBuildReason.BatchedCI => "batchedCI",
            AdoBuildReason.PullRequest => "pullRequest",
            AdoBuildReason.BuildCompletion => "buildCompletion",
            AdoBuildReason.ResourceTrigger => "resourceTrigger",
            AdoBuildReason.ValidateShelveset => "validateShelveset",
            AdoBuildReason.CheckInShelveset => "checkInShelveset",
            _ => char.ToLowerInvariant(reason.ToString()[0]) + reason.ToString()[1..],
        };

    private static string ToAdoResultFilterValue(AdoBuildResult result)
        => result switch
        {
            AdoBuildResult.PartiallySucceeded => "partiallySucceeded",
            _ => char.ToLowerInvariant(result.ToString()[0]) + result.ToString()[1..],
        };

    private static string NormalizeArtifactPath(string path)
    {
        string normalized = path.Replace('\\', '/');
        return normalized.StartsWith('/') ? normalized : "/" + normalized;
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

        foreach (CachedContainerArchive cached in _containerCache.Values)
        {
            cached.MarkEvicted();
        }
        _containerCache.Clear();
    }

    private sealed class CachedContainerArchive(string zipPath, DateTimeOffset expiresAt)
    {
        private readonly Lock _lock = new();
        private int _activeLeases;
        private bool _evicted;

        public string ZipPath { get; } = zipPath;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public bool TryAcquireLease([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ContainerArchiveLease? lease)
        {
            lock (_lock)
            {
                if (_evicted)
                {
                    lease = null;
                    return false;
                }

                _activeLeases++;
                lease = new ContainerArchiveLease(this);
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
                TryDelete(ZipPath);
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
                TryDelete(ZipPath);
            }
        }
    }

    private sealed class ContainerArchiveLease(CachedContainerArchive owner) : IDisposable
    {
        private int _disposed;
        public string ZipPath => owner.ZipPath;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseLease();
            }
        }
    }

    private sealed class ResponseOwnedStream(Stream innerStream, HttpResponseMessage response) : DelegatingStream(innerStream)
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

    private sealed class ZipArchiveOwnedStream(Stream innerStream, ZipArchive archive, ContainerArchiveLease lease) : DelegatingStream(innerStream)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                archive.Dispose();
                lease.Dispose();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync().ConfigureAwait(false);
            archive.Dispose();
            lease.Dispose();
        }
    }
}
