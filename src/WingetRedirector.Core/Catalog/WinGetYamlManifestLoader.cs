using System.Text.Json;
using YamlDotNet.Serialization;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Catalog;

public sealed class ParsedWinGetYamlManifest
{
    public string? PackageIdentifier { get; init; }
    public string? PackageVersion { get; init; }
    public string? PackageLocale { get; init; }
    public string? Publisher { get; init; }
    public string? PublisherUrl { get; init; }
    public string? PackageName { get; init; }
    public string? PackageUrl { get; init; }
    public string? License { get; init; }
    public string? LicenseUrl { get; init; }
    public string? ShortDescription { get; init; }
    public string? Description { get; init; }
    public string? Moniker { get; init; }
    public List<string>? Tags { get; init; }
    public List<OptionalLocaleDto> Locales { get; init; } = [];
    public List<YamlInstallerTemplate> Installers { get; init; } = [];
}

public sealed class YamlInstallerTemplate
{
    public string? InstallerUrl { get; init; }
    public string? InstallerSha256 { get; init; }
    public string? SignatureSha256 { get; init; }
    public string? Architecture { get; init; }
    public string? InstallerType { get; init; }
    public string? NestedInstallerType { get; init; }
    public List<NestedInstallerFileDto>? NestedInstallerFiles { get; init; }
    public string? Scope { get; init; }
    public string? InstallerLocale { get; init; }
    public List<string>? Platform { get; init; }
    public string? MinimumOSVersion { get; init; }
    public List<string>? InstallModes { get; init; }
    public InstallerSwitchesDto? InstallerSwitches { get; init; }
    public List<int>? InstallerSuccessCodes { get; init; }
    public List<ExpectedReturnCodeDto>? ExpectedReturnCodes { get; init; }
    public string? UpgradeBehavior { get; init; }
    public string? RepairBehavior { get; init; }
    public string? ElevationRequirement { get; init; }
    public List<string>? Commands { get; init; }
    public List<string>? Protocols { get; init; }
    public List<string>? FileExtensions { get; init; }
    public string? PackageFamilyName { get; init; }
    public string? ProductCode { get; init; }
    public List<string>? Capabilities { get; init; }
    public List<string>? RestrictedCapabilities { get; init; }
    public List<AppsAndFeaturesEntryDto>? AppsAndFeaturesEntries { get; init; }
    public DependenciesDto? Dependencies { get; init; }
    public bool? ArchiveBinariesDependOnPath { get; init; }
}

