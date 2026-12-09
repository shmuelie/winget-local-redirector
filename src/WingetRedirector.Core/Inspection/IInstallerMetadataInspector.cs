using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Inspection;

public interface IInstallerMetadataInspector
{
    bool CanInspect(string fileNameOrPath, string? configuredInstallerType);

    Task<InspectedArtifactMetadata> InspectAsync(
        string localFilePath,
        string originalFileName,
        string sha256Hex,
        long sizeBytes,
        InstallerMappingConfig? mapping,
        CancellationToken cancellationToken = default);
}
