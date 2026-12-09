using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.OAuth;
using Microsoft.VisualStudio.Services.WebApi;

namespace WingetRedirector.Core.Ado;

internal sealed class AdoArtifactClient(
    IAdoTokenProvider tokenProvider,
    ILogger<AdoArtifactClient> logger,
    HttpMessageHandler? downloadHandler = null,
    Func<AdoOrgContext, string, int, string, CancellationToken, Task<bool>>? verifyArtifactAccessAsync = null) : IAdoArtifactClient, IDisposable
{
    private readonly HttpClient _downloadClient = downloadHandler is null ? new HttpClient() : new HttpClient(downloadHandler, disposeHandler: false);
    private readonly ConcurrentDictionary<string, CachedContainerArchive> _containerCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _containerLocks = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<AdoBuildInfo>> GetSucceededBuildsAsync(
        AdoOrgContext org,
        string project,
        int definitionId,
        string? branchName,
        int top,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWithRefreshAsync(org, async (client, ct) =>
        {
            List<Build> builds = await client.GetBuildsAsync(
                project: project,
                definitions: [definitionId],
                branchName: NormalizeBranch(branchName),
                resultFilter: BuildResult.Succeeded,
                top: top,
                queryOrder: BuildQueryOrder.FinishTimeDescending,
                cancellationToken: ct).ConfigureAwait(false);

            return builds
                .Select(b => new AdoBuildInfo(b.Id, b.BuildNumber, b.FinishTime, b.SourceBranch))
                .ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AdoArtifactDescriptor?> GetArtifactAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        string artifactName,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWithRefreshAsync(org, async (client, ct) =>
        {
            try
            {
                BuildArtifact artifact = await client.GetArtifactAsync(project, buildId, artifactName, cancellationToken: ct)
                    .ConfigureAwait(false);
                if (artifact is null)
                {
                    return null;
                }

                return new AdoArtifactDescriptor(
                    artifact.Name,
                    artifact.Resource?.Type,
                    artifact.Resource?.Data,
                    artifact.Resource?.DownloadUrl);
            }
            catch (ArtifactNotFoundException)
            {
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AdoArtifactDescriptor>> ListArtifactsAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWithRefreshAsync(org, async (client, ct) =>
        {
            List<BuildArtifact> artifacts = await client.GetArtifactsAsync(project, buildId, cancellationToken: ct)
                .ConfigureAwait(false);

            return artifacts
                .Where(a => !string.Equals(a.Resource?.Type, "SymbolRequest", StringComparison.OrdinalIgnoreCase))
                .Select(a => new AdoArtifactDescriptor(
                    a.Name,
                    a.Resource?.Type,
                    a.Resource?.Data,
                    a.Resource?.DownloadUrl))
                .ToList();
        }, cancellationToken).ConfigureAwait(false);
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
            return await ExecuteWithRefreshAsync(org, async (client, ct) =>
            {
                List<BuildArtifactFile> files = await client.GetFilesAsync(project, buildId, artifact.Name, artifact.FileId!, ct)
                    .ConfigureAwait(false);
                return files
                    .Where(f => !string.IsNullOrWhiteSpace(f.Path))
                    .Select(f => new AdoArtifactFileEntry(NormalizeArtifactPath(f.Path!), f.Blob?.Id, f.Blob?.Size))
                    .ToList();
            }, cancellationToken).ConfigureAwait(false);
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
            return await ExecuteWithRefreshAsync(org, async (client, ct) =>
            {
                (Stream stream, long? contentLength) = await client.GetFileStreamAsync(
                    project,
                    buildId,
                    artifact.Name,
                    file.BlobId ?? artifact.FileId!,
                    file.Path,
                    ct).ConfigureAwait(false);

                return new AdoFileStreamResult(stream, contentLength ?? file.Size);
            }, cancellationToken).ConfigureAwait(false);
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
        string token = await tokenProvider.GetAccessTokenAsync(org.TenantId, cancellationToken).ConfigureAwait(false);
        string tokenKey = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..12];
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
        bool allowed = verifyArtifactAccessAsync is not null
            ? await verifyArtifactAccessAsync(org, project, buildId, artifactName, cancellationToken).ConfigureAwait(false)
            : await GetArtifactAsync(org, project, buildId, artifactName, cancellationToken).ConfigureAwait(false) is not null;

        if (!allowed)
        {
            throw new FileNotFoundException($"Artifact '{artifactName}' of build {buildId} is no longer accessible.");
        }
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

    private async Task<T> ExecuteWithRefreshAsync<T>(
        AdoOrgContext org,
        Func<ExtendedBuildHttpClient, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string token = await tokenProvider.GetAccessTokenAsync(org.TenantId, cancellationToken).ConfigureAwait(false);
            using var connection = new VssConnection(new Uri(org.OrganizationUrl), new VssOAuthAccessTokenCredential(token));
            using ExtendedBuildHttpClient client = await connection.GetClientAsync<ExtendedBuildHttpClient>(cancellationToken).ConfigureAwait(false);

            try
            {
                return await action(client, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt == 0 && IsAuthFailure(ex))
            {
                logger.LogWarning(ex, "ADO request failed with auth error for {Org}; refreshing WAM token.", org.OrganizationUrl);
                tokenProvider.Invalidate(org.TenantId);
            }
        }

        throw new InvalidOperationException($"Unreachable retry termination for {org.OrganizationUrl}.");
    }

    private async Task<string> DownloadArchiveToTempAsync(AdoOrgContext org, string downloadUrl, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string token = await tokenProvider.GetAccessTokenAsync(org.TenantId, cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using HttpResponseMessage response = await _downloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (attempt == 0 && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Found)
            {
                logger.LogWarning("Container archive download returned {StatusCode} for {Org}; refreshing WAM token.", response.StatusCode, org.OrganizationUrl);
                tokenProvider.Invalidate(org.TenantId);
                continue;
            }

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

        throw new InvalidOperationException($"Unreachable retry termination downloading container archive from {org.OrganizationUrl}.");
    }

    public void Dispose()
    {
        _downloadClient.Dispose();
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

    private static bool IsAuthFailure(Exception ex)
        => ex is VssUnauthorizedException
            || (ex is VssServiceResponseException resp && resp.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Found)
            || (ex is HttpRequestException http && http.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Found);

    private static string? NormalizeBranch(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return null;
        }

        return branch.StartsWith("refs/", StringComparison.OrdinalIgnoreCase) ? branch : $"refs/heads/{branch}";
    }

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
