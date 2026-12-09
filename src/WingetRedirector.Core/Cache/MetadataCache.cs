using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Inspection;

namespace WingetRedirector.Core.Cache;

public interface IMetadataCache
{
    Task<T> GetOrCreateArtifactMetadataAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default) where T : class;

    bool TryGetInspectedMetadata(string key, out InspectedArtifactMetadata? metadata);

    IReadOnlyList<InspectedArtifactMetadata> GetInspectedForPipeline(string organizationUrl, string project, int definitionId);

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

    int InspectedEntryCount { get; }

    void InvalidateDiscoveryCache();

    void Clear();
}

internal sealed class JsonFileMetadataCache : IMetadataCache
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly IOptionsMonitor<RedirectorOptions> _options;
    private readonly ILogger<JsonFileMetadataCache> _logger;
    private readonly ConcurrentDictionary<string, InspectedArtifactMetadata> _inspected = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimedCacheEntry<IReadOnlyList<AdoBuildInfo>>> _builds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TimedCacheEntry<IReadOnlyList<AdoArtifactFileEntry>>> _artifactFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, object> _ephemeral = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly Lock _persistenceLock = new();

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
        => _inspected.TryGetValue(key, out metadata);

    public IReadOnlyList<InspectedArtifactMetadata> GetInspectedForPipeline(string organizationUrl, string project, int definitionId)
    {
        string prefix = $"inspect|{organizationUrl}|{project}|{definitionId}|";
        return _inspected
            .Where(kvp => kvp.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(kvp => kvp.Value)
            .ToList();
    }

    public async Task<InspectedArtifactMetadata> GetOrComputeInspectedMetadataAsync(
        string key,
        Func<CancellationToken, Task<InspectedArtifactMetadata>> factory,
        CancellationToken cancellationToken = default)
    {
        if (_inspected.TryGetValue(key, out InspectedArtifactMetadata? existing))
        {
            return existing;
        }

        SemaphoreSlim gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_inspected.TryGetValue(key, out existing))
            {
                return existing;
            }

            InspectedArtifactMetadata created = await factory(cancellationToken).ConfigureAwait(false);
            _inspected[key] = created;
            SaveToDisk();
            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<T> GetOrCreateArtifactMetadataAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default) where T : class
    {
        if (_ephemeral.TryGetValue(key, out object? existing) && existing is T typed)
        {
            return typed;
        }

        SemaphoreSlim gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ephemeral.TryGetValue(key, out existing) && existing is T typedAgain)
            {
                return typedAgain;
            }

            T created = await factory(cancellationToken).ConfigureAwait(false);
            _ephemeral[key] = created;
            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<IReadOnlyList<AdoBuildInfo>> GetOrFetchBuildsAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<AdoBuildInfo>>> factory,
        CancellationToken cancellationToken = default)
        => GetOrFetchTimedAsync(_builds, key, factory, cancellationToken);

    public Task<IReadOnlyList<AdoArtifactFileEntry>> GetOrListArtifactFilesAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<AdoArtifactFileEntry>>> factory,
        CancellationToken cancellationToken = default)
        => GetOrFetchTimedAsync(_artifactFiles, key, factory, cancellationToken);

    public void InvalidateDiscoveryCache()
    {
        _builds.Clear();
        _artifactFiles.Clear();
        _ephemeral.Clear();
    }

    public void Clear()
    {
        _inspected.Clear();
        InvalidateDiscoveryCache();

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
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Failed to delete metadata cache file at {Path}.", path);
            }
        }
    }

    private async Task<T> GetOrFetchTimedAsync<T>(
        ConcurrentDictionary<string, TimedCacheEntry<T>> cache,
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken)
    {
        TimeSpan ttl = TimeSpan.FromSeconds(Math.Max(0, _options.CurrentValue.MetadataCacheTtlSeconds));
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (ttl > TimeSpan.Zero && cache.TryGetValue(key, out TimedCacheEntry<T>? entry) && entry.ExpiresAt > now)
        {
            return entry.Value;
        }

        SemaphoreSlim gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (ttl > TimeSpan.Zero && cache.TryGetValue(key, out entry) && entry.ExpiresAt > now)
            {
                return entry.Value;
            }

            T value = await factory(cancellationToken).ConfigureAwait(false);
            if (ttl > TimeSpan.Zero)
            {
                cache[key] = new TimedCacheEntry<T>(value, now + ttl);
            }
            return value;
        }
        finally
        {
            gate.Release();
        }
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
                JsonSerializer.Deserialize<Dictionary<string, InspectedArtifactMetadata>>(json, JsonOptions);
            if (loaded is null)
            {
                return;
            }

            foreach ((string key, InspectedArtifactMetadata value) in loaded)
            {
                _inspected[key] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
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

                Dictionary<string, InspectedArtifactMetadata> snapshot = new(_inspected, StringComparer.Ordinal);
                string tempPath = path + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(snapshot, JsonOptions));
                File.Move(tempPath, path, overwrite: true);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Failed to persist metadata cache to {Path}.", path);
            }
        }
    }

    private sealed record TimedCacheEntry<T>(T Value, DateTimeOffset ExpiresAt);
}
