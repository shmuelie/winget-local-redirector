using System.Diagnostics;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Inspection;

internal sealed class PeMetadataInspector(ILogger? logger = null) : IInstallerMetadataInspector
{
    private static readonly HashSet<string> SupportedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe",
        "inno",
        "nullsoft",
        "burn",
        "portable",
    };

    public bool CanInspect(string fileNameOrPath, string? configuredInstallerType)
    {
        if (Path.GetExtension(fileNameOrPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return configuredInstallerType is not null && SupportedTypes.Contains(configuredInstallerType);
    }

    public Task<InspectedArtifactMetadata> InspectAsync(
        string localFilePath,
        string originalFileName,
        string sha256Hex,
        long sizeBytes,
        InstallerMappingConfig? mapping,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string? arch = ReadPeArchitecture(localFilePath, originalFileName, logger);
        FileVersionInfo? versionInfo = TryGetFileVersionInfo(localFilePath, originalFileName, logger);

        string? productName = NullIfWhiteSpace(versionInfo?.ProductName);
        string? companyName = NullIfWhiteSpace(versionInfo?.CompanyName);
        string? productVersion = NullIfWhiteSpace(versionInfo?.ProductVersion)
            ?? NullIfWhiteSpace(versionInfo?.FileVersion);

        string resolvedType = mapping?.InstallerType ?? "exe";

        List<AppsAndFeaturesEntryDto>? arp = null;
        if (!resolvedType.Equals("portable", StringComparison.OrdinalIgnoreCase)
            && (!string.IsNullOrWhiteSpace(productName) || !string.IsNullOrWhiteSpace(productVersion)))
        {
            arp =
            [
                new AppsAndFeaturesEntryDto
                {
                    DisplayName = productName,
                    Publisher = companyName,
                    DisplayVersion = productVersion,
                    InstallerType = resolvedType,
                },
            ];
        }

        return Task.FromResult(new InspectedArtifactMetadata
        {
            InstallerSha256 = sha256Hex,
            SizeBytes = sizeBytes,
            InstallerType = resolvedType,
            Architecture = arch,
            PackageVersion = productVersion,
            PackageName = productName,
            Publisher = companyName,
            AppsAndFeaturesEntries = arp,
        });
    }

    private static string? ReadPeArchitecture(string localFilePath, string originalFileName, ILogger? logger)
    {
        try
        {
            using FileStream fs = File.OpenRead(localFilePath);
            using PEReader reader = new(fs);
            Machine machine = reader.PEHeaders.CoffHeader.Machine;
            return machine switch
            {
                Machine.Amd64 => "x64",
                Machine.Arm64 => "arm64",
                Machine.Arm or Machine.ArmThumb2 => "arm",
                Machine.I386 => IsAnyCpuIlOnly(reader) ? "neutral" : "x86",
                _ => null,
            };
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException)
        {
            logger?.LogWarning(ex, "Failed to read PE header architecture from '{FileName}'.", originalFileName);
            return null;
        }
    }

    private static bool IsAnyCpuIlOnly(PEReader reader)
    {
        CorHeader? corHeader = reader.PEHeaders.CorHeader;
        if (corHeader is null)
        {
            return false;
        }

        CorFlags flags = corHeader.Flags;
        return flags.HasFlag(CorFlags.ILOnly) && !flags.HasFlag(CorFlags.Requires32Bit);
    }

    private static FileVersionInfo? TryGetFileVersionInfo(string localFilePath, string originalFileName, ILogger? logger)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(localFilePath);
        }
        catch (IOException ex)
        {
            logger?.LogWarning(ex, "Failed to read FileVersionInfo from '{FileName}'.", originalFileName);
            return null;
        }
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
