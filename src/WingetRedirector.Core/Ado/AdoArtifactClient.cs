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
    HttpMessageHandler? downloadHandler = null) : IAdoArtifactClient, IDisposable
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

        // Classic Container artifacts do not expose a PipelineArtifact fileId manifest; share a short-lived temp zip.
        if (!string.IsNullOrWhiteSpace(artifact.DownloadUrl))
        {
            string zipPath = await GetOrDownloadContainerArchiveAsync(org, project, buildId, artifact, cancellationToken).ConfigureAwait(false);
            using ZipArchive archive = ZipFile.OpenRead(zipPath);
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
            string zipPath = await GetOrDownloadContainerArchiveAsync(org, project, buildId, artifact, cancellationToken).ConfigureAwait(false);
            ZipArchive archive = ZipFile.OpenRead(zipPath);
            string normalizedTarget = file.Path.TrimStart('/');
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), normalizedTarget, StringComparison.OrdinalIgnoreCase));

            if (entry is null)
            {
                archive.Dispose();
                throw new FileNotFoundException($"File '{file.Path}' not found in artifact '{artifact.Name}' of build {buildId}.");
            }

            Stream entryStream = entry.Open();
            return new AdoFileStreamResult(new ZipArchiveOwnedStream(entryStream, archive), entry.Length);
        }

        throw new InvalidOperationException($"Artifact '{artifact.Name}' of build {buildId} has neither a FileId nor a DownloadUrl.");
    }

    private async Task<string> GetOrDownloadContainerArchiveAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        AdoArtifactDescriptor artifact,
        CancellationToken cancellationToken)
    {
        string key = $"container|{org.OrganizationUrl}|{project}|{buildId}|{artifact.Name}";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_containerCache.TryGetValue(key, out CachedContainerArchive? cached)
            && cached.ExpiresAt > now
            && File.Exists(cached.ZipPath))
        {
            return cached.ZipPath;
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
                return cached.ZipPath;
            }

            PruneExpiredContainers(now);
            string zipPath = await DownloadArchiveToTempAsync(org, artifact.DownloadUrl!, cancellationToken).ConfigureAwait(false);
            _containerCache[key] = new CachedContainerArchive(zipPath, now.AddSeconds(60));
            return zipPath;
        }
        finally
        {
            gate.Release();
        }
    }

    private void PruneExpiredContainers(DateTimeOffset now)
    {
        foreach (KeyValuePair<string, CachedContainerArchive> kvp in _containerCache)
        {
            if (kvp.Value.ExpiresAt <= now && _containerCache.TryRemove(kvp.Key, out CachedContainerArchive? removed))
            {
                TryDelete(removed.ZipPath);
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
        string token = await tokenProvider.GetAccessTokenAsync(org.TenantId, cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using HttpResponseMessage response = await _downloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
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

    public void Dispose()
    {
        _downloadClient.Dispose();
        foreach (CachedContainerArchive cached in _containerCache.Values)
        {
            TryDelete(cached.ZipPath);
        }
        _containerCache.Clear();
    }

    private sealed record CachedContainerArchive(string ZipPath, DateTimeOffset ExpiresAt);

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

    private sealed class ZipArchiveOwnedStream(Stream innerStream, ZipArchive archive) : DelegatingStream(innerStream)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                archive.Dispose();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync().ConfigureAwait(false);
            archive.Dispose();
        }
    }
}
