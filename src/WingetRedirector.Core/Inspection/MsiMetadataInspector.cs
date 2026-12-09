using Microsoft.Extensions.Logging;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.ApplicationInstallationAndServicing;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Inspection;

internal sealed unsafe class MsiMetadataInspector(ILogger? logger = null) : IInstallerMetadataInspector
{
    private const uint PidTemplate = 7;

    public bool CanInspect(string fileNameOrPath, string? configuredInstallerType)
    {
        string ext = Path.GetExtension(fileNameOrPath);
        if (ext.Equals(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return configuredInstallerType?.Equals("msi", StringComparison.OrdinalIgnoreCase) == true
            || configuredInstallerType?.Equals("wix", StringComparison.OrdinalIgnoreCase) == true;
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

        string resolvedType = mapping?.InstallerType ?? "msi";

        MSIHANDLE dbHandle = default;
        uint openStatus;
        fixed (char* dbPathPtr = localFilePath)
        {
            openStatus = PInvoke.MsiOpenDatabase(
                new PCWSTR(dbPathPtr),
                new PCWSTR((char*)PInvoke.MSIDBOPEN_READONLY),
                &dbHandle);
        }

        if (openStatus != 0 || dbHandle.Value == 0)
        {
            logger?.LogWarning(
                "MsiOpenDatabase failed for '{FileName}' with Win32 status {StatusCode}; returning fallback metadata.",
                originalFileName,
                openStatus);
            return Task.FromResult(new InspectedArtifactMetadata
            {
                InstallerSha256 = sha256Hex,
                SizeBytes = sizeBytes,
                InstallerType = resolvedType,
            });
        }

        try
        {
            string? productCode = QueryProperty(dbHandle, "ProductCode");
            string? upgradeCode = QueryProperty(dbHandle, "UpgradeCode");
            string? productVersion = QueryProperty(dbHandle, "ProductVersion");
            string? productName = QueryProperty(dbHandle, "ProductName");
            string? manufacturer = QueryProperty(dbHandle, "Manufacturer");
            string? architecture = ReadTemplateArchitecture(dbHandle);

            List<AppsAndFeaturesEntryDto>? arp = null;
            if (!string.IsNullOrWhiteSpace(productName)
                || !string.IsNullOrWhiteSpace(productCode)
                || !string.IsNullOrWhiteSpace(upgradeCode))
            {
                arp =
                [
                    new AppsAndFeaturesEntryDto
                    {
                        DisplayName = productName,
                        Publisher = manufacturer,
                        DisplayVersion = productVersion,
                        ProductCode = productCode,
                        UpgradeCode = upgradeCode,
                        InstallerType = resolvedType,
                    },
                ];
            }

            return Task.FromResult(new InspectedArtifactMetadata
            {
                InstallerSha256 = sha256Hex,
                SizeBytes = sizeBytes,
                InstallerType = resolvedType,
                Architecture = architecture,
                PackageVersion = productVersion,
                PackageName = productName,
                Publisher = manufacturer,
                ProductCode = productCode,
                UpgradeCode = upgradeCode,
                AppsAndFeaturesEntries = arp,
            });
        }
        finally
        {
            _ = PInvoke.MsiCloseHandle(dbHandle);
        }
    }

    private static string? QueryProperty(MSIHANDLE dbHandle, string propertyName)
    {
        MSIHANDLE viewHandle = default;
        string sql = $"SELECT `Value` FROM `Property` WHERE `Property` = '{propertyName}'";
        uint openViewStatus;
        fixed (char* sqlPtr = sql)
        {
            openViewStatus = PInvoke.MsiDatabaseOpenView(dbHandle, new PCWSTR(sqlPtr), &viewHandle);
        }

        if (openViewStatus != 0 || viewHandle.Value == 0)
        {
            return null;
        }

        try
        {
            if (PInvoke.MsiViewExecute(viewHandle, default(MSIHANDLE)) != 0)
            {
                return null;
            }

            MSIHANDLE recordHandle = default;
            if (PInvoke.MsiViewFetch(viewHandle, &recordHandle) != 0 || recordHandle.Value == 0)
            {
                return null;
            }

            try
            {
                uint charCount = 0;
                uint status = PInvoke.MsiRecordGetString(recordHandle, 1, default(PWSTR), &charCount);
                if (status != (uint)WIN32_ERROR.ERROR_MORE_DATA && status != 0)
                {
                    return null;
                }

                uint bufferLength = charCount + 1;
                char[] buffer = new char[bufferLength];
                fixed (char* ptr = buffer)
                {
                    if (PInvoke.MsiRecordGetString(recordHandle, 1, new PWSTR(ptr), &bufferLength) != 0)
                    {
                        return null;
                    }
                }

                string value = new string(buffer, 0, (int)bufferLength).Trim();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
            finally
            {
                _ = PInvoke.MsiCloseHandle(recordHandle);
            }
        }
        finally
        {
            _ = PInvoke.MsiCloseHandle(viewHandle);
        }
    }

    private static string? ReadTemplateArchitecture(MSIHANDLE dbHandle)
    {
        MSIHANDLE summaryHandle = default;
        if (PInvoke.MsiGetSummaryInformation(dbHandle, default(PCWSTR), 0, &summaryHandle) != 0 || summaryHandle.Value == 0)
        {
            return null;
        }

        try
        {
            uint dataType = 0;
            int intVal = 0;
            global::System.Runtime.InteropServices.ComTypes.FILETIME ft = default;
            uint charCount = 0;
            uint status = PInvoke.MsiSummaryInfoGetProperty(summaryHandle, PidTemplate, &dataType, &intVal, &ft, default(PWSTR), &charCount);
            if (status != (uint)WIN32_ERROR.ERROR_MORE_DATA && status != 0)
            {
                return null;
            }

            uint bufferLength = charCount + 1;
            char[] buffer = new char[bufferLength];
            fixed (char* ptr = buffer)
            {
                if (PInvoke.MsiSummaryInfoGetProperty(summaryHandle, PidTemplate, &dataType, &intVal, &ft, new PWSTR(ptr), &bufferLength) != 0)
                {
                    return null;
                }
            }

            string template = new string(buffer, 0, (int)bufferLength);
            string platform = template.Split(';', StringSplitOptions.TrimEntries)[0];
            return platform.ToLowerInvariant() switch
            {
                "x64" or "amd64" => "x64",
                "arm64" => "arm64",
                "arm" => "arm",
                "intel" or "x86" => "x86",
                _ => null,
            };
        }
        finally
        {
            _ = PInvoke.MsiCloseHandle(summaryHandle);
        }
    }
}
