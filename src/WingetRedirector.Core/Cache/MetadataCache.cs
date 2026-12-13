using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.GitHub;
using WingetRedirector.Core.Inspection;

namespace WingetRedirector.Core.Cache;

public interface IMetadataCache
{
    Task<T> GetOrCreateArtifactMetadataAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default) where T : class;

    bool TryGetInspectedMetadata(string key, out InspectedArtifactMetadata? metadata);

    IReadOnlyList<InspectedArtifactMetadata> GetInspectedForPackage(string organizationUrl, string project, int definitionId, string packageIdentifier);

    IReadOnlyList<InspectedArtifactMetadata> GetInspectedForPrefix(string keyPrefix);

    Task<InspectedArtifactMetadata> GetOrComputeInspectedMetadataAsync(
        string key,
        Func<CancellationToken, Task<InspectedArtifactMetadata>> factory,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AdoBuildInfo>> GetOrFetchBuildsAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<AdoBuildInfo>>> factory,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AdoArtifactFileEntry>> GetOrListArtifactFilesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<AdoArtifactFileEntry>>> factory,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FeedPackageSummary>> GetOrFetchFeedPackagesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<FeedPackageSummary>>> factory,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FeedPackageVersionInfo>> GetOrFetchFeedVersionsAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<FeedPackageVersionInfo>>> factory,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FeedArchiveFileEntry>> GetOrListFeedArchiveFilesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<FeedArchiveFileEntry>>> factory,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GitHubReleaseInfo>> GetOrFetchGitHubReleasesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<GitHubReleaseInfo>>> factory,
        CancellationToken cancellationToken = default);

    int InspectedEntryCount { get; }

    void InvalidateDiscoveryCache();

    void Clear();
}

internal sealed class JsonFileMetadataCache : IMetadataCache
{
    private readonly IOptionsMonitor<RedirectorOptions> _options;
    private readonly ILogger<JsonFileMetadataCache> _logger;
    private readonly ConcurrentDictionary<string, InspectedEntry> _inspected = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimedCacheEntry<IReadOnlyList<AdoBuildInfo>>> _builds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimedCacheEntry<IReadOnlyList<AdoArtifactFileEntry>>> _artifactFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimedCacheEntry<IReadOnlyList<FeedPackageSummary>>> _feedPackages = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimedCacheEntry<IReadOnlyList<FeedPackageVersionInfo>>> _feedVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimedCacheEntry<IReadOnlyList<FeedArchiveFileEntry>>> _feedArchiveFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimedCacheEntry<IReadOnlyList<GitHubReleaseInfo>>> _githubReleases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _ephemeral = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _inFlight = new(StringComparer.Ordinal);
    private readonly Lock _stateLock = new();
    private readonly Lock _persistenceLock = new();
    private long _discoveryGeneration;

    public JsonFileMetadataCache(
        IOptionsMonitor<RedirectorOptions> options,
        ILogger<JsonFileMetadataCache> logger)
    {
        _options = options;
        _logger = logger;
        LoadFromDisk();
    }

    public int InspectedEntryCount => _inspected.Count;

    public bool TryGetInspectedMetadata(string key, out InspectedArtifactMetadata? metadata)
    {
        if (_inspected.TryGetValue(key, out InspectedEntry? entry))
        {
            entry.Touch();
            metadata = entry.Metadata;
            return true;
        }

        metadata = null;
        return false;
    }

    public IReadOnlyList<InspectedArtifactMetadata> GetInspectedForPackage(string organizationUrl, string project, int definitionId, string packageIdentifier)
        => GetInspectedForPrefix($"inspect|{organizationUrl}|{project}|{definitionId}|{packageIdentifier}|");

