namespace WingetRedirector.Core.Ado;

public sealed record AdoOrgContext(string OrganizationUrl, string TenantId);

public sealed record AdoBuildInfo(
    int Id,
    string BuildNumber,
    DateTime? FinishTime,
    string? SourceBranch);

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
        string project,
        int definitionId,
        string? branchName,
        int top,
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