public static class WinGetYamlManifestLoader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .Build();

    public static ParsedWinGetYamlManifest LoadFromPath(string path)
    {
        if (Directory.Exists(path))
        {
            List<(string FileName, string Content)> files = Directory.GetFiles(path, "*.*", SearchOption.TopDirectoryOnly)
                .Where(IsSupportedManifestFile)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Select(p => (p, File.ReadAllText(p)))
                .ToList();

            return ParseManifestFiles(files);
        }

        if (File.Exists(path))
        {
            return ParseManifestFiles([(path, File.ReadAllText(path))]);
        }

        throw new FileNotFoundException($"WinGet manifest path '{path}' was not found.", path);
    }

    public static bool IsSupportedManifestFile(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".yml", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    public static ParsedWinGetYamlManifest ParseYaml(string yamlContent)
        => ParseDocuments([yamlContent]);

    public static ParsedWinGetYamlManifest ParseManifestFiles(IEnumerable<(string FileName, string Content)> files)
    {
        List<RawWinGetYaml> docs = [];
        List<ParsedWinGetYamlManifest> jsonManifests = [];

        foreach ((string fileName, string content) in files)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            if (Path.GetExtension(fileName).Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                ParsedWinGetYamlManifest? jsonParsed = TryParseJson(content);
                if (jsonParsed is not null)
                {
                    jsonManifests.Add(jsonParsed);
                }
            }
            else
            {
                RawWinGetYaml? parsed = Deserializer.Deserialize<RawWinGetYaml>(content);
                if (parsed is not null)
                {
                    docs.Add(parsed);
                }
            }
        }

        if (docs.Count == 0 && jsonManifests.Count > 0)
        {
            return jsonManifests[0];
        }

        return BuildFromRawDocuments(docs);
    }

    public static IReadOnlyList<ParsedWinGetYamlManifest> ParseManifestFilesGroupedByPackage(
        IEnumerable<(string FileName, string Content)> files)
    {
        Dictionary<string, List<RawWinGetYaml>> yamlByPkg = new(StringComparer.OrdinalIgnoreCase);
        List<ParsedWinGetYamlManifest> results = [];

        foreach ((string fileName, string content) in files)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            if (Path.GetExtension(fileName).Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                ParsedWinGetYamlManifest? jsonParsed = TryParseJson(content);
                if (jsonParsed is not null && !string.IsNullOrWhiteSpace(jsonParsed.PackageIdentifier))
                {
                    results.Add(jsonParsed);
                }
                continue;
            }

            RawWinGetYaml? parsed = Deserializer.Deserialize<RawWinGetYaml>(content);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.PackageIdentifier))
            {
                continue;
            }

            if (!yamlByPkg.TryGetValue(parsed.PackageIdentifier, out List<RawWinGetYaml>? list))
            {
                list = [];
                yamlByPkg[parsed.PackageIdentifier] = list;
            }

            list.Add(parsed);
        }

        foreach (List<RawWinGetYaml> group in yamlByPkg.Values)
        {
            results.Add(BuildFromRawDocuments(group));
        }

        return results;
    }

    public static ParsedWinGetYamlManifest ParseDocuments(IEnumerable<string> yamlDocuments)
    {
        List<RawWinGetYaml> docs = [];
        foreach (string content in yamlDocuments)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            RawWinGetYaml? parsed = Deserializer.Deserialize<RawWinGetYaml>(content);
            if (parsed is not null)
            {
                docs.Add(parsed);
            }
        }

        return BuildFromRawDocuments(docs);
    }

    private static ParsedWinGetYamlManifest? TryParseJson(string jsonContent)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonContent);
        PackageManifestDto? packageManifest = null;
        if (doc.RootElement.TryGetProperty("Data", out _))
        {
            ManifestSingleResponseDto? single = JsonSerializer.Deserialize<ManifestSingleResponseDto>(jsonContent);
            packageManifest = single?.Data;
        }
        else
        {
            packageManifest = JsonSerializer.Deserialize<PackageManifestDto>(jsonContent);
        }

        if (packageManifest is null || packageManifest.Versions.Count == 0)
        {
            return null;
        }

        PackageVersionDto ver = packageManifest.Versions[0];
        return new ParsedWinGetYamlManifest
        {
            PackageIdentifier = packageManifest.PackageIdentifier,
            PackageVersion = ver.PackageVersion,
            PackageLocale = ver.DefaultLocale.PackageLocale,
            Publisher = ver.DefaultLocale.Publisher,
            PublisherUrl = ver.DefaultLocale.PublisherUrl,
            PackageName = ver.DefaultLocale.PackageName,
            PackageUrl = ver.DefaultLocale.PackageUrl,
            License = ver.DefaultLocale.License,
            LicenseUrl = ver.DefaultLocale.LicenseUrl,
            ShortDescription = ver.DefaultLocale.ShortDescription,
            Description = ver.DefaultLocale.Description,
            Moniker = ver.DefaultLocale.Moniker,
            Tags = ver.DefaultLocale.Tags?.ToList(),
            Locales = ver.Locales?.ToList() ?? [],
            Installers = ver.Installers.Select(i => new YamlInstallerTemplate
            {
                InstallerUrl = i.InstallerUrl,
                InstallerSha256 = i.InstallerSha256,
                SignatureSha256 = i.SignatureSha256,
                Architecture = i.Architecture,
                InstallerType = i.InstallerType,
                NestedInstallerType = i.NestedInstallerType,
                NestedInstallerFiles = i.NestedInstallerFiles?.ToList(),
                Scope = i.Scope,
                InstallerLocale = i.InstallerLocale,
                Platform = i.Platform?.ToList(),
                MinimumOSVersion = i.MinimumOSVersion,
                InstallModes = i.InstallModes?.ToList(),
                InstallerSwitches = i.InstallerSwitches,
                InstallerSuccessCodes = i.InstallerSuccessCodes?.ToList(),
                ExpectedReturnCodes = i.ExpectedReturnCodes?.ToList(),
                UpgradeBehavior = i.UpgradeBehavior,
                RepairBehavior = i.RepairBehavior,
                ElevationRequirement = i.ElevationRequirement,
                Commands = i.Commands?.ToList(),
                Protocols = i.Protocols?.ToList(),
                FileExtensions = i.FileExtensions?.ToList(),
                PackageFamilyName = i.PackageFamilyName,
                ProductCode = i.ProductCode,
                Capabilities = i.Capabilities?.ToList(),
                RestrictedCapabilities = i.RestrictedCapabilities?.ToList(),
                AppsAndFeaturesEntries = i.AppsAndFeaturesEntries?.ToList(),
                Dependencies = i.Dependencies,
                ArchiveBinariesDependOnPath = i.ArchiveBinariesDependOnPath,
            }).ToList(),
        };
    }

    private static ParsedWinGetYamlManifest BuildFromRawDocuments(List<RawWinGetYaml> docs)
    {

        string? packageIdentifier = FirstNonEmpty(docs.Select(d => d.PackageIdentifier));
        string? packageVersion = FirstNonEmpty(docs.Select(d => d.PackageVersion));

        RawWinGetYaml? defaultLocaleDoc = docs.FirstOrDefault(d =>
            string.Equals(d.ManifestType, "defaultLocale", StringComparison.OrdinalIgnoreCase)
            || string.Equals(d.ManifestType, "singleton", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(d.PackageName));

        string? packageLocale = FirstNonEmpty([defaultLocaleDoc?.PackageLocale, .. docs.Select(d => d.PackageLocale)]);
        string? publisher = FirstNonEmpty([defaultLocaleDoc?.Publisher, .. docs.Select(d => d.Publisher)]);
        string? publisherUrl = FirstNonEmpty([defaultLocaleDoc?.PublisherUrl, .. docs.Select(d => d.PublisherUrl)]);
        string? packageName = FirstNonEmpty([defaultLocaleDoc?.PackageName, .. docs.Select(d => d.PackageName)]);
        string? packageUrl = FirstNonEmpty([defaultLocaleDoc?.PackageUrl, .. docs.Select(d => d.PackageUrl)]);
        string? license = FirstNonEmpty([defaultLocaleDoc?.License, .. docs.Select(d => d.License)]);
        string? licenseUrl = FirstNonEmpty([defaultLocaleDoc?.LicenseUrl, .. docs.Select(d => d.LicenseUrl)]);
        string? shortDescription = FirstNonEmpty([defaultLocaleDoc?.ShortDescription, .. docs.Select(d => d.ShortDescription)]);
        string? description = FirstNonEmpty([defaultLocaleDoc?.Description, .. docs.Select(d => d.Description)]);
        string? moniker = FirstNonEmpty([defaultLocaleDoc?.Moniker, .. docs.Select(d => d.Moniker)]);
        List<string>? tags = defaultLocaleDoc?.Tags ?? docs.Select(d => d.Tags).FirstOrDefault(t => t is { Count: > 0 });

        List<OptionalLocaleDto> optionalLocales = docs
            .Where(d => string.Equals(d.ManifestType, "locale", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(d.PackageLocale))
            .Select(d => new OptionalLocaleDto
            {
                PackageLocale = d.PackageLocale!,
                Publisher = d.Publisher,
                PackageName = d.PackageName,
                License = d.License,
                ShortDescription = d.ShortDescription,
                Description = d.Description,
                Tags = d.Tags,
            })
            .ToList();

        List<YamlInstallerTemplate> installers = [];
        foreach (RawWinGetYaml doc in docs)
        {
            if (doc.Installers is not { Count: > 0 })
            {
                continue;
            }

            foreach (RawWinGetInstaller raw in doc.Installers)
            {
                installers.Add(new YamlInstallerTemplate
                {
                    InstallerUrl = raw.InstallerUrl,
                    InstallerSha256 = raw.InstallerSha256,
                    SignatureSha256 = raw.SignatureSha256,
                    Architecture = raw.Architecture,
                    InstallerType = raw.InstallerType ?? doc.InstallerType,
                    NestedInstallerType = raw.NestedInstallerType ?? doc.NestedInstallerType,
                    NestedInstallerFiles = raw.NestedInstallerFiles ?? doc.NestedInstallerFiles,
                    Scope = raw.Scope ?? doc.Scope,
                    InstallerLocale = raw.InstallerLocale ?? doc.InstallerLocale,
                    Platform = raw.Platform ?? doc.Platform,
                    MinimumOSVersion = raw.MinimumOSVersion ?? doc.MinimumOSVersion,
                    InstallModes = raw.InstallModes ?? doc.InstallModes,
                    InstallerSwitches = raw.InstallerSwitches ?? doc.InstallerSwitches,
                    InstallerSuccessCodes = raw.InstallerSuccessCodes ?? doc.InstallerSuccessCodes,
                    ExpectedReturnCodes = raw.ExpectedReturnCodes ?? doc.ExpectedReturnCodes,
                    UpgradeBehavior = raw.UpgradeBehavior ?? doc.UpgradeBehavior,
                    RepairBehavior = raw.RepairBehavior ?? doc.RepairBehavior,
                    ElevationRequirement = raw.ElevationRequirement ?? doc.ElevationRequirement,
                    Commands = raw.Commands ?? doc.Commands,
                    Protocols = raw.Protocols ?? doc.Protocols,
                    FileExtensions = raw.FileExtensions ?? doc.FileExtensions,
                    PackageFamilyName = raw.PackageFamilyName ?? doc.PackageFamilyName,
                    ProductCode = raw.ProductCode ?? doc.ProductCode,
                    Capabilities = raw.Capabilities ?? doc.Capabilities,
                    RestrictedCapabilities = raw.RestrictedCapabilities ?? doc.RestrictedCapabilities,
                    AppsAndFeaturesEntries = raw.AppsAndFeaturesEntries ?? doc.AppsAndFeaturesEntries,
                    Dependencies = raw.Dependencies ?? doc.Dependencies,
                    ArchiveBinariesDependOnPath = raw.ArchiveBinariesDependOnPath ?? doc.ArchiveBinariesDependOnPath,
                });
            }
        }

        return new ParsedWinGetYamlManifest
        {
            PackageIdentifier = packageIdentifier,
            PackageVersion = packageVersion,
            PackageLocale = packageLocale,
            Publisher = publisher,
            PublisherUrl = publisherUrl,
            PackageName = packageName,
            PackageUrl = packageUrl,
            License = license,
            LicenseUrl = licenseUrl,
            ShortDescription = shortDescription,
            Description = description,
            Moniker = moniker,
            Tags = tags,
            Locales = optionalLocales,
            Installers = installers,
        };
    }

    private static string? FirstNonEmpty(IEnumerable<string?> values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private sealed class RawWinGetYaml : RawWinGetInstaller
    {
        public string? PackageIdentifier { get; set; }
        public string? PackageVersion { get; set; }
        public string? PackageLocale { get; set; }
        public string? Publisher { get; set; }
        public string? PublisherUrl { get; set; }
        public string? PackageName { get; set; }
        public string? PackageUrl { get; set; }
        public string? License { get; set; }
        public string? LicenseUrl { get; set; }
        public string? ShortDescription { get; set; }
        public string? Description { get; set; }
        public string? Moniker { get; set; }
        public List<string>? Tags { get; set; }
        public string? ManifestType { get; set; }
        public List<RawWinGetInstaller>? Installers { get; set; }
    }

    private class RawWinGetInstaller
    {
        public string? InstallerUrl { get; set; }
        public string? InstallerSha256 { get; set; }
        public string? SignatureSha256 { get; set; }
        public string? Architecture { get; set; }
        public string? InstallerType { get; set; }
        public string? NestedInstallerType { get; set; }
        public List<NestedInstallerFileDto>? NestedInstallerFiles { get; set; }
        public string? Scope { get; set; }
        public string? InstallerLocale { get; set; }
        public List<string>? Platform { get; set; }
        public string? MinimumOSVersion { get; set; }
        public List<string>? InstallModes { get; set; }
        public InstallerSwitchesDto? InstallerSwitches { get; set; }
        public List<int>? InstallerSuccessCodes { get; set; }
        public List<ExpectedReturnCodeDto>? ExpectedReturnCodes { get; set; }
        public string? UpgradeBehavior { get; set; }
        public string? RepairBehavior { get; set; }
        public string? ElevationRequirement { get; set; }
        public List<string>? Commands { get; set; }
        public List<string>? Protocols { get; set; }
        public List<string>? FileExtensions { get; set; }
        public string? PackageFamilyName { get; set; }
        public string? ProductCode { get; set; }
        public List<string>? Capabilities { get; set; }
        public List<string>? RestrictedCapabilities { get; set; }
        public List<AppsAndFeaturesEntryDto>? AppsAndFeaturesEntries { get; set; }
        public DependenciesDto? Dependencies { get; set; }
        public bool? ArchiveBinariesDependOnPath { get; set; }
    }
}
