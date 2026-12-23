using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.GitHub;
using WingetRedirector.Core.Inspection;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Catalog;

internal sealed class GitHubCatalogService(
    IGitHubReleasesClient githubClient,
    IMetadataCache metadataCache,
    CompositeInstallerInspector inspector,
    ILogger<GitHubCatalogService> logger)
{
    private static readonly string[] DirectInstallerExtensions =
    [
        ".msixbundle", ".msix", ".appxbundle", ".appx", ".msi", ".exe", ".zip", ".ttf", ".otf", ".ttc", ".otc",
    ];

    private static readonly IReadOnlyList<string> UnsupportedQueryParams = ["Channel", "Market"];

    public async Task<List<ManifestSearchResponseItemDto>> SearchAsync(
        RedirectorOptions opts,
        ManifestSearchRequestDto request,
        int maxResults,
        CancellationToken cancellationToken)
    {
        List<ManifestSearchResponseItemDto> matches = [];
        IReadOnlyList<GitHubCatalogEntry> entries = await GetEffectiveGitHubPackagesAsync(opts, cancellationToken)
            .ConfigureAwait(false);

        foreach (GitHubCatalogEntry entry in entries)
        {
            if (matches.Count >= maxResults)
            {
                break;
            }

            GitHubPackageConfig pkg = entry.Package;
            GitHubRepoContext repo = ResolveRepo(pkg);
            int top = Math.Max(1, pkg.ReleasesCount ?? opts.BuildsPerPackage);
            IReadOnlyList<GitHubReleaseInfo> releases = await GetFilteredReleasesCachedAsync(
                repo,
                pkg.TagPattern,
                pkg.ExcludeTagPattern,
                pkg.TagRegex,
                pkg.ReleaseNamePattern,
                pkg.TargetBranch,
                top,
                pkg.IncludePrerelease,
                pkg.IncludeDraft,
                cancellationToken)
                .ConfigureAwait(false);

            List<GitHubReleaseInfo> relevantReleases = entry.PreloadedReleaseManifests is not null
                ? releases.Where(r => entry.PreloadedReleaseManifests.ContainsKey(r.Id)).ToList()
                : releases.ToList();

            if (relevantReleases.Count == 0)
            {
                continue;
            }

            ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
            IReadOnlyList<ParsedWinGetYamlManifest> latestManifests = localYaml is not null
                ? [localYaml]
                : await TryLoadReleaseManifestsAsync(repo, pkg, relevantReleases[0], entry.PreloadedReleaseManifests, cancellationToken)
                    .ConfigureAwait(false);
            ParsedWinGetYamlManifest? latestYaml = latestManifests.FirstOrDefault();

            List<InspectedArtifactMetadata> cachedInspected = metadataCache
                .GetInspectedForPrefix(BuildInspectionKeyPrefix(repo))
                .ToList();

            if (!MatchesSearchCriteria(pkg, repo, latestYaml, cachedInspected, request))
            {
                continue;
            }

            List<ManifestSearchVersionDto> versionDtos = [];
            HashSet<string> seenVersions = new(StringComparer.OrdinalIgnoreCase);

            foreach (GitHubReleaseInfo release in relevantReleases)
            {
                IReadOnlyList<ParsedWinGetYamlManifest> releaseManifests = localYaml is not null
                    ? [localYaml]
                    : await TryLoadReleaseManifestsAsync(repo, pkg, release, entry.PreloadedReleaseManifests, cancellationToken)
                        .ConfigureAwait(false);

                ParsedWinGetYamlManifest? manifest = releaseManifests.FirstOrDefault();
                string resolvedVersion = ResolveVersionString(pkg, release, manifest, []);
                if (!seenVersions.Add(resolvedVersion))
                {
                    continue;
                }

                List<InspectedArtifactMetadata> relInspected = [];
                foreach (GitHubReleaseAssetInfo asset in release.Assets)
                {
                    string key = BuildInspectionCacheKey(repo, release, asset);
                    if (metadataCache.TryGetInspectedMetadata(key, out InspectedArtifactMetadata? cached) && cached is not null)
                    {
                        relInspected.Add(cached);
                    }
                }

                List<string> pfns = CollectDistinct(
                    pkg.Installers.Select(i => i.PackageFamilyName)
                        .Concat(manifest?.Installers.Select(i => i.PackageFamilyName) ?? [])
                        .Concat(relInspected.Select(m => m.PackageFamilyName)));
                List<string> productCodes = CollectDistinct(
                    pkg.Installers.Select(i => i.ProductCode)
                        .Concat(manifest?.Installers.Select(i => i.ProductCode) ?? [])
                        .Concat(relInspected.Select(m => m.ProductCode))
                        .Concat(manifest?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.ProductCode) ?? []));
                List<string> upgradeCodes = CollectDistinct(
                    pkg.Installers.Select(i => i.UpgradeCode)
                        .Concat(manifest?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.UpgradeCode) ?? [])
                        .Concat(relInspected.Select(m => m.UpgradeCode)));
                List<string> arpVersions = CollectDistinct(
                    pkg.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion)
                        .Concat(manifest?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion) ?? [])
                        .Concat(relInspected.SelectMany(m => m.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion)));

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
                PackageName = pkg.PackageName ?? latestYaml?.PackageName ?? firstCachedName ?? repo.Repo,
                Publisher = pkg.Publisher ?? latestYaml?.Publisher ?? firstCachedPub ?? repo.Owner,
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
        GitHubCatalogEntry? entry = await FindGitHubPackageAsync(opts, packageIdentifier, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        GitHubPackageConfig pkg = entry.Package;
        if (!string.IsNullOrWhiteSpace(channel) && !string.Equals(pkg.Channel, channel, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        GitHubRepoContext repo = ResolveRepo(pkg);
        int top = Math.Max(1, pkg.ReleasesCount ?? opts.BuildsPerPackage);
        IReadOnlyList<GitHubReleaseInfo> releases = await GetFilteredReleasesCachedAsync(
            repo,
            pkg.TagPattern,
            pkg.ExcludeTagPattern,
            pkg.TagRegex,
            pkg.ReleaseNamePattern,
            pkg.TargetBranch,
            top,
            pkg.IncludePrerelease,
            pkg.IncludeDraft,
            cancellationToken)
            .ConfigureAwait(false);

        if (releases.Count == 0)
        {
            return null;
        }

        ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
        List<PackageVersionDto> versionDtos = [];
        HashSet<string> seenVersions = new(StringComparer.OrdinalIgnoreCase);

        foreach (GitHubReleaseInfo release in releases)
        {
            if (entry.PreloadedReleaseManifests is not null && !entry.PreloadedReleaseManifests.ContainsKey(release.Id))
            {
                continue;
            }

            IReadOnlyList<ParsedWinGetYamlManifest> releaseManifests = localYaml is not null
                ? [localYaml]
                : await TryLoadReleaseManifestsAsync(repo, pkg, release, entry.PreloadedReleaseManifests, cancellationToken)
                    .ConfigureAwait(false);

            ParsedWinGetYamlManifest? manifest = releaseManifests.FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(versionFilter) && pkg.VersionSource != VersionSourceMode.PackageMetadata)
            {
                string quickVersion = ResolveVersionString(pkg, release, manifest, []);
                if (!string.Equals(quickVersion, versionFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            List<ResolvedGitHubInstaller> resolvedInstallers = await ResolveReleaseInstallersAsync(
                opts, repo, pkg, release, manifest, baseUrl, cancellationToken).ConfigureAwait(false);

            if (resolvedInstallers.Count == 0)
            {
                continue;
            }

            string resolvedVersion = ResolveVersionString(
                pkg,
                release,
                manifest,
                resolvedInstallers.Select(r => r.Inspected).Where(m => m is not null).Cast<InspectedArtifactMetadata>());

            if (!string.IsNullOrWhiteSpace(versionFilter)
                && !string.Equals(resolvedVersion, versionFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!seenVersions.Add(resolvedVersion))
            {
                continue;
            }

            InspectedArtifactMetadata? primaryInspected = resolvedInstallers
                .Select(r => r.Inspected)
                .FirstOrDefault(m => m is not null);

            string defaultPackageUrl = pkg.PackageUrl
                ?? manifest?.PackageUrl
                ?? release.HtmlUrl
                ?? $"https://github.com/{repo.FullName}";

            var defaultLocale = new DefaultLocaleDto
            {
                PackageLocale = pkg.PackageLocale ?? manifest?.PackageLocale ?? "en-US",
                Publisher = pkg.Publisher ?? manifest?.Publisher ?? primaryInspected?.Publisher ?? repo.Owner,
                PublisherUrl = pkg.PublisherUrl ?? manifest?.PublisherUrl ?? $"https://github.com/{repo.Owner}",
                PackageName = pkg.PackageName ?? manifest?.PackageName ?? primaryInspected?.PackageName ?? repo.Repo,
                PackageUrl = defaultPackageUrl,
                License = pkg.License ?? manifest?.License ?? "Proprietary",
                LicenseUrl = pkg.LicenseUrl ?? manifest?.LicenseUrl,
                ShortDescription = pkg.ShortDescription ?? manifest?.ShortDescription ?? $"{repo.FullName} GitHub Release",
                Description = pkg.Description ?? manifest?.Description,
                Moniker = pkg.Moniker ?? manifest?.Moniker,
                Tags = pkg.Tags ?? manifest?.Tags,
            };

            versionDtos.Add(new PackageVersionDto
            {
                PackageVersion = resolvedVersion,
                Channel = null,
                DefaultLocale = defaultLocale,
                Locales = manifest?.Locales is { Count: > 0 } ? manifest.Locales : null,
                Installers = resolvedInstallers.Select(r => r.Dto).ToList(),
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
            UnsupportedQueryParameters = UnsupportedQueryParams,
        };
    }

    public async Task<ArtifactDownloadPlan?> PrepareArtifactDownloadAsync(
        RedirectorOptions opts,
        string packageIdentifier,
        string releaseTag,
        string installerKey,
        CancellationToken cancellationToken)
    {
        GitHubCatalogEntry? entry = await FindGitHubPackageAsync(opts, packageIdentifier, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        GitHubPackageConfig pkg = entry.Package;
        GitHubRepoContext repo = ResolveRepo(pkg);
        int top = Math.Max(1, pkg.ReleasesCount ?? opts.BuildsPerPackage);
        IReadOnlyList<GitHubReleaseInfo> releases = await GetFilteredReleasesCachedAsync(
            repo,
            pkg.TagPattern,
            pkg.ExcludeTagPattern,
            pkg.TagRegex,
            pkg.ReleaseNamePattern,
            pkg.TargetBranch,
            top,
            pkg.IncludePrerelease,
            pkg.IncludeDraft,
            cancellationToken)
            .ConfigureAwait(false);

        GitHubReleaseInfo? release = releases.FirstOrDefault(r =>
            string.Equals(r.TagName, releaseTag, StringComparison.OrdinalIgnoreCase));
        if (release is null)
        {
            return null;
        }

        GitHubReleaseAssetInfo? asset = release.Assets.FirstOrDefault(a =>
            string.Equals(BuildInstallerKey(a.Id, a.Name), installerKey, StringComparison.OrdinalIgnoreCase));
        if (asset is null)
        {
            return null;
        }

        return new ArtifactDownloadPlan(
            asset.Name,
            asset.Size > 0 ? asset.Size : null,
            async (destination, ct) =>
            {
                (Stream content, _) = await githubClient.OpenAssetStreamAsync(repo, asset, ct).ConfigureAwait(false);
                await using (content.ConfigureAwait(false))
                {
                    await content.CopyToAsync(destination, ct).ConfigureAwait(false);
                }
            });
    }

    private async Task<List<ResolvedGitHubInstaller>> ResolveReleaseInstallersAsync(
        RedirectorOptions opts,
        GitHubRepoContext repo,
        GitHubPackageConfig pkg,
        GitHubReleaseInfo release,
        ParsedWinGetYamlManifest? manifest,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        List<ResolvedGitHubInstaller> results = [];
        HashSet<long> usedAssetIds = [];
        string? releaseDate = release.PublishedAt?.UtcDateTime.ToString("yyyy-MM-dd");

        if (pkg.Installers.Count > 0)
        {
            foreach (GitHubInstallerMappingConfig mapping in pkg.Installers)
            {
                List<GitHubReleaseAssetInfo> matchedAssets = MatchAssetsForMapping(release.Assets, mapping);
                foreach (GitHubReleaseAssetInfo asset in matchedAssets)
                {
                    if (!usedAssetIds.Add(asset.Id))
                    {
                        continue;
                    }

                    YamlInstallerTemplate? template = FindMatchingManifestTemplate(manifest, asset, mapping.Architecture);
                    ResolvedGitHubInstaller? item = await BuildResolvedInstallerAsync(
                        opts, repo, pkg, release, asset, mapping, template, releaseDate, baseUrl, cancellationToken)
                        .ConfigureAwait(false);
                    if (item is not null)
                    {
                        results.Add(item);
                    }
                }
            }

            return results;
        }

        if (manifest is { Installers.Count: > 0 })
        {
            foreach (YamlInstallerTemplate template in manifest.Installers)
            {
                GitHubReleaseAssetInfo? asset = MatchAssetForManifestTemplate(release.Assets, template);
                if (asset is null)
                {
                    logger.LogWarning(
                        "Skipping GitHub manifest installer for {PackageIdentifier} release {Tag}: URL '{Url}' did not match any release asset.",
                        pkg.PackageIdentifier, release.TagName, template.InstallerUrl ?? "<null>");
                    continue;
                }

                if (!usedAssetIds.Add(asset.Id))
                {
                    continue;
                }

                ResolvedGitHubInstaller? item = await BuildResolvedInstallerAsync(
                    opts, repo, pkg, release, asset, mapping: null, template, releaseDate, baseUrl, cancellationToken)
                    .ConfigureAwait(false);
                if (item is not null)
                {
                    results.Add(item);
                }
            }

            return results;
        }

        // Direct auto-discovered installer assets (from GitHubSources without manifests).
        foreach (GitHubReleaseAssetInfo asset in release.Assets)
        {
            if (!IsDirectInstallerAsset(asset.Name) || !usedAssetIds.Add(asset.Id))
            {
                continue;
            }

            ResolvedGitHubInstaller? item = await BuildResolvedInstallerAsync(
                opts, repo, pkg, release, asset, mapping: null, template: null, releaseDate, baseUrl, cancellationToken)
                .ConfigureAwait(false);
            if (item is not null)
            {
                results.Add(item);
            }
        }

        return results;
    }

    private async Task<ResolvedGitHubInstaller?> BuildResolvedInstallerAsync(
        RedirectorOptions opts,
        GitHubRepoContext repo,
        GitHubPackageConfig pkg,
        GitHubReleaseInfo release,
        GitHubReleaseAssetInfo asset,
        GitHubInstallerMappingConfig? mapping,
        YamlInstallerTemplate? template,
        string? releaseDate,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        string? trustedSha256 = pkg.TrustManifestHashes && IsValidSha256(template?.InstallerSha256)
            ? template!.InstallerSha256!.ToUpperInvariant()
            : null;

        InspectedArtifactMetadata? inspected = null;
        bool needInspection = trustedSha256 is null
            || (string.IsNullOrWhiteSpace(mapping?.InstallerType) && string.IsNullOrWhiteSpace(template?.InstallerType))
            || (string.IsNullOrWhiteSpace(mapping?.Architecture) && string.IsNullOrWhiteSpace(template?.Architecture));

        if (needInspection)
        {
            string cacheKey = BuildInspectionCacheKey(repo, release, asset);
            inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                cacheKey,
                async ct =>
                {
                    (Stream content, _) = await githubClient.OpenAssetStreamAsync(repo, asset, ct).ConfigureAwait(false);
                    await using (content.ConfigureAwait(false))
                    {
                        InstallerMappingConfig? inspectHint = mapping is null
                            ? null
                            : new InstallerMappingConfig
                            {
                                ArtifactName = "github",
                                InstallerType = mapping.InstallerType,
                                NestedInstallerType = mapping.NestedInstallerType,
                                NestedInstallerFiles = mapping.NestedInstallerFiles,
                                Architecture = mapping.Architecture,
                            };

                        return await inspector
                            .InspectStreamAsync(content, asset.Name, inspectHint, ct)
                            .ConfigureAwait(false);
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }

        string? sha256 = trustedSha256
            ?? inspected?.InstallerSha256?.ToUpperInvariant()
            ?? asset.Sha256Digest;

        if (string.IsNullOrWhiteSpace(sha256))
        {
            return null;
        }

        string installerType = (mapping?.InstallerType
            ?? template?.InstallerType
            ?? inspected?.InstallerType
            ?? InferInstallerType(asset.Name)).ToLowerInvariant();

        string architecture = (mapping?.Architecture
            ?? template?.Architecture
            ?? inspected?.Architecture
            ?? InferArchitectureFromFileName(asset.Name)).ToLowerInvariant();

        string installerKey = BuildInstallerKey(asset.Id, asset.Name);
        string installerUrl = BuildDownloadUrl(opts, baseUrl, pkg.PackageIdentifier, release.TagName, installerKey);

        List<NestedInstallerFileDto>? nestedFiles = mapping?.NestedInstallerFiles?.ConvertAll(static f => new NestedInstallerFileDto
        {
            RelativeFilePath = f.RelativeFilePath,
            PortableCommandAlias = f.PortableCommandAlias,
        })
            ?? template?.NestedInstallerFiles
            ?? inspected?.NestedInstallerFiles?.ToList();

        var dto = new InstallerDto
        {
            InstallerIdentifier = installerKey,
            InstallerSha256 = sha256,
            InstallerUrl = installerUrl,
            Architecture = architecture,
            InstallerLocale = mapping?.InstallerLocale ?? template?.InstallerLocale,
            Platform = mapping?.Platform ?? template?.Platform,
            MinimumOSVersion = mapping?.MinimumOSVersion ?? template?.MinimumOSVersion ?? inspected?.MinimumOSVersion,
            InstallerType = installerType,
            Scope = mapping?.Scope ?? template?.Scope,
            SignatureSha256 = template?.SignatureSha256?.ToUpperInvariant() ?? inspected?.SignatureSha256?.ToUpperInvariant(),
            InstallModes = mapping?.InstallModes ?? template?.InstallModes,
            InstallerSwitches = mapping?.InstallerSwitches ?? template?.InstallerSwitches,
            InstallerSuccessCodes = mapping?.InstallerSuccessCodes ?? template?.InstallerSuccessCodes,
            ExpectedReturnCodes = mapping?.ExpectedReturnCodes ?? template?.ExpectedReturnCodes,
            UpgradeBehavior = mapping?.UpgradeBehavior ?? template?.UpgradeBehavior,
            RepairBehavior = mapping?.RepairBehavior ?? template?.RepairBehavior,
            ElevationRequirement = mapping?.ElevationRequirement ?? template?.ElevationRequirement,
            Commands = mapping?.Commands ?? template?.Commands,
            Protocols = mapping?.Protocols ?? template?.Protocols,
            FileExtensions = mapping?.FileExtensions ?? template?.FileExtensions,
            Dependencies = mapping?.Dependencies ?? template?.Dependencies,
            PackageFamilyName = mapping?.PackageFamilyName ?? template?.PackageFamilyName ?? inspected?.PackageFamilyName,
            ProductCode = mapping?.ProductCode ?? template?.ProductCode ?? inspected?.ProductCode,
            Capabilities = mapping?.Capabilities ?? template?.Capabilities ?? inspected?.Capabilities,
            RestrictedCapabilities = mapping?.RestrictedCapabilities ?? template?.RestrictedCapabilities ?? inspected?.RestrictedCapabilities,
            ReleaseDate = releaseDate,
            AppsAndFeaturesEntries = mapping?.AppsAndFeaturesEntries ?? template?.AppsAndFeaturesEntries ?? inspected?.AppsAndFeaturesEntries,
            NestedInstallerType = mapping?.NestedInstallerType ?? template?.NestedInstallerType ?? inspected?.NestedInstallerType,
            NestedInstallerFiles = nestedFiles,
            ArchiveBinariesDependOnPath = mapping?.ArchiveBinariesDependOnPath ?? template?.ArchiveBinariesDependOnPath,
            DesiredStateConfiguration = mapping?.DesiredStateConfiguration ?? template?.DesiredStateConfiguration,
        };

        return new ResolvedGitHubInstaller(dto, inspected);
    }

    private async Task<IReadOnlyList<GitHubCatalogEntry>> GetEffectiveGitHubPackagesAsync(
        RedirectorOptions opts,
        CancellationToken cancellationToken)
    {
        List<GitHubCatalogEntry> entries = [];
        HashSet<string> claimedIds = new(StringComparer.OrdinalIgnoreCase);

        foreach (GitHubPackageConfig pkg in opts.GitHubPackages)
        {
            if (claimedIds.Add(pkg.PackageIdentifier))
            {
                entries.Add(new GitHubCatalogEntry(pkg, PreloadedReleaseManifests: null));
            }
        }

        foreach (GitHubSourceConfig src in opts.GitHubSources)
        {
            GitHubRepoContext repo = GitHubRepoContext.Parse(
                src.Repository,
                src.ApiBaseUrl,
                src.TokenEnvironmentVariable,
                src.UseGhCliAuth);

            int top = Math.Max(1, src.ReleasesCount ?? opts.BuildsPerPackage);
            IReadOnlyList<GitHubReleaseInfo> releases;
            try
            {
                releases = await GetFilteredReleasesCachedAsync(
                    repo,
                    src.TagPattern,
                    src.ExcludeTagPattern,
                    src.TagRegex,
                    src.ReleaseNamePattern,
                    src.TargetBranch,
                    top,
                    src.IncludePrerelease,
                    src.IncludeDraft,
                    cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "GitHub source discovery failed for '{Repository}'; continuing with remaining sources.", src.Repository);
                continue;
            }

            if (releases.Count == 0)
            {
                continue;
            }

            Dictionary<string, Dictionary<long, List<ParsedWinGetYamlManifest>>> discoveredManifests = new(StringComparer.OrdinalIgnoreCase);
            foreach (GitHubReleaseInfo release in releases)
            {
                IReadOnlyDictionary<string, List<ParsedWinGetYamlManifest>> grouped =
                    await DiscoverReleaseManifestsGroupedAsync(repo, release, src.ManifestAssetPattern, cancellationToken)
                        .ConfigureAwait(false);

                foreach (KeyValuePair<string, List<ParsedWinGetYamlManifest>> kvp in grouped)
                {
                    if (!discoveredManifests.TryGetValue(kvp.Key, out Dictionary<long, List<ParsedWinGetYamlManifest>>? byRelease))
                    {
                        byRelease = [];
                        discoveredManifests[kvp.Key] = byRelease;
                    }

                    byRelease[release.Id] = kvp.Value;
                }
            }

            if (discoveredManifests.Count > 0)
            {
                foreach (KeyValuePair<string, Dictionary<long, List<ParsedWinGetYamlManifest>>> kvp in discoveredManifests)
                {
                    string pkgId = kvp.Key;
                    if (!IsAllowedPackageIdentifier(pkgId, src.AllowedPackageIdentifiers, src.ExcludedPackageIdentifiers))
                    {
                        continue;
                    }

                    if (!claimedIds.Add(pkgId))
                    {
                        continue;
                    }

                    var synthetic = new GitHubPackageConfig
                    {
                        PackageIdentifier = pkgId,
                        Repository = src.Repository,
                        ApiBaseUrl = src.ApiBaseUrl,
                        TokenEnvironmentVariable = src.TokenEnvironmentVariable,
                        UseGhCliAuth = src.UseGhCliAuth,
                        TagPattern = src.TagPattern,
                        ExcludeTagPattern = src.ExcludeTagPattern,
                        TagRegex = src.TagRegex,
                        ReleaseNamePattern = src.ReleaseNamePattern,
                        TargetBranch = src.TargetBranch,
                        IncludePrerelease = src.IncludePrerelease,
                        IncludeDraft = src.IncludeDraft,
                        Channel = src.Channel,
                        ReleasesCount = src.ReleasesCount,
                        VersionSource = VersionSourceMode.PackageMetadata,
                        ManifestAssetPattern = src.ManifestAssetPattern,
                        TrustManifestHashes = src.TrustManifestHashes,
                    };

                    entries.Add(new GitHubCatalogEntry(synthetic, kvp.Value));
                }

                continue;
            }

            // No release-attached WinGet manifests found: expose direct installer assets under PackageIdentifier or Owner.Repo.
            bool hasAnyInstallableAsset = releases.Any(r => r.Assets.Any(a => IsDirectInstallerAsset(a.Name)));
            if (!hasAnyInstallableAsset)
            {
                continue;
            }

            string inferredId = !string.IsNullOrWhiteSpace(src.PackageIdentifier)
                ? src.PackageIdentifier.Trim()
                : !string.IsNullOrWhiteSpace(src.PackageIdentifierPrefix)
                    ? $"{src.PackageIdentifierPrefix.Trim().TrimEnd('.')}.{SanitizeIdentifierSegment(repo.Repo)}"
                    : $"{SanitizeIdentifierSegment(repo.Owner)}.{SanitizeIdentifierSegment(repo.Repo)}";

            if (!IsAllowedPackageIdentifier(inferredId, src.AllowedPackageIdentifiers, src.ExcludedPackageIdentifiers) || !claimedIds.Add(inferredId))
            {
                continue;
            }

            var directPkg = new GitHubPackageConfig
            {
                PackageIdentifier = inferredId,
                Repository = src.Repository,
                ApiBaseUrl = src.ApiBaseUrl,
                TokenEnvironmentVariable = src.TokenEnvironmentVariable,
                UseGhCliAuth = src.UseGhCliAuth,
                TagPattern = src.TagPattern,
                ExcludeTagPattern = src.ExcludeTagPattern,
                TagRegex = src.TagRegex,
                ReleaseNamePattern = src.ReleaseNamePattern,
                TargetBranch = src.TargetBranch,
                IncludePrerelease = src.IncludePrerelease,
                IncludeDraft = src.IncludeDraft,
                Channel = src.Channel,
                ReleasesCount = src.ReleasesCount,
                VersionSource = VersionSourceMode.BuildNumber,
                TrustManifestHashes = src.TrustManifestHashes,
            };

            entries.Add(new GitHubCatalogEntry(directPkg, PreloadedReleaseManifests: null));
        }

        return entries;
    }

    private async Task<GitHubCatalogEntry?> FindGitHubPackageAsync(
        RedirectorOptions opts,
        string packageIdentifier,
        CancellationToken cancellationToken)
    {
        GitHubPackageConfig? explicitPkg = opts.GitHubPackages.FirstOrDefault(p =>
            string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
        if (explicitPkg is not null)
        {
            return new GitHubCatalogEntry(explicitPkg, PreloadedReleaseManifests: null);
        }

        if (opts.GitHubSources.Count == 0)
        {
            return null;
        }

        IReadOnlyList<GitHubCatalogEntry> all = await GetEffectiveGitHubPackagesAsync(opts, cancellationToken)
            .ConfigureAwait(false);
        return all.FirstOrDefault(e =>
            string.Equals(e.Package.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyList<GitHubReleaseInfo>> GetFilteredReleasesCachedAsync(
        GitHubRepoContext repo,
        string? tagPattern,
        string? excludeTagPattern,
        string? tagRegex,
        string? releaseNamePattern,
        string? targetBranch,
        int top,
        bool includePrerelease,
        bool includeDraft,
        CancellationToken cancellationToken)
    {
        string cacheKey = string.Join(
            "|",
            "gh-releases",
            repo.NormalizedApiBaseUrl,
            repo.FullName,
            top.ToString(CultureInfo.InvariantCulture),
            includePrerelease.ToString(),
            includeDraft.ToString(),
            tagPattern ?? "*",
            excludeTagPattern ?? "*",
            tagRegex ?? "*",
            releaseNamePattern ?? "*",
            targetBranch ?? "*");

        var filter = new GitHubReleaseFilter(
            TagPattern: tagPattern,
            ExcludeTagPattern: excludeTagPattern,
            TagRegex: tagRegex,
            ReleaseNamePattern: releaseNamePattern,
            TargetBranch: targetBranch);

        return await metadataCache.GetOrFetchGitHubReleasesAsync(
            cacheKey,
            async ct =>
            {
                IReadOnlyList<GitHubReleaseInfo> raw = await githubClient
                    .GetReleasesAsync(repo, top, includePrerelease, includeDraft, filter, ct)
                    .ConfigureAwait(false);

                return raw.Take(top).ToList();
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ParsedWinGetYamlManifest>> TryLoadReleaseManifestsAsync(
        GitHubRepoContext repo,
        GitHubPackageConfig pkg,
        GitHubReleaseInfo release,
        IReadOnlyDictionary<long, List<ParsedWinGetYamlManifest>>? preloaded,
        CancellationToken cancellationToken)
    {
        if (preloaded is not null && preloaded.TryGetValue(release.Id, out List<ParsedWinGetYamlManifest>? pre))
        {
            return pre;
        }

        if (string.IsNullOrWhiteSpace(pkg.ManifestAssetPattern))
        {
            return [];
        }

        IReadOnlyDictionary<string, List<ParsedWinGetYamlManifest>> grouped =
            await DiscoverReleaseManifestsGroupedAsync(repo, release, pkg.ManifestAssetPattern, cancellationToken)
                .ConfigureAwait(false);

        if (grouped.TryGetValue(pkg.PackageIdentifier, out List<ParsedWinGetYamlManifest>? matched))
        {
            return matched;
        }

        return grouped.Values.SelectMany(static l => l).ToList();
    }

    private async Task<IReadOnlyDictionary<string, List<ParsedWinGetYamlManifest>>> DiscoverReleaseManifestsGroupedAsync(
        GitHubRepoContext repo,
        GitHubReleaseInfo release,
        string? manifestAssetPattern,
        CancellationToken cancellationToken)
    {
        List<GitHubReleaseAssetInfo> candidates = release.Assets
            .Where(a => WinGetYamlManifestLoader.IsSupportedManifestFile(a.Name)
                && (string.IsNullOrWhiteSpace(manifestAssetPattern)
                    || FileSystemName.MatchesSimpleExpression(manifestAssetPattern, a.Name, ignoreCase: true)))
            .ToList();

        if (candidates.Count == 0)
        {
            return new Dictionary<string, List<ParsedWinGetYamlManifest>>(StringComparer.OrdinalIgnoreCase);
        }

        string cacheKey = $"gh-manifests|{repo.NormalizedApiBaseUrl}|{repo.FullName}|{release.Id}|{manifestAssetPattern ?? "*"}";
        return await metadataCache.GetOrCreateArtifactMetadataAsync(
            cacheKey,
            async ct =>
            {
                List<(string FileName, string Content)> files = [];
                foreach (GitHubReleaseAssetInfo asset in candidates)
                {
                    try
                    {
                        string content = await githubClient.DownloadAssetTextAsync(repo, asset, ct).ConfigureAwait(false);
                        files.Add((asset.Name, content));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Failed downloading GitHub manifest asset '{Asset}' from {Repo}@{Tag}.", asset.Name, repo.FullName, release.TagName);
                    }
                }

                IReadOnlyList<ParsedWinGetYamlManifest> parsed =
                    WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage(files, logger);
                var grouped = new Dictionary<string, List<ParsedWinGetYamlManifest>>(StringComparer.OrdinalIgnoreCase);
                foreach (ParsedWinGetYamlManifest m in parsed)
                {
                    if (string.IsNullOrWhiteSpace(m.PackageIdentifier))
                    {
                        continue;
                    }

                    if (!grouped.TryGetValue(m.PackageIdentifier, out List<ParsedWinGetYamlManifest>? bucket))
                    {
                        bucket = [];
                        grouped[m.PackageIdentifier] = bucket;
                    }

                    bucket.Add(m);
                }

                return (IReadOnlyDictionary<string, List<ParsedWinGetYamlManifest>>)grouped;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static List<GitHubReleaseAssetInfo> MatchAssetsForMapping(
        IReadOnlyList<GitHubReleaseAssetInfo> assets,
        GitHubInstallerMappingConfig mapping)
    {
        if (!string.IsNullOrWhiteSpace(mapping.AssetName))
        {
            return assets
                .Where(a => string.Equals(a.Name, mapping.AssetName.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(mapping.AssetPattern))
        {
            string pattern = mapping.AssetPattern.Trim();
            return assets
                .Where(a => FileSystemName.MatchesSimpleExpression(pattern, a.Name, ignoreCase: true))
                .ToList();
        }

        return [];
    }

    private static YamlInstallerTemplate? FindMatchingManifestTemplate(
        ParsedWinGetYamlManifest? manifest,
        GitHubReleaseAssetInfo asset,
        string? mappedArch)
    {
        if (manifest is not { Installers.Count: > 0 })
        {
            return null;
        }

        foreach (YamlInstallerTemplate t in manifest.Installers)
        {
            string? urlFile = ExtractFileNameFromUrl(t.InstallerUrl);
            if (!string.IsNullOrWhiteSpace(urlFile)
                && string.Equals(urlFile, asset.Name, StringComparison.OrdinalIgnoreCase))
            {
                return t;
            }
        }

        if (!string.IsNullOrWhiteSpace(mappedArch))
        {
            return manifest.Installers.FirstOrDefault(t =>
                string.Equals(t.Architecture, mappedArch, StringComparison.OrdinalIgnoreCase));
        }

        return manifest.Installers.Count == 1 ? manifest.Installers[0] : null;
    }

    private static GitHubReleaseAssetInfo? MatchAssetForManifestTemplate(
        IReadOnlyList<GitHubReleaseAssetInfo> assets,
        YamlInstallerTemplate template)
    {
        string? urlFile = ExtractFileNameFromUrl(template.InstallerUrl);
        if (!string.IsNullOrWhiteSpace(urlFile))
        {
            GitHubReleaseAssetInfo? byName = assets.FirstOrDefault(a =>
                string.Equals(a.Name, urlFile, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName;
            }
        }

        if (!string.IsNullOrWhiteSpace(template.Architecture))
        {
            List<GitHubReleaseAssetInfo> byArch = assets
                .Where(a => IsDirectInstallerAsset(a.Name)
                    && string.Equals(InferArchitectureFromFileName(a.Name), template.Architecture, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (byArch.Count == 1)
            {
                return byArch[0];
            }
        }

        return null;
    }

    private static string? ExtractFileNameFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        }

        return Path.GetFileName(url);
    }

    internal static bool IsDirectInstallerAsset(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        string lower = fileName.ToLowerInvariant();
        if (lower.Contains("symbols", StringComparison.Ordinal)
            || lower.Contains("checksum", StringComparison.Ordinal)
            || lower.EndsWith(".pdb", StringComparison.Ordinal)
            || lower.EndsWith(".sig", StringComparison.Ordinal)
            || lower.EndsWith(".asc", StringComparison.Ordinal)
            || lower.EndsWith(".sha256", StringComparison.Ordinal))
        {
            return false;
        }

        return DirectInstallerExtensions.Any(ext => lower.EndsWith(ext, StringComparison.Ordinal));
    }

    internal static string InferInstallerType(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".msixbundle", StringComparison.Ordinal) || lower.EndsWith(".msix", StringComparison.Ordinal))
        {
            return "msix";
        }

        if (lower.EndsWith(".appxbundle", StringComparison.Ordinal) || lower.EndsWith(".appx", StringComparison.Ordinal))
        {
            return "appx";
        }

        if (lower.EndsWith(".msi", StringComparison.Ordinal))
        {
            return "msi";
        }

        if (lower.EndsWith(".zip", StringComparison.Ordinal))
        {
            return "zip";
        }

        if (FontMetadataInspector.IsFontExtension(lower))
        {
            return "font";
        }

        return "exe";
    }

    internal static string InferArchitectureFromFileName(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        if (lower.Contains("arm64", StringComparison.Ordinal) || lower.Contains("aarch64", StringComparison.Ordinal))
        {
            return "arm64";
        }

        if (lower.Contains("x64", StringComparison.Ordinal)
            || lower.Contains("amd64", StringComparison.Ordinal)
            || lower.Contains("x86_64", StringComparison.Ordinal)
            || lower.Contains("win64", StringComparison.Ordinal))
        {
            return "x64";
        }

        if (lower.Contains("x86", StringComparison.Ordinal)
            || lower.Contains("win32", StringComparison.Ordinal)
            || lower.Contains("i386", StringComparison.Ordinal)
            || lower.Contains("i686", StringComparison.Ordinal))
        {
            return "x86";
        }

        if (lower.EndsWith(".msixbundle", StringComparison.Ordinal)
            || lower.EndsWith(".appxbundle", StringComparison.Ordinal)
            || FontMetadataInspector.IsFontExtension(lower))
        {
            return "neutral";
        }

        return "x64";
    }

    private static string ResolveVersionString(
        GitHubPackageConfig pkg,
        GitHubReleaseInfo release,
        ParsedWinGetYamlManifest? manifest,
        IEnumerable<InspectedArtifactMetadata> inspectedList)
    {
        if (pkg.VersionSource == VersionSourceMode.BuildNumberRegex && !string.IsNullOrWhiteSpace(pkg.VersionRegex))
        {
            Match match = Regex.Match(release.TagName, pkg.VersionRegex, RegexOptions.None, TimeSpan.FromSeconds(1));
            if (match.Success)
            {
                return match.Groups.Count > 1 && !string.IsNullOrWhiteSpace(match.Groups[1].Value)
                    ? match.Groups[1].Value
                    : match.Value;
            }
        }

        if (pkg.VersionSource == VersionSourceMode.PackageMetadata)
        {
            if (!string.IsNullOrWhiteSpace(manifest?.PackageVersion))
            {
                return manifest.PackageVersion;
            }

            string? inspectedVer = inspectedList
                .Select(m => m.PackageVersion)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            if (!string.IsNullOrWhiteSpace(inspectedVer))
            {
                return inspectedVer;
            }
        }

        return NormalizeTagVersion(release.TagName);
    }

    internal static string NormalizeTagVersion(string tagName)
    {
        string trimmed = tagName.Trim();
        if (trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V') && char.IsDigit(trimmed[1]))
        {
            return trimmed[1..];
        }

        return trimmed;
    }

    private static string BuildDownloadUrl(
        RedirectorOptions opts,
        string baseUrl,
        string packageIdentifier,
        string releaseTag,
        string installerKey)
    {
        string trimmedBase = baseUrl.TrimEnd('/');
        string path = $"{trimmedBase}/github-artifacts/{Uri.EscapeDataString(packageIdentifier)}/{Uri.EscapeDataString(releaseTag)}/{Uri.EscapeDataString(installerKey)}";

        if (string.IsNullOrEmpty(opts.CallerHeaderSecret))
        {
            return path;
        }

        long exp = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
        string sig = ArtifactUrlSignature.SignGitHub(opts.CallerHeaderSecret, packageIdentifier, releaseTag, installerKey, exp);
        return $"{path}?sig={Uri.EscapeDataString(sig)}&exp={exp}";
    }

    private static string BuildInstallerKey(long assetId, string assetName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{assetId}|{assetName}"));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    private static string BuildInspectionKeyPrefix(GitHubRepoContext repo)
        => $"gh|{repo.NormalizedApiBaseUrl}|{repo.FullName}|";

    private static string BuildInspectionCacheKey(
        GitHubRepoContext repo,
        GitHubReleaseInfo release,
        GitHubReleaseAssetInfo asset)
        => $"gh|{repo.NormalizedApiBaseUrl}|{repo.FullName}|{release.Id}|{asset.Id}|{asset.Size}";

    private static GitHubRepoContext ResolveRepo(GitHubPackageConfig pkg)
        => GitHubRepoContext.Parse(pkg.Repository, pkg.ApiBaseUrl, pkg.TokenEnvironmentVariable, pkg.UseGhCliAuth);

    private static ParsedWinGetYamlManifest? LoadLocalYamlIfConfigured(GitHubPackageConfig pkg)
        => string.IsNullOrWhiteSpace(pkg.YamlManifestPath)
            ? null
            : WinGetYamlManifestLoader.LoadFromPath(pkg.YamlManifestPath);

    private static bool IsAllowedPackageIdentifier(
        string packageIdentifier,
        List<string>? allowlist,
        List<string>? excludeList)
    {
        bool allowed = allowlist is null
            || allowlist.Count == 0
            || allowlist.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, packageIdentifier, ignoreCase: true));

        if (!allowed)
        {
            return false;
        }

        return excludeList is null
            || excludeList.Count == 0
            || !excludeList.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, packageIdentifier, ignoreCase: true));
    }

    private static bool IsValidSha256(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Trim().Length == 64 && value.Trim().All(Uri.IsHexDigit);

    private static string SanitizeIdentifierSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
            {
                sb.Append(c);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "Package";
    }

    private static bool MatchesSearchCriteria(
        GitHubPackageConfig pkg,
        GitHubRepoContext repo,
        ParsedWinGetYamlManifest? yaml,
        List<InspectedArtifactMetadata> inspectedList,
        ManifestSearchRequestDto request)
    {
        if (request.Query is not null && !string.IsNullOrWhiteSpace(request.Query.KeyWord))
        {
            if (!MatchesAnyField(pkg, repo, yaml, inspectedList, request.Query.KeyWord, request.Query.MatchType))
            {
                return false;
            }
        }

        if (request.Inclusions is { Count: > 0 })
        {
            bool anyInclusionMatched = request.Inclusions.Any(filter =>
                MatchesFilter(pkg, repo, yaml, inspectedList, filter));
            if (!anyInclusionMatched)
            {
                return false;
            }
        }

        if (request.Filters is { Count: > 0 })
        {
            foreach (SearchRequestPackageMatchFilterDto filter in request.Filters)
            {
                if (!MatchesFilter(pkg, repo, yaml, inspectedList, filter))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool MatchesAnyField(
        GitHubPackageConfig pkg,
        GitHubRepoContext repo,
        ParsedWinGetYamlManifest? yaml,
        List<InspectedArtifactMetadata> inspectedList,
        string keyword,
        string? matchType)
    {
        IEnumerable<string?> candidates =
        [
            pkg.PackageIdentifier,
            pkg.PackageName ?? yaml?.PackageName ?? repo.Repo,
            pkg.Publisher ?? yaml?.Publisher ?? repo.Owner,
            pkg.Moniker ?? yaml?.Moniker,
            pkg.ShortDescription ?? yaml?.ShortDescription,
        ];

        IEnumerable<string?> tagCandidates = (pkg.Tags ?? yaml?.Tags ?? []).Cast<string?>();
        IEnumerable<string?> inspectedCandidates = inspectedList.SelectMany<InspectedArtifactMetadata, string?>(m =>
            [m.PackageName, m.Publisher, m.PackageFamilyName, m.ProductCode]);

        return candidates.Concat(tagCandidates).Concat(inspectedCandidates)
            .Any(v => MatchesValue(v, keyword, matchType));
    }

    private static bool MatchesFilter(
        GitHubPackageConfig pkg,
        GitHubRepoContext repo,
        ParsedWinGetYamlManifest? yaml,
        List<InspectedArtifactMetadata> inspectedList,
        SearchRequestPackageMatchFilterDto filter)
    {
        string? keyword = filter.RequestMatch?.KeyWord;
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return true;
        }

        string? matchType = filter.RequestMatch?.MatchType;
        string field = filter.PackageMatchField ?? string.Empty;

        return field.ToLowerInvariant() switch
        {
            "packageidentifier" => MatchesValue(pkg.PackageIdentifier, keyword, matchType),
            "packagename" => MatchesValue(pkg.PackageName ?? yaml?.PackageName ?? repo.Repo, keyword, matchType),
            "publisher" => MatchesValue(pkg.Publisher ?? yaml?.Publisher ?? repo.Owner, keyword, matchType),
            "moniker" => MatchesValue(pkg.Moniker ?? yaml?.Moniker, keyword, matchType),
            "tag" => (pkg.Tags ?? yaml?.Tags ?? []).Any(t => MatchesValue(t, keyword, matchType)),
            "command" => pkg.Installers.SelectMany(i => i.Commands ?? [])
                .Concat(yaml?.Installers.SelectMany(i => i.Commands ?? []) ?? [])
                .Any(c => MatchesValue(c, keyword, matchType)),
            "packagefamilyname" => pkg.Installers.Select(i => i.PackageFamilyName)
                .Concat(yaml?.Installers.Select(i => i.PackageFamilyName) ?? [])
                .Concat(inspectedList.Select(m => m.PackageFamilyName))
                .Any(v => MatchesValue(v, keyword, matchType)),
            "productcode" => pkg.Installers.Select(i => i.ProductCode)
                .Concat(yaml?.Installers.Select(i => i.ProductCode) ?? [])
                .Concat(inspectedList.Select(m => m.ProductCode))
                .Any(v => MatchesValue(v, keyword, matchType)),
            _ => MatchesAnyField(pkg, repo, yaml, inspectedList, keyword, matchType),
        };
    }

    private static bool MatchesValue(string? candidate, string keyword, string? matchType)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        return (matchType ?? "Substring").ToLowerInvariant() switch
        {
            "exact" => string.Equals(candidate, keyword, StringComparison.Ordinal),
            "caseinsensitive" => string.Equals(candidate, keyword, StringComparison.OrdinalIgnoreCase),
            "startswith" => candidate.StartsWith(keyword, StringComparison.OrdinalIgnoreCase),
            _ => candidate.Contains(keyword, StringComparison.OrdinalIgnoreCase),
        };
    }

    private static List<string> CollectDistinct(IEnumerable<string?> values)
        => values
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Select(static s => s!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private sealed record GitHubCatalogEntry(
        GitHubPackageConfig Package,
        IReadOnlyDictionary<long, List<ParsedWinGetYamlManifest>>? PreloadedReleaseManifests);

    private sealed record ResolvedGitHubInstaller(
        InstallerDto Dto,
        InspectedArtifactMetadata? Inspected);
}
