using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Inspection;

internal sealed class MsixMetadataInspector : IInstallerMetadataInspector
{
    private const string CrockfordAlphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    public bool CanInspect(string fileNameOrPath, string? configuredInstallerType)
    {
        string ext = Path.GetExtension(fileNameOrPath);
        if (ext.Equals(".msix", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".appx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".msixbundle", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".appxbundle", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return configuredInstallerType?.Equals("msix", StringComparison.OrdinalIgnoreCase) == true
            || configuredInstallerType?.Equals("appx", StringComparison.OrdinalIgnoreCase) == true;
    }

    public async Task<InspectedArtifactMetadata> InspectAsync(
        string localFilePath,
        string originalFileName,
        string sha256Hex,
        long sizeBytes,
        InstallerMappingConfig? mapping,
        CancellationToken cancellationToken = default)
    {
        using ZipArchive archive = ZipFile.OpenRead(localFilePath);

        string ext = Path.GetExtension(originalFileName);
        string resolvedType = mapping?.InstallerType
            ?? (ext.Contains("appx", StringComparison.OrdinalIgnoreCase) ? "appx" : "msix");

        string? signatureSha256 = await ComputeEntrySha256Async(archive, "AppxSignature.p7x", cancellationToken).ConfigureAwait(false);

        ZipArchiveEntry? bundleManifestEntry = GetEntryIgnoreCase(archive, "AppxMetadata/AppxBundleManifest.xml");
        if (bundleManifestEntry is not null)
        {
            return await ParseBundleManifestAsync(
                bundleManifestEntry,
                resolvedType,
                sha256Hex,
                sizeBytes,
                signatureSha256,
                cancellationToken).ConfigureAwait(false);
        }

        ZipArchiveEntry? manifestEntry = GetEntryIgnoreCase(archive, "AppxManifest.xml");
        if (manifestEntry is not null)
        {
            return await ParsePackageManifestAsync(
                manifestEntry,
                resolvedType,
                sha256Hex,
                sizeBytes,
                signatureSha256,
                cancellationToken).ConfigureAwait(false);
        }

        return new InspectedArtifactMetadata
        {
            InstallerSha256 = sha256Hex,
            SizeBytes = sizeBytes,
            InstallerType = resolvedType,
            SignatureSha256 = signatureSha256,
        };
    }

    private static async Task<InspectedArtifactMetadata> ParsePackageManifestAsync(
        ZipArchiveEntry entry,
        string installerType,
        string sha256Hex,
        long sizeBytes,
        string? signatureSha256,
        CancellationToken cancellationToken)
    {
        await using Stream stream = entry.Open();
        XDocument doc = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        XElement? root = doc.Root;
        if (root is null)
        {
            return new InspectedArtifactMetadata { InstallerSha256 = sha256Hex, SizeBytes = sizeBytes, InstallerType = installerType };
        }

        XElement? identity = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Identity");
        string? name = identity?.Attribute("Name")?.Value;
        string? publisher = identity?.Attribute("Publisher")?.Value;
        string? version = identity?.Attribute("Version")?.Value;
        string? arch = NormalizeArchitecture(identity?.Attribute("ProcessorArchitecture")?.Value);

        XElement? properties = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties");
        string? displayName = properties?.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value;
        string? publisherDisplayName = properties?.Elements().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value;

        XElement? dependencies = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Dependencies");
        string? minOsVersion = dependencies?.Elements()
            .Where(e => e.Name.LocalName == "TargetDeviceFamily")
            .Select(e => e.Attribute("MinVersion")?.Value)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        List<string> capabilities = [];
        List<string> restrictedCapabilities = [];
        XElement? capElement = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Capabilities");
        if (capElement is not null)
        {
            foreach (XElement cap in capElement.Elements())
            {
                string? capName = cap.Attribute("Name")?.Value;
                if (string.IsNullOrWhiteSpace(capName))
                {
                    continue;
                }

                if (cap.Name.NamespaceName.Contains("restricted", StringComparison.OrdinalIgnoreCase))
                {
                    restrictedCapabilities.Add(capName);
                }
                else
                {
                    capabilities.Add(capName);
                }
            }
        }

        string? familyName = !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(publisher)
            ? ComputePackageFamilyName(name, publisher)
            : null;

        return new InspectedArtifactMetadata
        {
            InstallerSha256 = sha256Hex,
            SizeBytes = sizeBytes,
            InstallerType = installerType,
            Architecture = arch,
            PackageVersion = version,
            PackageName = IsResourceReference(displayName) ? null : displayName,
            Publisher = IsResourceReference(publisherDisplayName) ? null : publisherDisplayName,
            MinimumOSVersion = minOsVersion,
            PackageFamilyName = familyName,
            SignatureSha256 = signatureSha256,
            Capabilities = capabilities.Count > 0 ? capabilities : null,
            RestrictedCapabilities = restrictedCapabilities.Count > 0 ? restrictedCapabilities : null,
        };
    }

    private static async Task<InspectedArtifactMetadata> ParseBundleManifestAsync(
        ZipArchiveEntry entry,
        string installerType,
        string sha256Hex,
        long sizeBytes,
        string? signatureSha256,
        CancellationToken cancellationToken)
    {
        await using Stream stream = entry.Open();
        XDocument doc = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        XElement? root = doc.Root;
        if (root is null)
        {
            return new InspectedArtifactMetadata { InstallerSha256 = sha256Hex, SizeBytes = sizeBytes, InstallerType = installerType };
        }

        XElement? identity = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Identity");
        string? name = identity?.Attribute("Name")?.Value;
        string? publisher = identity?.Attribute("Publisher")?.Value;
        string? version = identity?.Attribute("Version")?.Value;

        List<string> appArches = root
            .Descendants()
            .Where(e => e.Name.LocalName == "Package"
                && string.Equals(e.Attribute("Type")?.Value, "application", StringComparison.OrdinalIgnoreCase))
            .Select(e => NormalizeArchitecture(e.Attribute("Architecture")?.Value))
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string? resolvedArch = appArches.Count switch
        {
            1 => appArches[0],
            > 1 => "neutral",
            _ => "neutral",
        };

        string? familyName = !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(publisher)
            ? ComputePackageFamilyName(name, publisher)
            : null;

        return new InspectedArtifactMetadata
        {
            InstallerSha256 = sha256Hex,
            SizeBytes = sizeBytes,
            InstallerType = installerType,
            Architecture = resolvedArch,
            PackageVersion = version,
            PackageFamilyName = familyName,
            SignatureSha256 = signatureSha256,
        };
    }

    internal static string ComputePackageFamilyName(string packageName, string publisher)
    {
        byte[] publisherBytes = Encoding.Unicode.GetBytes(publisher);
        byte[] hash = SHA256.HashData(publisherBytes);

        // Windows encodes the first 64 bits + 1 trailing zero bit (65 bits total) as 13 Crockford-32 characters.
        Span<char> id = stackalloc char[13];
        ulong high64 = ((ulong)hash[0] << 56)
            | ((ulong)hash[1] << 48)
            | ((ulong)hash[2] << 40)
            | ((ulong)hash[3] << 32)
            | ((ulong)hash[4] << 24)
            | ((ulong)hash[5] << 16)
            | ((ulong)hash[6] << 8)
            | hash[7];

        for (int i = 0; i < 12; i++)
        {
            int shift = 59 - (i * 5);
            int index = (int)((high64 >> shift) & 0x1F);
            id[i] = CrockfordAlphabet[index];
        }

        // Last 4 bits of high64 shifted left by 1 (trailing 0 bit).
        int lastIndex = (int)((high64 & 0x0F) << 1);
        id[12] = CrockfordAlphabet[lastIndex];

        return $"{packageName}_{new string(id)}";
    }

    private static async Task<string?> ComputeEntrySha256Async(ZipArchive archive, string entryPath, CancellationToken cancellationToken)
    {
        ZipArchiveEntry? entry = GetEntryIgnoreCase(archive, entryPath);
        if (entry is null)
        {
            return null;
        }

        await using Stream stream = entry.Open();
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static ZipArchiveEntry? GetEntryIgnoreCase(ZipArchive archive, string entryPath)
        => archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), entryPath, StringComparison.OrdinalIgnoreCase));

    private static bool IsResourceReference(string? value)
        => string.IsNullOrWhiteSpace(value) || value.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeArchitecture(string? arch) => arch?.ToLowerInvariant() switch
    {
        "x86" => "x86",
        "x64" or "amd64" => "x64",
        "arm" => "arm",
        "arm64" => "arm64",
        "neutral" => "neutral",
        _ => null,
    };
}
