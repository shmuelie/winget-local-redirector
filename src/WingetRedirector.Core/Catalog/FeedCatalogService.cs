using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Inspection;
using WingetRedirector.Core.Models;
using WingetRedirector.Core.NuGet;

namespace WingetRedirector.Core.Catalog;

internal sealed class FeedCatalogService(
    IAdoFeedClient feedClient,
    IMetadataCache metadataCache,
    CompositeInstallerInspector inspector,
    ILogger<FeedCatalogService> logger)
{
    private static readonly string[] InstallableArchiveExtensions =
    [
        ".msixbundle", ".msix", ".appxbundle", ".appx", ".msi", ".exe", ".ttf", ".otf", ".ttc", ".otc",
    ];

    public async Task<List<ManifestSearchResponseItemDto>> SearchAsync(
        RedirectorOptions opts,
        ManifestSearchRequestDto request,
        int maxResults,
        CancellationToken cancellationToken)
    {
        List<ManifestSearchResponseItemDto> matches = [];
        IReadOnlyList<FeedCatalogEntry> entries = await GetEffectiveFeedPackagesAsync(opts, cancellationToken)
            .ConfigureAwait(false);

        foreach (FeedCatalogEntry entry in entries)
        {
            if (matches.Count >= maxResults)
            {
                break;
            }

            FeedPackageConfig pkg = entry.Package;
            AdoOrgContext org = ResolveOrg(opts, pkg);
            int top = Math.Max(1, pkg.VersionsCount ?? opts.BuildsPerPackage);
            IReadOnlyList<FeedPackageVersionInfo> versions = await GetVersionsCachedAsync(org, pkg, top, cancellationToken)
                .ConfigureAwait(false);

            if (versions.Count == 0)
            {
                continue;
            }

            FeedPackageVersionInfo latestVer = versions[0];
            FeedPackageMetadata? latestFeedMeta = await GetMetadataCachedAsync(org, pkg, latestVer, cancellationToken)
                .ConfigureAwait(false);
            ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
            ParsedWinGetYamlManifest? latestArchiveManifest = localYaml ?? await TryGetEmbeddedManifestAsync(org, pkg, latestVer, cancellationToken)
                .ConfigureAwait(false);
            DotnetToolPackageAnalysis? latestTool = (latestVer.Protocol == FeedProtocol.NuGet && pkg.Installers.Count == 0)
                ? await AnalyzeDotnetToolCachedAsync(org, pkg, latestVer, latestFeedMeta, cancellationToken).ConfigureAwait(false)
                : null;

            List<InspectedArtifactMetadata> cachedInspected = metadataCache
                .GetInspectedForPrefix(BuildInspectionKeyPrefix(org, pkg))
                .ToList();

            if (!MatchesSearchCriteria(pkg, latestFeedMeta, latestArchiveManifest, latestTool, cachedInspected, request))
            {
                continue;
            }

            List<ManifestSearchVersionDto> versionDtos = [];
            HashSet<string> seenVersions = new(StringComparer.OrdinalIgnoreCase);
            foreach (FeedPackageVersionInfo ver in versions)
            {
                ParsedWinGetYamlManifest? archiveManifest = localYaml ?? await TryGetEmbeddedManifestAsync(org, pkg, ver, cancellationToken)
                    .ConfigureAwait(false);

                string resolvedVersion = ResolveVersionString(pkg, ver, archiveManifest);
                if (!seenVersions.Add(resolvedVersion))
                {
                    continue;
                }

                List<InspectedArtifactMetadata> verInspected = [];
                foreach (FeedInstallerMappingConfig mapping in GetEffectiveInstallerMappings(pkg))
                {
                    string key = BuildInspectionCacheKey(org, pkg, ver, mapping);
                    if (metadataCache.TryGetInspectedMetadata(key, out InspectedArtifactMetadata? cached) && cached is not null)
                    {
                        verInspected.Add(cached);
                    }
                }

                List<string> pfns = CollectDistinct(
                    pkg.Installers.Select(i => i.PackageFamilyName)
                        .Concat(archiveManifest?.Installers.Select(i => i.PackageFamilyName) ?? [])
                        .Concat(verInspected.Select(m => m.PackageFamilyName)));
                List<string> productCodes = CollectDistinct(
                    pkg.Installers.Select(i => i.ProductCode)
                        .Concat(archiveManifest?.Installers.Select(i => i.ProductCode) ?? [])
                        .Concat(verInspected.Select(m => m.ProductCode))
                        .Concat(archiveManifest?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.ProductCode) ?? []));
                List<string> upgradeCodes = CollectDistinct(
                    pkg.Installers.Select(i => i.UpgradeCode)
                        .Concat(archiveManifest?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.UpgradeCode) ?? [])
                        .Concat(verInspected.Select(m => m.UpgradeCode)));
                List<string> arpVersions = CollectDistinct(
                    pkg.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion)
                        .Concat(archiveManifest?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion) ?? [])
                        .Concat(verInspected.SelectMany(m => m.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion)));

                versionDtos.Add(new ManifestSearchVersionDto
                {
                    PackageVersion = resolvedVersion,
                    Channel = null,
                    PackageFamilyNames = pfns.Count > 0 ? pfns : null,
                    ProductCodes = productCodes.Count > 0 ? productCodes : null,
                    UpgradeCodes = upgradeCodes.Count > 0 ? upgradeCodes : null,
                    AppsAndFeaturesEntryVersions = arpVersions.Count > 0 ? arpVersions : null,
                });
            }

            if (versionDtos.Count == 0)
            {
                continue;
            }

            string? firstCachedName = cachedInspected.Select(m => m.PackageName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            string? firstCachedPub = cachedInspected.Select(m => m.Publisher).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

            matches.Add(new ManifestSearchResponseItemDto
            {
                PackageIdentifier = pkg.PackageIdentifier,
                PackageName = pkg.PackageName ?? latestArchiveManifest?.PackageName ?? latestFeedMeta?.PackageName ?? firstCachedName ?? pkg.PackageIdentifier,
                Publisher = pkg.Publisher ?? latestArchiveManifest?.Publisher ?? latestFeedMeta?.Publisher ?? firstCachedPub ?? "Unknown",
                Versions = versionDtos,
            });
        }

        return matches;
    }

    public async Task<ManifestSingleResponseDto?> GetManifestAsync(
        RedirectorOptions opts,
        string packageIdentifier,
        string? versionFilter,
        string? channel,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        FeedCatalogEntry? entry = await FindFeedPackageAsync(opts, packageIdentifier, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        FeedPackageConfig pkg = entry.Package;
        if (!string.IsNullOrWhiteSpace(channel) && !string.Equals(pkg.Channel, channel, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        AdoOrgContext org = ResolveOrg(opts, pkg);
        int top = Math.Max(1, pkg.VersionsCount ?? opts.BuildsPerPackage);
        IReadOnlyList<FeedPackageVersionInfo> versions = await GetVersionsCachedAsync(org, pkg, top, cancellationToken)
            .ConfigureAwait(false);

        if (versions.Count == 0)
        {
            return null;
        }

        ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
        List<PackageVersionDto> versionDtos = [];
        HashSet<string> seenVersions = new(StringComparer.OrdinalIgnoreCase);

        foreach (FeedPackageVersionInfo ver in versions)
        {
            ParsedWinGetYamlManifest? archiveManifest = localYaml ?? await TryGetEmbeddedManifestAsync(org, pkg, ver, cancellationToken)
                .ConfigureAwait(false);

            string resolvedVersion = ResolveVersionString(pkg, ver, archiveManifest);
            if (!string.IsNullOrWhiteSpace(versionFilter) && !string.Equals(resolvedVersion, versionFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FeedPackageMetadata? feedMeta = await GetMetadataCachedAsync(org, pkg, ver, cancellationToken)
                .ConfigureAwait(false);

            List<InstallerDto>? dotnetToolInstallers = null;
            if (ver.Protocol == FeedProtocol.NuGet && pkg.Installers.Count == 0)
            {
                dotnetToolInstallers = await TryResolveDotnetToolInstallerDtosAsync(
                    org,
                    pkg,
                    ver,
                    resolvedVersion,
                    feedMeta,
                    archiveManifest,
                    baseUrl,
                    opts.CallerHeaderSecret,
                    cancellationToken).ConfigureAwait(false);
            }

            List<InstallerDto> installerDtos;
            string? firstName = null;
            string? firstPub = null;
            if (dotnetToolInstallers is { Count: > 0 })
            {
                installerDtos = dotnetToolInstallers;
            }
            else
            {
                List<ResolvedFeedInstaller> resolvedInstallers = await ResolveAndInspectInstallersAsync(
                    org,
                    pkg,
                    ver,
                    archiveManifest,
                    cancellationToken).ConfigureAwait(false);

                if (resolvedInstallers.Count == 0)
                {
                    continue;
                }

                installerDtos = resolvedInstallers
                    .Select(r => BuildInstallerDto(pkg, ver, resolvedVersion, r, baseUrl, opts.CallerHeaderSecret))
                    .ToList();
                firstName = resolvedInstallers.Select(r => r.Inspected.PackageName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
                firstPub = resolvedInstallers.Select(r => r.Inspected.Publisher).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            }

            if (!seenVersions.Add(resolvedVersion))
            {
                continue;
            }

            versionDtos.Add(new PackageVersionDto
            {
                PackageVersion = resolvedVersion,
                Channel = null,
                DefaultLocale = new DefaultLocaleDto
                {
                    PackageLocale = pkg.PackageLocale ?? archiveManifest?.PackageLocale ?? "en-US",
                    Publisher = pkg.Publisher ?? archiveManifest?.Publisher ?? feedMeta?.Publisher ?? firstPub ?? "Unknown",
                    PublisherUrl = pkg.PublisherUrl ?? archiveManifest?.PublisherUrl,
                    PackageName = pkg.PackageName ?? archiveManifest?.PackageName ?? feedMeta?.PackageName ?? firstName ?? pkg.PackageIdentifier,
                    PackageUrl = pkg.PackageUrl ?? archiveManifest?.PackageUrl ?? feedMeta?.PackageUrl,
                    License = pkg.License ?? archiveManifest?.License ?? feedMeta?.License ?? "Proprietary",
                    LicenseUrl = pkg.LicenseUrl ?? archiveManifest?.LicenseUrl ?? feedMeta?.LicenseUrl,
                    ShortDescription = pkg.ShortDescription ?? archiveManifest?.ShortDescription ?? feedMeta?.ShortDescription ?? $"Feed package {pkg.FeedPackageName} from {pkg.Feed}",
                    Description = pkg.Description ?? archiveManifest?.Description ?? feedMeta?.Description,
                    Moniker = pkg.Moniker ?? archiveManifest?.Moniker,
                    Tags = pkg.Tags ?? archiveManifest?.Tags ?? feedMeta?.Tags?.ToList(),
                },
                Locales = archiveManifest?.Locales is { Count: > 0 } ? archiveManifest.Locales : null,
                Installers = installerDtos,
            });
        }

        if (versionDtos.Count == 0)
        {
            return null;
        }

        return new ManifestSingleResponseDto
        {
            Data = new PackageManifestDto
            {
                PackageIdentifier = pkg.PackageIdentifier,
                Versions = versionDtos,
            },
            UnsupportedQueryParameters = ["Channel", "Market"],
        };
    }

    public async Task<ArtifactDownloadPlan?> PrepareArtifactDownloadAsync(
        RedirectorOptions opts,
        string packageIdentifier,
        string version,
        string installerKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(installerKey))
        {
            return null;
        }

        FeedCatalogEntry? entry = await FindFeedPackageAsync(opts, packageIdentifier, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        FeedPackageConfig pkg = entry.Package;
        AdoOrgContext org = ResolveOrg(opts, pkg);
        int top = Math.Max(1, pkg.VersionsCount ?? opts.BuildsPerPackage);
        IReadOnlyList<FeedPackageVersionInfo> versions = await GetVersionsCachedAsync(org, pkg, top, cancellationToken)
            .ConfigureAwait(false);

        ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
        FeedPackageVersionInfo? matchedVersion = null;
        foreach (FeedPackageVersionInfo ver in versions)
        {
            ParsedWinGetYamlManifest? archiveManifest = localYaml ?? await TryGetEmbeddedManifestAsync(org, pkg, ver, cancellationToken)
                .ConfigureAwait(false);
            string resolvedVersion = ResolveVersionString(pkg, ver, archiveManifest);
            if (string.Equals(resolvedVersion, version, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ver.NormalizedVersion, version, StringComparison.OrdinalIgnoreCase))
            {
                matchedVersion = ver;
                break;
            }
        }

        if (matchedVersion is null)
        {
            return null;
        }

        if (matchedVersion.Protocol == FeedProtocol.NuGet && pkg.Installers.Count == 0)
        {
            FeedPackageMetadata? meta = await GetMetadataCachedAsync(org, pkg, matchedVersion, cancellationToken).ConfigureAwait(false);
            DotnetToolPackageAnalysis tool = await AnalyzeDotnetToolCachedAsync(org, pkg, matchedVersion, meta, cancellationToken).ConfigureAwait(false);
            DotnetToolResolvedTarget? toolTarget = tool.Targets.FirstOrDefault(t =>
                string.Equals(t.TargetKey, installerKey, StringComparison.OrdinalIgnoreCase));
            if (toolTarget is not null)
            {
                string toolCacheKey = BuildDotnetToolInspectionCacheKey(org, pkg, matchedVersion, toolTarget);
                long? toolLen = metadataCache.TryGetInspectedMetadata(toolCacheKey, out InspectedArtifactMetadata? cachedTool) ? cachedTool?.SizeBytes : null;
                List<DeterministicZipInput> toolInputs = DotnetToolPackageResolver.BuildZipInputs(
                    toolTarget,
                    async (srcPkgId, path, ct) =>
                    {
                        FeedPackageVersionInfo srcVer = CreateSiblingVersionInfo(matchedVersion, srcPkgId);
                        return (await feedClient.OpenArchiveEntryStreamAsync(org, pkg.Project, pkg.Feed, srcVer, path, ct).ConfigureAwait(false)).Stream;
                    });
                return new ArtifactDownloadPlan(
                    $"{pkg.PackageIdentifier}-{matchedVersion.NormalizedVersion}-{toolTarget.Architecture}.zip",
                    toolLen,
                    (dest, ct) => DeterministicZipBuilder.WriteDeterministicZipAsync(dest, toolInputs, ct));
            }
        }

        List<FeedInstallerTarget> targets = await ResolveInstallerTargetsAsync(org, pkg, matchedVersion, cancellationToken)
            .ConfigureAwait(false);
        FeedInstallerTarget? target = targets.FirstOrDefault(t =>
            string.Equals(t.TargetKey, installerKey, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return null;
        }

        if (target.SingleEntry is { } singleEntry)
        {
            string fileName = Path.GetFileName(singleEntry.Path);
            return new ArtifactDownloadPlan(
                fileName,
                singleEntry.Size,
                async (dest, ct) =>
                {
                    await using AdoFileStreamResult res = await feedClient
                        .OpenArchiveEntryStreamAsync(org, pkg.Project, pkg.Feed, matchedVersion, singleEntry.Path, ct)
                        .ConfigureAwait(false);
                    await res.Stream.CopyToAsync(dest, ct).ConfigureAwait(false);
                });
        }

        if (target.SynthesizedZipEntries is { Count: > 0 } zipEntries)
        {
            string cacheKey = BuildInspectionCacheKey(org, pkg, matchedVersion, target.Mapping);
            long? length = metadataCache.TryGetInspectedMetadata(cacheKey, out InspectedArtifactMetadata? cached) ? cached?.SizeBytes : null;
            List<DeterministicZipInput> inputs = BuildDeterministicZipInputs(org, pkg, matchedVersion, zipEntries, target.PrefixToStrip);
            string zipName = $"{pkg.PackageIdentifier}-{matchedVersion.NormalizedVersion}.zip";
            return new ArtifactDownloadPlan(
                zipName,
                length,
                (dest, ct) => DeterministicZipBuilder.WriteDeterministicZipAsync(dest, inputs, ct));
        }

        string wholeCacheKey = BuildInspectionCacheKey(org, pkg, matchedVersion, target.Mapping);
        long? wholeLength = target.WholeArchiveSize
            ?? (metadataCache.TryGetInspectedMetadata(wholeCacheKey, out InspectedArtifactMetadata? wholeCached) ? wholeCached?.SizeBytes : null);

        return new ArtifactDownloadPlan(
            $"{pkg.PackageIdentifier}-{matchedVersion.NormalizedVersion}.zip",
            wholeLength,
            async (dest, ct) =>
            {
                await using AdoFileStreamResult res = await feedClient
                    .OpenPackageArchiveStreamAsync(org, pkg.Project, pkg.Feed, matchedVersion, ct)
                    .ConfigureAwait(false);
                await res.Stream.CopyToAsync(dest, ct).ConfigureAwait(false);
            });
    }

    private async Task<FeedCatalogEntry?> FindFeedPackageAsync(
        RedirectorOptions opts,
        string packageIdentifier,
        CancellationToken cancellationToken)
    {
        FeedPackageConfig? explicitPkg = opts.FeedPackages.FirstOrDefault(p =>
            string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
        if (explicitPkg is not null)
        {
            return new FeedCatalogEntry(explicitPkg);
        }

        if (opts.FeedSources.Count == 0)
        {
            return null;
        }

        IReadOnlyList<FeedCatalogEntry> all = await GetEffectiveFeedPackagesAsync(opts, cancellationToken)
            .ConfigureAwait(false);
        return all.FirstOrDefault(e =>
            string.Equals(e.Package.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyList<FeedCatalogEntry>> GetEffectiveFeedPackagesAsync(
        RedirectorOptions opts,
        CancellationToken cancellationToken)
    {
        List<FeedCatalogEntry> entries = opts.FeedPackages
            .Select(p => new FeedCatalogEntry(p))
            .ToList();

        if (opts.FeedSources.Count == 0)
        {
            return entries;
        }

        HashSet<string> claimedIds = opts.Packages
            .Select(p => p.PackageIdentifier)
            .Concat(opts.FeedPackages.Select(p => p.PackageIdentifier))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (FeedSourceConfig source in opts.FeedSources)
        {
            try
            {
                AdoOrgContext org = new(source.Organization ?? opts.DefaultOrganization, source.TenantId ?? opts.DefaultTenantId);
                int requestedTop = source.MaxPackages;
                bool packageFiltersEnabled =
                    !string.IsNullOrWhiteSpace(source.PackageNamePattern)
                    || !string.IsNullOrWhiteSpace(source.VersionPattern)
                    || !string.IsNullOrWhiteSpace(source.ExcludeVersionPattern)
                    || !string.IsNullOrWhiteSpace(source.VersionFilterRegex)
                    || source.AllowedPackageIdentifiers is { Count: > 0 }
                    || source.ExcludedPackageIdentifiers is { Count: > 0 };

                if (packageFiltersEnabled)
                {
                    requestedTop = Math.Min(Math.Max(source.MaxPackages * 4, source.MaxPackages + 20), 500);
                }

                string listKey = string.Join(
                    "|",
                    "feed-list",
                    org.OrganizationUrl,
                    source.Project ?? string.Empty,
                    source.Feed,
                    source.Protocol.ToString(),
                    source.PackageNameQuery ?? string.Empty,
                    source.MaxPackages.ToString(),
                    requestedTop.ToString(),
                    source.PackageNamePattern ?? string.Empty,
                    source.VersionPattern ?? string.Empty,
                    source.ExcludeVersionPattern ?? string.Empty,
                    source.VersionFilterRegex ?? string.Empty,
                    JoinPatterns(source.AllowedPackageIdentifiers),
                    JoinPatterns(source.ExcludedPackageIdentifiers));

                IReadOnlyList<FeedPackageSummary> packages = await metadataCache.GetOrFetchFeedPackagesAsync(
                    listKey,
                    ct => feedClient.ListFeedPackagesAsync(org, source.Project, source.Feed, source.Protocol, source.PackageNameQuery, requestedTop, ct),
                    cancellationToken).ConfigureAwait(false);

                int discoveredForSource = 0;
                foreach (FeedPackageSummary summary in packages)
                {
                    if (discoveredForSource >= source.MaxPackages)
                    {
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(source.PackageNamePattern)
                        && !FileSystemName.MatchesSimpleExpression(source.PackageNamePattern, summary.Name, ignoreCase: true))
                    {
                        continue;
                    }

                    FeedPackageVersionInfo? latestVer = summary.Versions
                        .Where(v => source.IncludeUnlisted || v.IsListed)
                        .Where(v => source.IncludePrerelease || !AdoFeedClient.IsPrereleaseVersion(summary.Protocol, v.NormalizedVersion))
                        .Where(v => MatchesVersionFilters(source.VersionPattern, source.ExcludeVersionPattern, source.VersionFilterRegex, v.Version))
                        .OrderByDescending(v => v.PublishDate ?? DateTimeOffset.MinValue)
                        .FirstOrDefault();

                    if (latestVer is null)
                    {
                        continue;
                    }

                    string candidateId = BuildDiscoveredPackageIdentifier(source.PackageIdentifierPrefix, summary.Name);
                    if (source.AllowedPackageIdentifiers is { Count: > 0 } allowList
                        && !allowList.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, candidateId, ignoreCase: true)))
                    {
                        continue;
                    }

                    if (source.ExcludedPackageIdentifiers is { Count: > 0 } blockList
                        && blockList.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, candidateId, ignoreCase: true)))
                    {
                        continue;
                    }

                    if (claimedIds.Contains(candidateId))
                    {
                        continue;
                    }

                    var synthetic = new FeedPackageConfig
                    {
                        PackageIdentifier = candidateId,
                        Organization = source.Organization,
                        TenantId = source.TenantId,
                        Project = source.Project,
                        Feed = source.Feed,
                        FeedPackageName = summary.Name,
                        Protocol = summary.Protocol,
                        Channel = source.Channel,
                        VersionsCount = source.VersionsCount,
                        VersionPattern = source.VersionPattern,
                        ExcludeVersionPattern = source.ExcludeVersionPattern,
                        VersionFilterRegex = source.VersionFilterRegex,
                        IncludePrerelease = source.IncludePrerelease,
                        IncludeUnlisted = source.IncludeUnlisted,
                        TrustManifestHashes = source.TrustManifestHashes,
                    };

                    // Filter out pure library packages (and standalone DotnetToolRidPackage sub-packages) that contain neither an embedded WinGet manifest, a DotnetTool, nor a Windows binary/installer.
                    if (latestVer.Protocol == FeedProtocol.NuGet)
                    {
                        FeedPackageMetadata? latestMeta = await GetMetadataCachedAsync(org, synthetic, latestVer, cancellationToken)
                            .ConfigureAwait(false);
                        if (DotnetToolInspector.IsDotnetToolRidPackage(latestMeta?.PackageTypes)
                            && !DotnetToolInspector.HasPackageType(latestMeta?.PackageTypes, DotnetToolInspector.DotnetToolPackageType))
                        {
                            continue;
                        }
                    }

                    ParsedWinGetYamlManifest? embedded = await TryGetEmbeddedManifestAsync(org, synthetic, latestVer, cancellationToken)
                        .ConfigureAwait(false);
                    if (embedded is null)
                    {
                        bool isDotnetTool = false;
                        if (latestVer.Protocol == FeedProtocol.NuGet)
                        {
                            FeedPackageMetadata? latestMeta = await GetMetadataCachedAsync(org, synthetic, latestVer, cancellationToken)
                                .ConfigureAwait(false);
                            DotnetToolPackageAnalysis analysis = await AnalyzeDotnetToolCachedAsync(org, synthetic, latestVer, latestMeta, cancellationToken)
                                .ConfigureAwait(false);
                            isDotnetTool = analysis.IsDotnetTool && analysis.Targets.Count > 0;
                        }

                        if (!isDotnetTool)
                        {
                            IReadOnlyList<FeedArchiveFileEntry> files = await ListArchiveFilesCachedAsync(org, synthetic, latestVer, cancellationToken)
                                .ConfigureAwait(false);
                            bool hasInstallable = files.Any(f => InstallableArchiveExtensions.Any(ext => f.Path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)));
                            if (!hasInstallable)
                            {
                                continue;
                            }
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(embedded.PackageIdentifier))
                    {
                        synthetic.PackageIdentifier = embedded.PackageIdentifier;
                        if (source.AllowedPackageIdentifiers is { Count: > 0 } allowList2
                            && !allowList2.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, synthetic.PackageIdentifier, ignoreCase: true)))
                        {
                            continue;
                        }

                        if (source.ExcludedPackageIdentifiers is { Count: > 0 } blockList2
                            && blockList2.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, synthetic.PackageIdentifier, ignoreCase: true)))
                        {
                            continue;
                        }
                        if (claimedIds.Contains(synthetic.PackageIdentifier))
                        {
                            continue;
                        }
                    }

                    claimedIds.Add(synthetic.PackageIdentifier);
                    entries.Add(new FeedCatalogEntry(synthetic));
                    discoveredForSource++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    ex,
                    "Feed auto-discovery failed for {Project}/{Feed}; continuing with remaining sources.",
                    source.Project ?? "<org>", source.Feed);
            }
        }

        return entries;
    }

    private async Task<List<ResolvedFeedInstaller>> ResolveAndInspectInstallersAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        ParsedWinGetYamlManifest? archiveManifest,
        CancellationToken cancellationToken)
    {
        List<FeedInstallerTarget> targets = await ResolveInstallerTargetsAsync(org, pkg, versionInfo, cancellationToken)
            .ConfigureAwait(false);

        List<ResolvedFeedInstaller> results = [];
        foreach (FeedInstallerTarget target in targets)
        {
            string cacheKey = BuildInspectionCacheKey(org, pkg, versionInfo, target.Mapping);
            InspectedArtifactMetadata inspected;
            try
            {
                inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                    cacheKey,
                    ct => InspectTargetAsync(org, pkg, versionInfo, target, ct),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException ex)
            {
                logger.LogWarning(
                    ex,
                    "Skipping feed installer '{PackageIdentifier}' {Version} due to missing nested installer file.",
                    pkg.PackageIdentifier, versionInfo.NormalizedVersion);
                continue;
            }

            YamlInstallerTemplate? yamlMatch = MatchYamlInstaller(archiveManifest, target.Mapping, inspected);
            results.Add(new ResolvedFeedInstaller(target.Mapping, target.TargetKey, inspected, yamlMatch, target.PrimaryPath));
        }

        return results;
    }

    private async Task<InspectedArtifactMetadata> InspectTargetAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        FeedInstallerTarget target,
        CancellationToken cancellationToken)
    {
        InstallerMappingConfig inspectorMapping = ToInspectorMapping(pkg.Feed, target.Mapping);

        if (target.SingleEntry is { } singleEntry)
        {
            await using AdoFileStreamResult res = await feedClient
                .OpenArchiveEntryStreamAsync(org, pkg.Project, pkg.Feed, versionInfo, singleEntry.Path, cancellationToken)
                .ConfigureAwait(false);
            return await inspector.InspectStreamAsync(
                res.Stream,
                Path.GetFileName(singleEntry.Path),
                inspectorMapping,
                cancellationToken).ConfigureAwait(false);
        }

        if (target.SynthesizedZipEntries is { Count: > 0 } zipEntries)
        {
            List<DeterministicZipInput> inputs = BuildDeterministicZipInputs(org, pkg, versionInfo, zipEntries, target.PrefixToStrip);
            string tempZipPath = Path.Combine(Path.GetTempPath(), $"winget-feedzip-{Guid.NewGuid():N}.zip");
            try
            {
                await using (FileStream fs = new(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await DeterministicZipBuilder.WriteDeterministicZipAsync(fs, inputs, cancellationToken).ConfigureAwait(false);
                }

                await using FileStream readStream = File.OpenRead(tempZipPath);
                return await inspector.InspectStreamAsync(
                    readStream,
                    $"{pkg.PackageIdentifier}.zip",
                    inspectorMapping,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try { File.Delete(tempZipPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        await using AdoFileStreamResult archiveRes = await feedClient
            .OpenPackageArchiveStreamAsync(org, pkg.Project, pkg.Feed, versionInfo, cancellationToken)
            .ConfigureAwait(false);
        return await inspector.InspectStreamAsync(
            archiveRes.Stream,
            $"{pkg.PackageIdentifier}.zip",
            inspectorMapping,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<FeedInstallerTarget>> ResolveInstallerTargetsAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<FeedInstallerMappingConfig> mappings = GetEffectiveInstallerMappings(pkg);
        IReadOnlyList<FeedArchiveFileEntry>? cachedFiles = null;
        FeedArchiveKind? cachedKind = null;

        List<FeedInstallerTarget> targets = [];
        foreach (FeedInstallerMappingConfig mapping in mappings)
        {
            if (!string.IsNullOrWhiteSpace(mapping.FolderPath))
            {
                cachedFiles ??= await ListArchiveFilesCachedAsync(org, pkg, versionInfo, cancellationToken).ConfigureAwait(false);
                string prefix = NormalizeFolderPrefix(mapping.FolderPath);
                List<FeedArchiveFileEntry> folderFiles = cachedFiles
                    .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && FileSystemName.MatchesSimpleExpression(mapping.FolderFilePattern, Path.GetFileName(f.Path)))
                    .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (folderFiles.Count == 0)
                {
                    logger.LogWarning(
                        "Feed FolderPath '{FolderPath}' matched no files in {Package}@{Version}.",
                        mapping.FolderPath, pkg.FeedPackageName, versionInfo.NormalizedVersion);
                    continue;
                }

                string targetKey = BuildStableTargetKey(pkg.Feed, pkg.FeedPackageName, $"folder:{mapping.FolderPath}:{mapping.FolderFilePattern}");
                targets.Add(new FeedInstallerTarget(
                    mapping,
                    targetKey,
                    SingleEntry: null,
                    SynthesizedZipEntries: folderFiles,
                    PrefixToStrip: prefix,
                    WholeArchiveSize: null,
                    PrimaryPath: folderFiles[0].Path));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(mapping.FilePath) || !string.IsNullOrWhiteSpace(mapping.FilePattern))
            {
                cachedFiles ??= await ListArchiveFilesCachedAsync(org, pkg, versionInfo, cancellationToken).ConfigureAwait(false);
                FeedArchiveFileEntry? matched = MatchSingleFile(cachedFiles, mapping.FilePath, mapping.FilePattern);
                if (matched is null)
                {
                    logger.LogWarning(
                        "Feed selector '{Selector}' matched no file in {Package}@{Version}.",
                        mapping.FilePath ?? mapping.FilePattern, pkg.FeedPackageName, versionInfo.NormalizedVersion);
                    continue;
                }

                string targetKey = BuildStableTargetKey(pkg.Feed, pkg.FeedPackageName, matched.Path);
                targets.Add(new FeedInstallerTarget(
                    mapping,
                    targetKey,
                    SingleEntry: matched,
                    SynthesizedZipEntries: null,
                    PrefixToStrip: null,
                    WholeArchiveSize: null,
                    PrimaryPath: matched.Path));
                continue;
            }

            cachedKind ??= await feedClient.GetArchiveKindAsync(org, pkg.Project, pkg.Feed, versionInfo, cancellationToken).ConfigureAwait(false);
            if (cachedKind == FeedArchiveKind.TarGz)
            {
                cachedFiles ??= await ListArchiveFilesCachedAsync(org, pkg, versionInfo, cancellationToken).ConfigureAwait(false);
                List<FeedArchiveFileEntry> tarEntries = cachedFiles
                    .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (tarEntries.Count == 0)
                {
                    continue;
                }

                string? rootPrefixToStrip = mapping.StripArchiveRoot
                    ? DetectCommonRootPrefix(tarEntries)
                    : null;
                string targetKey = BuildStableTargetKey(pkg.Feed, pkg.FeedPackageName, $"targz-zip:{mapping.StripArchiveRoot}:{mapping.Architecture ?? ""}");
                targets.Add(new FeedInstallerTarget(
                    mapping,
                    targetKey,
                    SingleEntry: null,
                    SynthesizedZipEntries: tarEntries,
                    PrefixToStrip: rootPrefixToStrip,
                    WholeArchiveSize: null,
                    PrimaryPath: $"{pkg.FeedPackageName}.zip"));
            }
            else
            {
                string targetKey = BuildStableTargetKey(pkg.Feed, pkg.FeedPackageName, $"whole:{mapping.Architecture ?? ""}:{mapping.InstallerType ?? "zip"}");
                targets.Add(new FeedInstallerTarget(
                    mapping,
                    targetKey,
                    SingleEntry: null,
                    SynthesizedZipEntries: null,
                    PrefixToStrip: null,
                    WholeArchiveSize: null,
                    PrimaryPath: $"{pkg.FeedPackageName}.zip"));
            }
        }

        return targets;
    }

    private List<DeterministicZipInput> BuildDeterministicZipInputs(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        IReadOnlyList<FeedArchiveFileEntry> entries,
        string? prefixToStrip)
    {
        return entries
            .Select(entry =>
            {
                string rel = !string.IsNullOrEmpty(prefixToStrip) && entry.Path.StartsWith(prefixToStrip, StringComparison.OrdinalIgnoreCase)
                    ? entry.Path[prefixToStrip.Length..]
                    : entry.Path.TrimStart('/');
                return new DeterministicZipInput(
                    rel,
                    async ct => (await feedClient.OpenArchiveEntryStreamAsync(org, pkg.Project, pkg.Feed, versionInfo, entry.Path, ct).ConfigureAwait(false)).Stream);
            })
            .ToList();
    }

    private Task<IReadOnlyList<FeedPackageVersionInfo>> GetVersionsCachedAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        int top,
        CancellationToken cancellationToken)
    {
        bool hasVersionFilters = !string.IsNullOrWhiteSpace(pkg.VersionPattern)
            || !string.IsNullOrWhiteSpace(pkg.ExcludeVersionPattern)
            || !string.IsNullOrWhiteSpace(pkg.VersionFilterRegex);
        int fetchTop = hasVersionFilters
            ? Math.Min(Math.Max(top * 4, top + 20), 400)
            : top;

        string key = $"feed-vers|{org.OrganizationUrl}|{pkg.Project ?? ""}|{pkg.Feed}|{pkg.FeedPackageName}|{pkg.Protocol}|{pkg.IncludePrerelease}|{pkg.IncludeUnlisted}|{top}|{fetchTop}|{pkg.VersionPattern ?? ""}|{pkg.ExcludeVersionPattern ?? ""}|{pkg.VersionFilterRegex ?? ""}";
        return metadataCache.GetOrFetchFeedVersionsAsync(
            key,
            async ct =>
            {
                IReadOnlyList<FeedPackageVersionInfo> raw = await feedClient
                    .GetPackageVersionsAsync(org, pkg.Project, pkg.Feed, pkg.FeedPackageName, pkg.Protocol, pkg.IncludePrerelease, pkg.IncludeUnlisted, fetchTop, ct)
                    .ConfigureAwait(false);

                if (!hasVersionFilters)
                {
                    return raw;
                }

                return raw
                    .Where(v => MatchesVersionFilters(pkg.VersionPattern, pkg.ExcludeVersionPattern, pkg.VersionFilterRegex, v.Version))
                    .Take(top)
                    .ToList();
            },
            cancellationToken);
    }

    private Task<IReadOnlyList<FeedArchiveFileEntry>> ListArchiveFilesCachedAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken)
    {
        string key = $"feed-files|{org.OrganizationUrl}|{pkg.Project ?? ""}|{pkg.Feed}|{versionInfo.Protocol}|{pkg.FeedPackageName}|{versionInfo.NormalizedVersion}";
        return metadataCache.GetOrListFeedArchiveFilesAsync(
            key,
            ct => feedClient.ListArchiveFilesAsync(org, pkg.Project, pkg.Feed, versionInfo, ct),
            cancellationToken);
    }

    private async Task<FeedPackageMetadata?> GetMetadataCachedAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken)
    {
        string key = $"feed-meta|{org.OrganizationUrl}|{pkg.Project ?? ""}|{pkg.Feed}|{versionInfo.Protocol}|{pkg.FeedPackageName}|{versionInfo.NormalizedVersion}";
        MetadataCacheBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
            key,
            async ct => new MetadataCacheBox(await feedClient.GetPackageMetadataAsync(org, pkg.Project, pkg.Feed, versionInfo, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private async Task<ParsedWinGetYamlManifest?> TryGetEmbeddedManifestAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        CancellationToken cancellationToken)
    {
        string key = $"feed-winget-yaml|{org.OrganizationUrl}|{pkg.Project ?? ""}|{pkg.Feed}|{pkg.FeedPackageName}|{versionInfo.NormalizedVersion}";
        ManifestCacheBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
            key,
            async ct =>
            {
                IReadOnlyList<FeedArchiveFileEntry> files = await ListArchiveFilesCachedAsync(org, pkg, versionInfo, ct).ConfigureAwait(false);
                List<FeedArchiveFileEntry> manifestFiles = files
                    .Where(f => WinGetYamlManifestLoader.IsSupportedManifestFile(f.Path)
                        && (f.Path.Contains("/winget/", StringComparison.OrdinalIgnoreCase)
                            || f.Path.StartsWith("/winget/", StringComparison.OrdinalIgnoreCase)
                            || f.Path.EndsWith(".installer.yaml", StringComparison.OrdinalIgnoreCase)
                            || f.Path.EndsWith(".installer.yml", StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (manifestFiles.Count == 0)
                {
                    return new ManifestCacheBox(null);
                }

                List<(string FileName, string Content)> loaded = [];
                foreach (FeedArchiveFileEntry mf in manifestFiles)
                {
                    await using AdoFileStreamResult res = await feedClient
                        .OpenArchiveEntryStreamAsync(org, pkg.Project, pkg.Feed, versionInfo, mf.Path, ct)
                        .ConfigureAwait(false);
                    using var reader = new StreamReader(res.Stream, Encoding.UTF8);
                    loaded.Add((Path.GetFileName(mf.Path), await reader.ReadToEndAsync(ct).ConfigureAwait(false)));
                }

                IReadOnlyList<ParsedWinGetYamlManifest> parsed = WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage(loaded, logger);
                return new ManifestCacheBox(parsed.FirstOrDefault());
            },
            cancellationToken).ConfigureAwait(false);

        return box.Value;
    }

    private static InstallerDto BuildInstallerDto(
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        string resolvedVersion,
        ResolvedFeedInstaller entry,
        string baseUrl,
        string? callerHeaderSecret)
    {
        FeedInstallerMappingConfig cfg = entry.Mapping;
        InspectedArtifactMetadata inspected = entry.Inspected;
        YamlInstallerTemplate? yaml = entry.Yaml;

        string installerType = cfg.InstallerType ?? yaml?.InstallerType ?? inspected.InstallerType ?? InferInstallerType(entry.PrimaryPath);
        string architecture = cfg.Architecture ?? yaml?.Architecture ?? inspected.Architecture ?? "neutral";
        string url = $"{baseUrl.TrimEnd('/')}/feed-artifacts/{Uri.EscapeDataString(pkg.PackageIdentifier)}/{Uri.EscapeDataString(resolvedVersion)}/{entry.TargetKey}";
        if (!string.IsNullOrEmpty(callerHeaderSecret))
        {
            long expires = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds();
            string sig = ArtifactUrlSignature.SignFeed(callerHeaderSecret, pkg.PackageIdentifier, resolvedVersion, entry.TargetKey, expires);
            url = $"{url}?sig={sig}&exp={expires}";
        }

        return new InstallerDto
        {
            InstallerIdentifier = $"{architecture}-{installerType}-{entry.TargetKey}",
            InstallerSha256 = inspected.InstallerSha256,
            InstallerUrl = url,
            Architecture = architecture,
            InstallerLocale = cfg.InstallerLocale ?? yaml?.InstallerLocale,
            Platform = cfg.Platform ?? yaml?.Platform,
            MinimumOSVersion = cfg.MinimumOSVersion ?? yaml?.MinimumOSVersion ?? inspected.MinimumOSVersion,
            InstallerType = installerType,
            Scope = cfg.Scope ?? yaml?.Scope,
            SignatureSha256 = inspected.SignatureSha256,
            InstallModes = cfg.InstallModes ?? yaml?.InstallModes,
            InstallerSwitches = cfg.InstallerSwitches ?? yaml?.InstallerSwitches,
            InstallerSuccessCodes = cfg.InstallerSuccessCodes ?? yaml?.InstallerSuccessCodes,
            ExpectedReturnCodes = cfg.ExpectedReturnCodes ?? yaml?.ExpectedReturnCodes,
            UpgradeBehavior = cfg.UpgradeBehavior ?? yaml?.UpgradeBehavior,
            RepairBehavior = cfg.RepairBehavior ?? yaml?.RepairBehavior,
            ElevationRequirement = cfg.ElevationRequirement ?? yaml?.ElevationRequirement,
            Commands = cfg.Commands ?? yaml?.Commands,
            Protocols = cfg.Protocols ?? yaml?.Protocols,
            FileExtensions = cfg.FileExtensions ?? yaml?.FileExtensions,
            Dependencies = cfg.Dependencies ?? yaml?.Dependencies,
            PackageFamilyName = cfg.PackageFamilyName ?? yaml?.PackageFamilyName ?? inspected.PackageFamilyName,
            ProductCode = cfg.ProductCode ?? yaml?.ProductCode ?? inspected.ProductCode,
            Capabilities = cfg.Capabilities ?? yaml?.Capabilities ?? inspected.Capabilities,
            RestrictedCapabilities = cfg.RestrictedCapabilities ?? yaml?.RestrictedCapabilities ?? inspected.RestrictedCapabilities,
            ReleaseDate = versionInfo.PublishDate?.ToString("yyyy-MM-dd"),
            AppsAndFeaturesEntries = cfg.AppsAndFeaturesEntries ?? yaml?.AppsAndFeaturesEntries ?? inspected.AppsAndFeaturesEntries,
            NestedInstallerType = cfg.NestedInstallerType ?? yaml?.NestedInstallerType ?? inspected.NestedInstallerType,
            NestedInstallerFiles = cfg.NestedInstallerFiles?.Select(n => new NestedInstallerFileDto
            {
                RelativeFilePath = n.RelativeFilePath,
                PortableCommandAlias = n.PortableCommandAlias,
            }).ToList() ?? yaml?.NestedInstallerFiles ?? inspected.NestedInstallerFiles,
            ArchiveBinariesDependOnPath = cfg.ArchiveBinariesDependOnPath ?? yaml?.ArchiveBinariesDependOnPath,
            DesiredStateConfiguration = cfg.DesiredStateConfiguration ?? yaml?.DesiredStateConfiguration,
        };
    }

    private static IReadOnlyList<FeedInstallerMappingConfig> GetEffectiveInstallerMappings(FeedPackageConfig pkg)
    {
        if (pkg.Installers.Count > 0)
        {
            return pkg.Installers;
        }

        return
        [
            new FeedInstallerMappingConfig
            {
                InstallerType = "zip",
                StripArchiveRoot = pkg.Protocol is FeedProtocol.Npm or FeedProtocol.Cargo,
            },
        ];
    }

    private static InstallerMappingConfig ToInspectorMapping(string feed, FeedInstallerMappingConfig mapping)
        => new()
        {
            ArtifactName = feed,
            FilePath = mapping.FilePath,
            FilePattern = mapping.FilePattern,
            FolderPath = mapping.FolderPath,
            FolderFilePattern = mapping.FolderFilePattern,
            InstallerType = mapping.InstallerType ?? (string.IsNullOrWhiteSpace(mapping.FilePath) && string.IsNullOrWhiteSpace(mapping.FilePattern) ? "zip" : null),
            NestedInstallerType = mapping.NestedInstallerType,
            NestedInstallerFiles = mapping.NestedInstallerFiles,
            Architecture = mapping.Architecture,
            Scope = mapping.Scope,
            InstallerLocale = mapping.InstallerLocale,
            Platform = mapping.Platform,
            MinimumOSVersion = mapping.MinimumOSVersion,
            InstallModes = mapping.InstallModes,
            InstallerSwitches = mapping.InstallerSwitches,
            InstallerSuccessCodes = mapping.InstallerSuccessCodes,
            ExpectedReturnCodes = mapping.ExpectedReturnCodes,
            UpgradeBehavior = mapping.UpgradeBehavior,
            RepairBehavior = mapping.RepairBehavior,
            ElevationRequirement = mapping.ElevationRequirement,
            Commands = mapping.Commands,
            Protocols = mapping.Protocols,
            FileExtensions = mapping.FileExtensions,
            PackageFamilyName = mapping.PackageFamilyName,
            ProductCode = mapping.ProductCode,
            UpgradeCode = mapping.UpgradeCode,
            Capabilities = mapping.Capabilities,
            RestrictedCapabilities = mapping.RestrictedCapabilities,
            AppsAndFeaturesEntries = mapping.AppsAndFeaturesEntries,
            Dependencies = mapping.Dependencies,
            ArchiveBinariesDependOnPath = mapping.ArchiveBinariesDependOnPath,
            DesiredStateConfiguration = mapping.DesiredStateConfiguration,
        };

    private static string ResolveVersionString(
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        ParsedWinGetYamlManifest? archiveManifest)
    {
        if (pkg.VersionSource == VersionSourceMode.PackageMetadata && !string.IsNullOrWhiteSpace(archiveManifest?.PackageVersion))
        {
            return archiveManifest.PackageVersion;
        }

        if (pkg.VersionSource == VersionSourceMode.BuildNumberRegex && !string.IsNullOrWhiteSpace(pkg.VersionRegex))
        {
            Match m = Regex.Match(versionInfo.Version, pkg.VersionRegex);
            if (m.Success)
            {
                if (m.Groups["version"].Success)
                {
                    return m.Groups["version"].Value;
                }
                if (m.Groups.Count > 1)
                {
                    return m.Groups[1].Value;
                }
                return m.Value;
            }
        }

        return versionInfo.NormalizedVersion;
    }

    private static bool MatchesVersionFilters(
        string? includePattern,
        string? excludePattern,
        string? regexPattern,
        string version)
    {
        if (!string.IsNullOrWhiteSpace(includePattern)
            && !FileSystemName.MatchesSimpleExpression(includePattern, version, ignoreCase: true))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(excludePattern)
            && FileSystemName.MatchesSimpleExpression(excludePattern, version, ignoreCase: true))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(regexPattern)
            && !Regex.IsMatch(version, regexPattern, RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            return false;
        }

        return true;
    }

    private static string JoinPatterns(List<string>? patterns)
        => patterns is { Count: > 0 }
            ? string.Join(",", patterns)
            : string.Empty;

    private static string? DetectCommonRootPrefix(IReadOnlyList<FeedArchiveFileEntry> entries)
    {
        string? firstRoot = null;
        foreach (FeedArchiveFileEntry entry in entries)
        {
            string trimmed = entry.Path.TrimStart('/');
            int slash = trimmed.IndexOf('/');
            if (slash <= 0)
            {
                return null;
            }

            string root = "/" + trimmed[..(slash + 1)];
            if (firstRoot is null)
            {
                firstRoot = root;
            }
            else if (!string.Equals(firstRoot, root, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return firstRoot;
    }

    private static string BuildDiscoveredPackageIdentifier(string? prefix, string rawFeedPackageName)
    {
        string sanitized = Regex.Replace(rawFeedPackageName.Trim().TrimStart('@'), @"[^A-Za-z0-9._-]+", ".");
        sanitized = Regex.Replace(sanitized, @"\.{2,}", ".").Trim('.');
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = "FeedPackage";
        }

        if (string.IsNullOrWhiteSpace(prefix))
        {
            return sanitized;
        }

        string cleanPrefix = prefix.TrimEnd('.');
        return $"{cleanPrefix}.{sanitized}";
    }

    private static FeedArchiveFileEntry? MatchSingleFile(
        IReadOnlyList<FeedArchiveFileEntry> files,
        string? filePath,
        string? filePattern)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            string target = filePath.Replace('\\', '/');
            if (!target.StartsWith('/'))
            {
                target = "/" + target;
            }

            return files.FirstOrDefault(f => string.Equals(f.Path, target, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filePattern))
        {
            string pattern = filePattern.Replace('\\', '/').TrimStart('/');
            if (pattern.StartsWith("**/", StringComparison.Ordinal))
            {
                pattern = pattern[3..];
            }

            return files.FirstOrDefault(f =>
                FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(f.Path))
                || FileSystemName.MatchesSimpleExpression(pattern, f.Path.TrimStart('/')));
        }

        return null;
    }

    private static YamlInstallerTemplate? MatchYamlInstaller(
        ParsedWinGetYamlManifest? yaml,
        FeedInstallerMappingConfig mapping,
        InspectedArtifactMetadata? inspected)
    {
        if (yaml?.Installers is not { Count: > 0 })
        {
            return null;
        }

        string targetArch = mapping.Architecture ?? inspected?.Architecture ?? string.Empty;
        string targetType = mapping.InstallerType ?? inspected?.InstallerType ?? string.Empty;
        if (string.IsNullOrEmpty(targetArch) && string.IsNullOrEmpty(targetType))
        {
            return yaml.Installers.Count == 1 ? yaml.Installers[0] : null;
        }

        return yaml.Installers.FirstOrDefault(y =>
            (string.IsNullOrEmpty(targetArch) || string.Equals(y.Architecture, targetArch, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(targetType) || string.Equals(y.InstallerType, targetType, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool MatchesSearchCriteria(
        FeedPackageConfig pkg,
        FeedPackageMetadata? feedMeta,
        ParsedWinGetYamlManifest? yaml,
        DotnetToolPackageAnalysis? tool,
        IReadOnlyList<InspectedArtifactMetadata> cachedInspected,
        ManifestSearchRequestDto request)
    {
        if (request.FetchAllManifests == true && request.Query is null && request.Filters is not { Count: > 0 })
        {
            return true;
        }

        if (request.Filters is { Count: > 0 })
        {
            foreach (SearchRequestPackageMatchFilterDto filter in request.Filters)
            {
                if (!MatchesFilter(pkg, feedMeta, yaml, tool, cachedInspected, filter))
                {
                    return false;
                }
            }
        }

        if (request.Query is { KeyWord: { Length: > 0 } keyword })
        {
            bool matchesQuery = MatchesAnyField(pkg, feedMeta, yaml, tool, cachedInspected, keyword, request.Query.MatchType);
            if (!matchesQuery && request.Inclusions is { Count: > 0 })
            {
                matchesQuery = request.Inclusions.Any(inc => MatchesFilter(pkg, feedMeta, yaml, tool, cachedInspected, inc));
            }
            return matchesQuery;
        }

        if (request.Inclusions is { Count: > 0 })
        {
            return request.Inclusions.Any(inc => MatchesFilter(pkg, feedMeta, yaml, tool, cachedInspected, inc));
        }

        return true;
    }

    private static bool MatchesFilter(
        FeedPackageConfig pkg,
        FeedPackageMetadata? feedMeta,
        ParsedWinGetYamlManifest? yaml,
        DotnetToolPackageAnalysis? tool,
        IReadOnlyList<InspectedArtifactMetadata> cachedInspected,
        SearchRequestPackageMatchFilterDto filter)
    {
        string? keyword = filter.RequestMatch?.KeyWord;
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return true;
        }

        string? matchType = filter.RequestMatch?.MatchType;
        string field = filter.PackageMatchField ?? string.Empty;

        IEnumerable<string?> values = field.ToLowerInvariant() switch
        {
            "packageidentifier" => [pkg.PackageIdentifier],
            "packagename" => [pkg.PackageName, yaml?.PackageName, feedMeta?.PackageName, .. cachedInspected.Select(m => m.PackageName), pkg.PackageIdentifier],
            "moniker" => [pkg.Moniker ?? yaml?.Moniker],
            "tag" => (pkg.Tags ?? Enumerable.Empty<string?>()).Concat(yaml?.Tags ?? Enumerable.Empty<string?>()).Concat(feedMeta?.Tags ?? Enumerable.Empty<string?>()),
            "command" => pkg.Installers.SelectMany(i => i.Commands ?? [])
                .Concat(yaml?.Installers.SelectMany(i => i.Commands ?? []) ?? [])
                .Concat(tool?.CommandNames ?? Enumerable.Empty<string?>())
                .Concat(pkg.Installers.SelectMany(i => i.NestedInstallerFiles ?? []).Select(f => f.PortableCommandAlias))
                .Concat(cachedInspected.SelectMany(m => m.NestedInstallerFiles ?? []).Select(f => f.PortableCommandAlias)),
            "packagefamilyname" => pkg.Installers.Select(i => i.PackageFamilyName)
                .Concat(yaml?.Installers.Select(i => i.PackageFamilyName) ?? [])
                .Concat(cachedInspected.Select(m => m.PackageFamilyName)),
            "productcode" => pkg.Installers.Select(i => i.ProductCode)
                .Concat(yaml?.Installers.Select(i => i.ProductCode) ?? [])
                .Concat(cachedInspected.Select(m => m.ProductCode)),
            "upgradecode" => pkg.Installers.Select(i => i.UpgradeCode)
                .Concat(cachedInspected.Select(m => m.UpgradeCode)),
            "hasinstallertype" => pkg.Installers.Select(i => i.InstallerType)
                .Concat(pkg.Installers.Select(i => i.NestedInstallerType))
                .Concat(cachedInspected.Select(m => m.InstallerType))
                .Concat(cachedInspected.Select(m => m.NestedInstallerType)),
            _ => [pkg.PackageIdentifier, pkg.PackageName ?? yaml?.PackageName ?? feedMeta?.PackageName, pkg.Publisher ?? yaml?.Publisher ?? feedMeta?.Publisher],
        };

        return values.Any(v => v is not null && MatchesText(v, keyword, matchType));
    }

    private static bool MatchesAnyField(
        FeedPackageConfig pkg,
        FeedPackageMetadata? feedMeta,
        ParsedWinGetYamlManifest? yaml,
        DotnetToolPackageAnalysis? tool,
        IReadOnlyList<InspectedArtifactMetadata> cachedInspected,
        string keyword,
        string? matchType)
    {
        IEnumerable<string?> candidates =
        [
            pkg.PackageIdentifier,
            pkg.PackageName ?? yaml?.PackageName ?? feedMeta?.PackageName,
            pkg.Publisher ?? yaml?.Publisher ?? feedMeta?.Publisher,
            pkg.Moniker ?? yaml?.Moniker,
            pkg.ShortDescription ?? yaml?.ShortDescription ?? feedMeta?.ShortDescription,
        ];

        candidates = candidates
            .Concat(cachedInspected.Select(m => m.PackageName))
            .Concat(cachedInspected.Select(m => m.Publisher))
            .Concat(pkg.Tags ?? yaml?.Tags ?? feedMeta?.Tags ?? Enumerable.Empty<string?>())
            .Concat(tool?.CommandNames ?? Enumerable.Empty<string?>())
            .Concat(pkg.Installers.SelectMany(i => i.Commands ?? []))
            .Concat(pkg.Installers.SelectMany(i => i.NestedInstallerFiles ?? []).Select(n => n.PortableCommandAlias));

        return candidates.Any(c => c is not null && MatchesText(c, keyword, matchType));
    }

    private static bool MatchesText(string candidate, string keyword, string? matchType)
        => matchType?.ToLowerInvariant() switch
        {
            "exact" => string.Equals(candidate, keyword, StringComparison.Ordinal),
            "caseinsensitive" => string.Equals(candidate, keyword, StringComparison.OrdinalIgnoreCase),
            "startswith" => candidate.StartsWith(keyword, StringComparison.OrdinalIgnoreCase),
            "wildcard" => FileSystemName.MatchesSimpleExpression(keyword, candidate),
            _ => candidate.Contains(keyword, StringComparison.OrdinalIgnoreCase),
        };

    private static ParsedWinGetYamlManifest? LoadLocalYamlIfConfigured(FeedPackageConfig pkg)
        => string.IsNullOrWhiteSpace(pkg.YamlManifestPath)
            ? null
            : WinGetYamlManifestLoader.LoadFromPath(pkg.YamlManifestPath);

    private static string BuildInspectionKeyPrefix(AdoOrgContext org, FeedPackageConfig pkg)
        => $"feed-inspect|{org.OrganizationUrl}|{pkg.Project ?? ""}|{pkg.Feed}|{pkg.FeedPackageName}|{pkg.PackageIdentifier}|";

    private static string BuildInspectionCacheKey(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        FeedInstallerMappingConfig mapping)
    {
        string target = !string.IsNullOrWhiteSpace(mapping.FolderPath)
            ? $"folder:{mapping.FolderPath}:{mapping.FolderFilePattern}"
            : mapping.FilePath ?? mapping.FilePattern ?? $"whole:{mapping.StripArchiveRoot}:{mapping.Architecture ?? ""}";
        string nested = mapping.NestedInstallerFiles is { Count: > 0 }
            ? string.Join(",", mapping.NestedInstallerFiles.Select(n => $"{n.RelativeFilePath}:{n.PortableCommandAlias}"))
            : "";
        return $"{BuildInspectionKeyPrefix(org, pkg)}{versionInfo.NormalizedVersion}|{target}|{mapping.InstallerType ?? ""}|{mapping.NestedInstallerType ?? ""}|{nested}";
    }

    private static string BuildStableTargetKey(string feed, string feedPackageName, string targetDescriptor)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"feed|{feed.ToLowerInvariant()}|{feedPackageName.ToLowerInvariant()}|{targetDescriptor.Replace('\\', '/').ToLowerInvariant()}"));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private static string NormalizeFolderPrefix(string folderPath)
    {
        string normalized = folderPath.Replace('\\', '/').Trim('/');
        return normalized.Length == 0 ? "/" : "/" + normalized + "/";
    }

    private static string InferInstallerType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".msix" or ".msixbundle" => "msix",
        ".appx" or ".appxbundle" => "appx",
        ".msi" => "msi",
        ".zip" or ".nupkg" or ".whl" or ".tgz" or ".crate" => "zip",
        ".ttf" or ".otf" or ".ttc" or ".otc" => "font",
        _ => "exe",
    };

    private static AdoOrgContext ResolveOrg(RedirectorOptions opts, FeedPackageConfig pkg)
        => new(pkg.Organization ?? opts.DefaultOrganization, pkg.TenantId ?? opts.DefaultTenantId);

    private static List<string> CollectDistinct(IEnumerable<string?> values)
        => values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private sealed record FeedCatalogEntry(FeedPackageConfig Package);
    private sealed record MetadataCacheBox(FeedPackageMetadata? Value);
    private sealed record ManifestCacheBox(ParsedWinGetYamlManifest? Value);
    private sealed record DotnetToolAnalysisBox(DotnetToolPackageAnalysis Value);

    private async Task<DotnetToolPackageAnalysis> AnalyzeDotnetToolCachedAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo versionInfo,
        FeedPackageMetadata? meta,
        CancellationToken cancellationToken)
    {
        string key = $"feed-dotnet-tool|{org.OrganizationUrl}|{pkg.Project ?? ""}|{pkg.Feed}|{pkg.FeedPackageName}|{versionInfo.NormalizedVersion}|{pkg.TargetFramework ?? ""}";
        DotnetToolAnalysisBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
            key,
            async ct => new DotnetToolAnalysisBox(await DotnetToolPackageResolver.AnalyzeAsync(
                $"{org.OrganizationUrl}|{pkg.Project ?? ""}|{pkg.Feed}",
                pkg.FeedPackageName,
                versionInfo.NormalizedVersion,
                pkg.TargetFramework,
                meta,
                (pid, ver, c) =>
                {
                    FeedPackageVersionInfo vInfo = CreateSiblingVersionInfo(versionInfo, pid);
                    string fKey = $"feed-files|{org.OrganizationUrl}|{pkg.Project ?? ""}|{pkg.Feed}|{vInfo.Protocol}|{pid}|{vInfo.NormalizedVersion}";
                    return metadataCache.GetOrListFeedArchiveFilesAsync(
                        fKey,
                        ct2 => feedClient.ListArchiveFilesAsync(org, pkg.Project, pkg.Feed, vInfo, ct2),
                        c);
                },
                async (pid, ver, path, c) =>
                {
                    FeedPackageVersionInfo vInfo = CreateSiblingVersionInfo(versionInfo, pid);
                    await using AdoFileStreamResult res = await feedClient
                        .OpenArchiveEntryStreamAsync(org, pkg.Project, pkg.Feed, vInfo, path, c)
                        .ConfigureAwait(false);
                    using var reader = new StreamReader(res.Stream, Encoding.UTF8);
                    return await reader.ReadToEndAsync(c).ConfigureAwait(false);
                },
                logger,
                ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private async Task<List<InstallerDto>?> TryResolveDotnetToolInstallerDtosAsync(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo ver,
        string resolvedVersion,
        FeedPackageMetadata? meta,
        ParsedWinGetYamlManifest? archiveManifest,
        string baseUrl,
        string? callerHeaderSecret,
        CancellationToken cancellationToken)
    {
        DotnetToolPackageAnalysis analysis = await AnalyzeDotnetToolCachedAsync(org, pkg, ver, meta, cancellationToken)
            .ConfigureAwait(false);
        if (!analysis.IsDotnetTool || analysis.Targets.Count == 0)
        {
            return null;
        }

        List<InstallerDto> dtos = [];
        foreach (DotnetToolResolvedTarget target in analysis.Targets)
        {
            string cacheKey = BuildDotnetToolInspectionCacheKey(org, pkg, ver, target);
            InspectedArtifactMetadata inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                cacheKey,
                async ct =>
                {
                    List<DeterministicZipInput> inputs = DotnetToolPackageResolver.BuildZipInputs(
                        target,
                        async (srcPkgId, path, c) =>
                        {
                            FeedPackageVersionInfo srcVer = CreateSiblingVersionInfo(ver, srcPkgId);
                            return (await feedClient.OpenArchiveEntryStreamAsync(org, pkg.Project, pkg.Feed, srcVer, path, c).ConfigureAwait(false)).Stream;
                        });
                    (string sha256, long size) = await DeterministicZipBuilder.ComputeHashAndSizeAsync(inputs, ct).ConfigureAwait(false);
                    return new InspectedArtifactMetadata
                    {
                        InstallerSha256 = sha256,
                        SizeBytes = size,
                        InstallerType = "zip",
                        NestedInstallerType = "portable",
                        Architecture = target.Architecture,
                        NestedInstallerFiles =
                        [
                            new NestedInstallerFileDto
                            {
                                RelativeFilePath = target.CommandExeFileName,
                                PortableCommandAlias = target.CommandName,
                            },
                        ],
                    };
                },
                cancellationToken).ConfigureAwait(false);

            string url = $"{baseUrl.TrimEnd('/')}/feed-artifacts/{Uri.EscapeDataString(pkg.PackageIdentifier)}/{Uri.EscapeDataString(resolvedVersion)}/{target.TargetKey}";
            if (!string.IsNullOrEmpty(callerHeaderSecret))
            {
                long expires = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds();
                string sig = ArtifactUrlSignature.SignFeed(callerHeaderSecret, pkg.PackageIdentifier, resolvedVersion, target.TargetKey, expires);
                url = $"{url}?sig={sig}&exp={expires}";
            }

            YamlInstallerTemplate? yaml = archiveManifest?.Installers.FirstOrDefault(y =>
                string.Equals(y.Architecture, target.Architecture, StringComparison.OrdinalIgnoreCase));

            DependenciesDto? deps = yaml?.Dependencies
                ?? (target.RuntimeDependencies.Count > 0
                    ? new DependenciesDto { PackageDependencies = target.RuntimeDependencies.ToList() }
                    : null);

            dtos.Add(new InstallerDto
            {
                InstallerIdentifier = $"{target.Architecture}-zip-{target.TargetKey}",
                InstallerSha256 = inspected.InstallerSha256,
                InstallerUrl = url,
                Architecture = target.Architecture,
                InstallerType = "zip",
                NestedInstallerType = "portable",
                NestedInstallerFiles = yaml?.NestedInstallerFiles ?? inspected.NestedInstallerFiles,
                Commands = yaml?.Commands ?? [target.CommandName],
                Dependencies = deps,
                ReleaseDate = ver.PublishDate?.ToString("yyyy-MM-dd"),
                ArchiveBinariesDependOnPath = yaml?.ArchiveBinariesDependOnPath,
                DesiredStateConfiguration = yaml?.DesiredStateConfiguration,
            });
        }

        return dtos;
    }

    private static string BuildDotnetToolInspectionCacheKey(
        AdoOrgContext org,
        FeedPackageConfig pkg,
        FeedPackageVersionInfo ver,
        DotnetToolResolvedTarget target)
        => $"{BuildInspectionKeyPrefix(org, pkg)}{ver.NormalizedVersion}|dotnettool|{target.TargetKey}";

    private static FeedPackageVersionInfo CreateSiblingVersionInfo(FeedPackageVersionInfo parent, string siblingPackageId)
        => string.Equals(parent.PackageName, siblingPackageId, StringComparison.OrdinalIgnoreCase)
            ? parent
            : parent with { PackageName = siblingPackageId, DownloadUrl = null };

    private sealed record FeedInstallerTarget(
        FeedInstallerMappingConfig Mapping,
        string TargetKey,
        FeedArchiveFileEntry? SingleEntry,
        IReadOnlyList<FeedArchiveFileEntry>? SynthesizedZipEntries,
        string? PrefixToStrip,
        long? WholeArchiveSize,
        string PrimaryPath);

    private sealed record ResolvedFeedInstaller(
        FeedInstallerMappingConfig Mapping,
        string TargetKey,
        InspectedArtifactMetadata Inspected,
        YamlInstallerTemplate? Yaml,
        string PrimaryPath);
}
