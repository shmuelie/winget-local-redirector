using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Inspection;

internal sealed class FontMetadataInspector : IInstallerMetadataInspector
{
    internal static readonly string[] FontExtensions = [".ttf", ".otf", ".ttc", ".otc"];

    public static bool IsFontExtension(string fileNameOrPath)
    {
        string ext = Path.GetExtension(fileNameOrPath);
        return FontExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase));
    }

    public bool CanInspect(string fileNameOrPath, string? configuredInstallerType)
        => IsFontExtension(fileNameOrPath)
            || string.Equals(configuredInstallerType, "font", StringComparison.OrdinalIgnoreCase);

    public Task<InspectedArtifactMetadata> InspectAsync(
        string localFilePath,
        string originalFileName,
        string sha256Hex,
        long sizeBytes,
        InstallerMappingConfig? mapping,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new InspectedArtifactMetadata
        {
            InstallerSha256 = sha256Hex,
            SizeBytes = sizeBytes,
            InstallerType = "font",
            Architecture = string.IsNullOrWhiteSpace(mapping?.Architecture) ? "neutral" : mapping.Architecture,
        });
}
