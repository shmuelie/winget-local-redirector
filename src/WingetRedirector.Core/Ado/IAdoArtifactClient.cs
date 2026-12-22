using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Ado;

public sealed record AdoOrgContext(string OrganizationUrl, string TenantId);

public sealed record AdoBuildInfo(
    int Id,
    string BuildNumber,
    DateTime? FinishTime,
    string? SourceBranch);

public sealed record AdoBuildQuery(
    string Project,
    int DefinitionId,
    int Top,
    string? BranchName = null,
    IReadOnlyList<string>? BuildTags = null,
    IReadOnlyList<AdoBuildReason>? BuildReasons = null,
    IReadOnlyList<AdoBuildResult>? BuildResults = null,
    string? BuildNumberPattern = null);

public sealed record AdoTimelineRecord(
    string? Id,
    string? Type,
    string? Identifier,
    string? Name,
    string? State,
    string? Result);

public sealed record AdoArtifactDescriptor(
    string Name,
    string? Type,
    string? FileId,
    string? DownloadUrl);

public sealed record AdoArtifactFileEntry(
    string Path,
    string? BlobId,
    long? Size);

public sealed record AdoFileStreamResult(
    Stream Stream,
    long? ContentLength) : IAsyncDisposable, IDisposable
{
    public void Dispose() => Stream.Dispose();
    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}

public interface IAdoArtifactClient
{
    Task<IReadOnlyList<AdoBuildInfo>> GetSucceededBuildsAsync(
        AdoOrgContext org,
        AdoBuildQuery query,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AdoTimelineRecord>> GetBuildTimelineAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        CancellationToken cancellationToken = default);

    Task<AdoArtifactDescriptor?> GetArtifactAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        string artifactName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AdoArtifactDescriptor>> ListArtifactsAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AdoArtifactFileEntry>> ListArtifactFilesAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        AdoArtifactDescriptor artifact,
        CancellationToken cancellationToken = default);

    Task<AdoFileStreamResult> OpenArtifactFileStreamAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        AdoArtifactDescriptor artifact,
        AdoArtifactFileEntry file,
        CancellationToken cancellationToken = default);
}
