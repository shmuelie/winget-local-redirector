using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Inspection;

internal sealed class ZipMetadataInspector(
    IEnumerable<IInstallerMetadataInspector> innerInspectors,
    ILogger? logger = null) : IInstallerMetadataInspector
{
    private static readonly string[] AutoDiscoverExtensions = [".msixbundle", ".msix", ".appxbundle", ".appx", ".msi", ".exe", ".ttf", ".otf", ".ttc", ".otc"];

    public bool CanInspect(string fileNameOrPath, string? configuredInstallerType)
        => Path.GetExtension(fileNameOrPath).Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || string.Equals(configuredInstallerType, "zip", StringComparison.OrdinalIgnoreCase);

    public async Task<InspectedArtifactMetadata> InspectAsync(
        string localFilePath,
        string originalFileName,
        string sha256Hex,
        long sizeBytes,
        InstallerMappingConfig? mapping,
        CancellationToken cancellationToken = default)
    {
        using ZipArchive archive = ZipFile.OpenRead(localFilePath);

        List<NestedInstallerFileDto> nestedFiles = ResolveNestedFiles(archive, mapping, originalFileName, logger);
        string? nestedType = mapping?.NestedInstallerType;
        InspectedArtifactMetadata? nestedMetadata = null;

        if (nestedFiles.Count > 0)
        {
            NestedInstallerFileDto primary = nestedFiles[0];
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(NormalizeEntryPath(e.FullName), NormalizeEntryPath(primary.RelativeFilePath), StringComparison.OrdinalIgnoreCase));

            if (entry is not null)
            {
                string ext = Path.GetExtension(entry.Name);
                nestedType ??= ext.ToLowerInvariant() switch
                {
                    ".msix" or ".msixbundle" => "msix",
                    ".appx" or ".appxbundle" => "appx",
                    ".msi" => "msi",
                    ".exe" => "exe",
                    ".ttf" or ".otf" or ".ttc" or ".otc" => "font",
                    _ => null,
                };

                IInstallerMetadataInspector? inspector = innerInspectors
                    .FirstOrDefault(i => i is not ZipMetadataInspector && i.CanInspect(entry.Name, nestedType));

                if (inspector is not null)
                {
                    string tempNestedPath = Path.Combine(Path.GetTempPath(), $"winget-nested-{Guid.NewGuid():N}{ext}");
                    try
                    {
                        await using (Stream entryStream = entry.Open())
                        await using (FileStream fs = File.Create(tempNestedPath))
                        {
                            await entryStream.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
                        }

                        byte[] nestedHash = await ComputeSha256Async(tempNestedPath, cancellationToken).ConfigureAwait(false);
                        long nestedSize = new FileInfo(tempNestedPath).Length;
                        InstallerMappingConfig nestedMapping = new()
                        {
                            ArtifactName = mapping?.ArtifactName ?? string.Empty,
                            InstallerType = nestedType,
                        };

                        nestedMetadata = await inspector.InspectAsync(
                            tempNestedPath,
                            entry.Name,
                            Convert.ToHexStringLower(nestedHash),
                            nestedSize,
                            nestedMapping,
                            cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        TryDelete(tempNestedPath);
                    }
                }
            }
        }

        return new InspectedArtifactMetadata
        {
            InstallerSha256 = sha256Hex,
            SizeBytes = sizeBytes,
            InstallerType = "zip",
            NestedInstallerType = nestedType ?? nestedMetadata?.InstallerType,
            NestedInstallerFiles = nestedFiles.Count > 0 ? nestedFiles : null,
            Architecture = nestedMetadata?.Architecture,
            PackageVersion = nestedMetadata?.PackageVersion,
            PackageName = nestedMetadata?.PackageName,
            Publisher = nestedMetadata?.Publisher,
            MinimumOSVersion = nestedMetadata?.MinimumOSVersion,
            PackageFamilyName = nestedMetadata?.PackageFamilyName,
            ProductCode = nestedMetadata?.ProductCode,
            UpgradeCode = nestedMetadata?.UpgradeCode,
            AppsAndFeaturesEntries = nestedMetadata?.AppsAndFeaturesEntries,
        };
    }

    private static List<NestedInstallerFileDto> ResolveNestedFiles(
        ZipArchive archive,
        InstallerMappingConfig? mapping,
        string originalFileName,
        ILogger? logger)
    {
        if (mapping?.NestedInstallerFiles is { Count: > 0 })
        {
            List<NestedInstallerFileDto> configured = [];
            foreach (NestedInstallerFileConfig item in mapping.NestedInstallerFiles)
            {
                string normalized = NormalizeEntryPath(item.RelativeFilePath);
                bool exists = archive.Entries.Any(e =>
                    string.Equals(NormalizeEntryPath(e.FullName), normalized, StringComparison.OrdinalIgnoreCase));
                if (!exists)
                {
                    logger?.LogWarning(
                        "Configured NestedInstallerFile '{RelativePath}' was not found inside archive '{ArchiveName}'.",
                        item.RelativeFilePath,
                        originalFileName);
                    throw new FileNotFoundException(
                        $"Configured NestedInstallerFile '{item.RelativeFilePath}' was not found inside archive '{originalFileName}'.",
                        item.RelativeFilePath);
                }

                configured.Add(new NestedInstallerFileDto
                {
                    RelativeFilePath = normalized,
                    PortableCommandAlias = item.PortableCommandAlias,
                });
            }

            return configured;
        }

        foreach (string ext in AutoDiscoverExtensions)
        {
            ZipArchiveEntry? match = archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name) && e.Name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Count(c => c is '/' or '\\'))
                .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (match is not null)
            {
                return
                [
                    new NestedInstallerFileDto
                    {
                        RelativeFilePath = NormalizeEntryPath(match.FullName),
                    },
                ];
            }
        }

        return [];
    }

    private static async Task<byte[]> ComputeSha256Async(string filePath, CancellationToken cancellationToken)
    {
        await using FileStream fs = File.OpenRead(filePath);
        return await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
    }

    private static string NormalizeEntryPath(string path) => path.Replace('\\', '/').TrimStart('/');

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
