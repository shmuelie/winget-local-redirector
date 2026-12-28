using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Ado;

public enum FeedArchiveKind
{
    Zip = 0,
    TarGz = 1,
}

public sealed record FeedPackageVersionInfo(
    string PackageName,
    FeedProtocol Protocol,
    string Version,
    string NormalizedVersion,
    DateTimeOffset? PublishDate,
    bool IsListed,
    IReadOnlyList<string> Views,
    string? DownloadUrl = null,
    FeedArchiveKind? ArchiveKind = null);

public sealed record FeedPackageSummary(
    string Name,
    string NormalizedName,
    FeedProtocol Protocol,
    IReadOnlyList<FeedPackageVersionInfo> Versions);

public sealed record FeedPackageMetadata(
    string? PackageName,
    string? Publisher,
    string? License,
    string? LicenseUrl,
    string? PackageUrl,
    string? ShortDescription,
    string? Description,
    IReadOnlyList<string>? Tags,
    IReadOnlyList<string>? PackageTypes = null);

public sealed record FeedArchiveFileEntry(
    string Path,
    long? Size);

public interface IAdoFeedClient
{
    Task<IReadOnlyList<FeedPackageSummary>> ListFeedPackagesAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedProtocol protocol,
        string? packageNameQuery,
        int top,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FeedPackageVersionInfo>> GetPackageVersionsAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        string feedPackageName,
        FeedProtocol protocol,
        bool includePrerelease,
        bool includeUnlisted,
        int top,
        CancellationToken cancellationToken = default);

    Task<FeedPackageMetadata?> GetPackageMetadataAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FeedArchiveFileEntry>> ListArchiveFilesAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken = default);

    Task<FeedArchiveKind> GetArchiveKindAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken = default);

    Task<AdoFileStreamResult> OpenPackageArchiveStreamAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken = default);

    Task<AdoFileStreamResult> OpenArchiveEntryStreamAsync(
        AdoOrgContext org,
        string? project,
        string feed,
        FeedPackageVersionInfo versionInfo,
        string entryPath,
        CancellationToken cancellationToken = default);
}
