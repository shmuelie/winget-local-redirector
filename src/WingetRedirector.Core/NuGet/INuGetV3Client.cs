using WingetRedirector.Core.Ado;

namespace WingetRedirector.Core.NuGet;

public sealed record NuGetFeedContext(
    string ServiceIndexUrl,
    string? TokenEnvironmentVariable = null,
    string? UsernameEnvironmentVariable = null,
    string? ApiKeyHeaderName = null,
    bool UseGhCliAuth = true);

public sealed record NuGetPackageVersionInfo(
    string PackageId,
    string Version,
    string NormalizedVersion,
    bool IsListed = true,
    DateTimeOffset? PublishDate = null);

public sealed record NuGetPackageSummary(
    string Id,
    IReadOnlyList<string> Versions,
    IReadOnlyList<string>? PackageTypes,
    FeedPackageMetadata? SearchMetadata);

public interface INuGetV3Client
{
    Task<IReadOnlyList<NuGetPackageSummary>> SearchPackagesAsync(
        NuGetFeedContext feed,
        string? query,
        bool includePrerelease,
        int top,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NuGetPackageVersionInfo>> GetPackageVersionsAsync(
        NuGetFeedContext feed,
        string packageId,
        bool includePrerelease,
        int top,
        CancellationToken cancellationToken = default);

    Task<FeedPackageMetadata?> GetPackageMetadataAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FeedArchiveFileEntry>> ListArchiveFilesAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken = default);

    Task<AdoFileStreamResult> OpenPackageArchiveStreamAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken = default);

    Task<AdoFileStreamResult> OpenArchiveEntryStreamAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        string entryPath,
        CancellationToken cancellationToken = default);
}