    public IReadOnlyList<InspectedArtifactMetadata> GetInspectedForPrefix(string keyPrefix)
        => _inspected
            .Where(kvp => kvp.Key.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(kvp => kvp.Value.Metadata)
            .ToList();

    public Task<InspectedArtifactMetadata> GetOrComputeInspectedMetadataAsync(
        string key,
        Func<CancellationToken, Task<InspectedArtifactMetadata>> factory,
        CancellationToken cancellationToken = default)
    {
        if (_inspected.TryGetValue(key, out InspectedEntry? existing))
        {
            existing.Touch();
            return Task.FromResult(existing.Metadata);
        }

        return CoalesceAsync(
            "inspected:" + key,
            async () =>
            {
                if (_inspected.TryGetValue(key, out InspectedEntry? cached))
                {
                    cached.Touch();
                    return cached.Metadata;
                }

                InspectedArtifactMetadata created = await factory(cancellationToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    _inspected[key] = new InspectedEntry(created);
                    PruneInspectedEntries();
                }
                SaveToDisk();
                return created;
            },
            cancellationToken);
    }

    public Task<T> GetOrCreateArtifactMetadataAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default) where T : class
    {
        long generation;
        lock (_stateLock)
        {
            if (_ephemeral.TryGetValue(key, out object? existing) && existing is T typed)
            {
                return Task.FromResult(typed);
            }
            generation = _discoveryGeneration;
        }

        return CoalesceAsync(
            $"ephemeral:{generation}:{key}",
            async () =>
            {
                lock (_stateLock)
                {
                    if (_discoveryGeneration == generation && _ephemeral.TryGetValue(key, out object? existing) && existing is T typedAgain)
                    {
                        return typedAgain;
                    }
                }

                T created = await factory(cancellationToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (_discoveryGeneration == generation)
                    {
                        _ephemeral[key] = created;
                    }
                }
                return created;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<AdoBuildInfo>> GetOrFetchBuildsAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<AdoBuildInfo>>> factory,
        CancellationToken cancellationToken = default)
        => GetOrFetchTimedAsync(_builds, "builds", key, factory, cancellationToken);

    public Task<IReadOnlyList<AdoArtifactFileEntry>> GetOrListArtifactFilesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<AdoArtifactFileEntry>>> factory,
        CancellationToken cancellationToken = default)
        => GetOrFetchTimedAsync(_artifactFiles, "files", key, factory, cancellationToken);

    public Task<IReadOnlyList<FeedPackageSummary>> GetOrFetchFeedPackagesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<FeedPackageSummary>>> factory,
        CancellationToken cancellationToken = default)
        => GetOrFetchTimedAsync(_feedPackages, "feed-pkgs", key, factory, cancellationToken);

    public Task<IReadOnlyList<FeedPackageVersionInfo>> GetOrFetchFeedVersionsAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<FeedPackageVersionInfo>>> factory,
        CancellationToken cancellationToken = default)
        => GetOrFetchTimedAsync(_feedVersions, "feed-vers", key, factory, cancellationToken);

    public Task<IReadOnlyList<FeedArchiveFileEntry>> GetOrListFeedArchiveFilesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<FeedArchiveFileEntry>>> factory,
        CancellationToken cancellationToken = default)
        => GetOrFetchTimedAsync(_feedArchiveFiles, "feed-files", key, factory, cancellationToken);

    public Task<IReadOnlyList<GitHubReleaseInfo>> GetOrFetchGitHubReleasesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<GitHubReleaseInfo>>> factory,
        CancellationToken cancellationToken = default)
        => GetOrFetchTimedAsync(_githubReleases, "gh-releases", key, factory, cancellationToken);

    public void InvalidateDiscoveryCache()
    {
        lock (_stateLock)
        {
            _discoveryGeneration++;
            _builds.Clear();
            _artifactFiles.Clear();
            _feedPackages.Clear();
            _feedVersions.Clear();
            _feedArchiveFiles.Clear();
            _githubReleases.Clear();
            _ephemeral.Clear();
        }
    }

    public void Clear()
    {
        lock (_stateLock)
        {
            _inspected.Clear();
            _discoveryGeneration++;
            _builds.Clear();
            _artifactFiles.Clear();
            _feedPackages.Clear();
            _feedVersions.Clear();
            _feedArchiveFiles.Clear();
            _githubReleases.Clear();
            _ephemeral.Clear();
        }

        lock (_persistenceLock)
        {
            string path = _options.CurrentValue.MetadataCachePath;
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to delete metadata cache file at {Path}.", path);
            }
        }
    }

    private async Task<T> CoalesceAsync<T>(
        string flightKey,
        Func<Task<T>> operation,
        CancellationToken cancellationToken)
    {
        var lazy = (Lazy<Task<T>>)_inFlight.GetOrAdd(
            flightKey,
            _ => new Lazy<Task<T>>(operation, LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, object>(flightKey, lazy));
        }
    }

    private void PruneInspectedEntries()
    {
        int maxEntries = Math.Max(1, _options.CurrentValue.MaxInspectedCacheEntries);
        int excess = _inspected.Count - maxEntries;
        if (excess <= 0)
        {
            return;
        }

        foreach (string key in _inspected
            .OrderBy(kvp => kvp.Value.LastAccessTicks)
            .Take(excess)
            .Select(kvp => kvp.Key)
            .ToList())
        {
            _inspected.TryRemove(key, out _);
        }
    }

    private Task<T> GetOrFetchTimedAsync<T>(
        ConcurrentDictionary<string, TimedCacheEntry<T>> cache,
        string cacheKind,
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken)
    {
        TimeSpan ttl = TimeSpan.FromSeconds(Math.Max(0, _options.CurrentValue.MetadataCacheTtlSeconds));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long generation;

        lock (_stateLock)
        {
            if (ttl > TimeSpan.Zero && cache.TryGetValue(key, out TimedCacheEntry<T>? entry) && entry.ExpiresAt > now)
            {
                return Task.FromResult(entry.Value);
            }
            generation = _discoveryGeneration;
        }

        return CoalesceAsync(
            $"{cacheKind}:{generation}:{key}",
            async () =>
            {
                DateTimeOffset checkNow = DateTimeOffset.UtcNow;
                lock (_stateLock)
                {
                    if (_discoveryGeneration == generation
                        && ttl > TimeSpan.Zero
                        && cache.TryGetValue(key, out TimedCacheEntry<T>? entry)
                        && entry.ExpiresAt > checkNow)
                    {
                        return entry.Value;
                    }
                }

                T value = await factory(cancellationToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (ttl > TimeSpan.Zero && _discoveryGeneration == generation)
                    {
                        cache[key] = new TimedCacheEntry<T>(value, DateTimeOffset.UtcNow + ttl);
                    }
                }
                return value;
            },
            cancellationToken);
    }

    private void LoadFromDisk()
    {
        string path = _options.CurrentValue.MetadataCachePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            string json = File.ReadAllText(path);
            Dictionary<string, InspectedArtifactMetadata>? loaded =
                JsonSerializer.Deserialize(json, CacheJsonContext.Default.DictionaryStringInspectedArtifactMetadata);
            if (loaded is null)
            {
                return;
            }

            foreach ((string key, InspectedArtifactMetadata value) in loaded)
            {
                _inspected[key] = new InspectedEntry(value);
            }

            PruneInspectedEntries();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Ignoring corrupt or unreadable metadata cache at {Path}.", path);
        }
    }

    private void SaveToDisk()
    {
        string path = _options.CurrentValue.MetadataCachePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        lock (_persistenceLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                Dictionary<string, InspectedArtifactMetadata> snapshot = _inspected.ToDictionary(
                    kvp => kvp.Key,
                    kvp => kvp.Value.Metadata,
                    StringComparer.Ordinal);
                string tempPath = path + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(snapshot, CacheJsonContext.Default.DictionaryStringInspectedArtifactMetadata));
                File.Move(tempPath, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to persist metadata cache to {Path}.", path);
            }
        }
    }

    private sealed class InspectedEntry(InspectedArtifactMetadata metadata)
    {
        private long _lastAccessTicks = DateTime.UtcNow.Ticks;

        public InspectedArtifactMetadata Metadata { get; } = metadata;

        public long LastAccessTicks => Volatile.Read(ref _lastAccessTicks);

        public void Touch() => Volatile.Write(ref _lastAccessTicks, DateTime.UtcNow.Ticks);
    }

    private sealed record TimedCacheEntry<T>(T Value, DateTimeOffset ExpiresAt);
}
