using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Inspection;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Catalog;

public sealed record ArtifactDownloadPlan(
    string FileName,
    long? ContentLength,
    Func<Stream, CancellationToken, Task> CopyToAsync);

public interface ICatalogService
{
    InformationResponseData GetInformation();

    Task<ManifestSearchResultDto> SearchAsync(
        ManifestSearchRequestDto request,
        CancellationToken cancellationToken = default);

    Task<ManifestSingleResponseDto?> GetManifestAsync(
        string packageIdentifier,
        string? version,
        string? channel,
        string baseUrl,
        CancellationToken cancellationToken = default,
        string? contractVersion = null);

    Task<ArtifactDownloadPlan?> PrepareArtifactDownloadAsync(
        string packageIdentifier,
        int buildId,
        string installerKey,
        CancellationToken cancellationToken = default);

    Task<ArtifactDownloadPlan?> PrepareFeedArtifactDownloadAsync(
        string packageIdentifier,
        string version,
        string installerKey,
        CancellationToken cancellationToken = default);

    Task<ArtifactDownloadPlan?> PrepareNuGetArtifactDownloadAsync(
        string packageIdentifier,
        string version,
        string installerKey,
        CancellationToken cancellationToken = default);

    Task<ArtifactDownloadPlan?> PrepareGitHubArtifactDownloadAsync(
        string packageIdentifier,
        string releaseTag,
        string installerKey,
        CancellationToken cancellationToken = default);
}

internal sealed class CatalogService(
    IOptionsMonitor<RedirectorOptions> optionsMonitor,
    IAdoArtifactClient adoClient,
    IMetadataCache metadataCache,
    CompositeInstallerInspector inspector,
    FeedCatalogService feedCatalog,
    NuGetCatalogService nugetCatalog,
    GitHubCatalogService githubCatalog,
    DotNetRuntimeCatalogService dotnetRuntimeCatalog,
    ILogger<CatalogService> logger) : ICatalogService
{
    private static readonly IReadOnlyList<string> SupportedContractVersions = ["1.4.0", "1.6.0", "1.10.0", "1.12.0", "1.28.0"];
    private static readonly Version ContractVersion112 = new(1, 12, 0);
    private static readonly Version ContractVersion128 = new(1, 28, 0);
    private static readonly IReadOnlyList<string> UnsupportedQueryParams = ["Channel", "Market"];
    private static readonly IReadOnlyList<string> UnsupportedMatchFields = ["Market"];

    public InformationResponseData GetInformation()
    {
        RedirectorOptions opts = optionsMonitor.CurrentValue;
        return new InformationResponseData
        {
            SourceIdentifier = opts.SourceIdentifier,
            ServerSupportedVersions = SupportedContractVersions,
            UnsupportedPackageMatchFields = UnsupportedMatchFields,
            UnsupportedQueryParameters = UnsupportedQueryParams,
            Authentication = new SourceAuthenticationDto { AuthenticationType = "none" },
        };
    }

    public async Task<ManifestSearchResultDto> SearchAsync(
        ManifestSearchRequestDto request,
        CancellationToken cancellationToken = default)
    {
        RedirectorOptions opts = optionsMonitor.CurrentValue;
        IReadOnlyList<CatalogPackageEntry> catalogEntries = await GetEffectiveCatalogPackagesAsync(opts, cancellationToken)
            .ConfigureAwait(false);

        List<ManifestSearchResponseItemDto> matches = [];
        int maxResults = request.MaximumResults is > 0 ? request.MaximumResults.Value : int.MaxValue;

        foreach (CatalogPackageEntry entry in catalogEntries)
        {
            if (matches.Count >= maxResults)
            {
                break;
            }

            PackageMappingConfig pkg = entry.Package;
            AdoOrgContext org = ResolveOrg(opts, pkg);
            int top = Math.Max(1, pkg.BuildsCount ?? opts.BuildsPerPackage);
            AdoBuildQuery query = CreateBuildQuery(pkg, top, out string? wildcardBranchPattern);
            string buildsKey = BuildBuildsCacheKey(org, query, wildcardBranchPattern, pkg.BuildNumberRegex, pkg.RequiredStages, pkg.AllowStageWarnings);

            IReadOnlyList<AdoBuildInfo> builds = await metadataCache.GetOrFetchBuildsAsync(
                buildsKey,
                ct => adoClient.GetSucceededBuildsAsync(org, query, ct),
                cancellationToken).ConfigureAwait(false);
            IReadOnlyList<AdoBuildInfo> filteredBuilds = await FilterBuildsForPackageAsync(
                org,
                pkg,
                builds,
                wildcardBranchPattern,
                top,
                cancellationToken).ConfigureAwait(false);

            List<AdoBuildInfo> relevantBuilds = entry.PreloadedBuildManifests is not null
                ? filteredBuilds.Where(b => entry.PreloadedBuildManifests.ContainsKey(b.Id)).ToList()
                : filteredBuilds.ToList();

            if (relevantBuilds.Count == 0)
            {
                continue;
            }

            ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
            IReadOnlyList<ParsedWinGetYamlManifest> latestBuildManifests = localYaml is not null
                ? [localYaml]
                : await TryLoadArtifactManifestsAsync(
                    org,
                    pkg,
                    relevantBuilds[0],
                    entry.PreloadedBuildManifests,
                    cancellationToken).ConfigureAwait(false);
            ParsedWinGetYamlManifest? latestYaml = latestBuildManifests.FirstOrDefault();

            List<InspectedArtifactMetadata> packageCachedInspected = CollectCachedMetadataForPackage(
                org,
                pkg);

            if (!MatchesSearchCriteria(pkg, latestYaml, packageCachedInspected, request))
            {
                continue;
            }

            List<ManifestSearchVersionDto> versionDtos = [];
            HashSet<string> seenVersions = new(StringComparer.OrdinalIgnoreCase);
            foreach (AdoBuildInfo build in relevantBuilds)
            {
                IReadOnlyList<ParsedWinGetYamlManifest> buildManifests = localYaml is not null
                    ? [localYaml]
                    : await TryLoadArtifactManifestsAsync(
                        org,
                        pkg,
                        build,
                        entry.PreloadedBuildManifests,
                        cancellationToken).ConfigureAwait(false);

                if (buildManifests.Count == 0)
                {
                    await AddSearchVersionAsync(org, pkg, build, buildYaml: null, entry.PreferredInstallerArtifactName, versionDtos, seenVersions, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    foreach (ParsedWinGetYamlManifest buildYaml in buildManifests)
                    {
                        await AddSearchVersionAsync(org, pkg, build, buildYaml, entry.PreferredInstallerArtifactName, versionDtos, seenVersions, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            string? firstCachedName = packageCachedInspected.Select(m => m.PackageName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            string? firstCachedPublisher = packageCachedInspected.Select(m => m.Publisher).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

            matches.Add(new ManifestSearchResponseItemDto
            {
                PackageIdentifier = pkg.PackageIdentifier,
                PackageName = pkg.PackageName ?? latestYaml?.PackageName ?? firstCachedName ?? pkg.PackageIdentifier,
                Publisher = pkg.Publisher ?? latestYaml?.Publisher ?? firstCachedPublisher ?? "Unknown",
                Versions = versionDtos,
            });
        }

        if (matches.Count < maxResults)
        {
            List<ManifestSearchResponseItemDto> feedMatches = await feedCatalog
                .SearchAsync(opts, request, maxResults - matches.Count, cancellationToken)
                .ConfigureAwait(false);

            HashSet<string> seenIdentifiers = matches
                .Select(m => m.PackageIdentifier)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (ManifestSearchResponseItemDto fm in feedMatches)
            {
                if (matches.Count >= maxResults)
                {
                    break;
                }

                if (seenIdentifiers.Add(fm.PackageIdentifier))
                {
                    matches.Add(fm);
                }
            }
        }

        if (matches.Count < maxResults)
        {
            List<ManifestSearchResponseItemDto> nugetMatches = await nugetCatalog
                .SearchAsync(opts, request, maxResults - matches.Count, cancellationToken)
                .ConfigureAwait(false);

            HashSet<string> seenIdentifiers = matches
                .Select(m => m.PackageIdentifier)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (ManifestSearchResponseItemDto nm in nugetMatches)
            {
                if (matches.Count >= maxResults)
                {
                    break;
                }

                if (seenIdentifiers.Add(nm.PackageIdentifier))
                {
                    matches.Add(nm);
                }
            }
        }

        if (matches.Count < maxResults)
        {
            List<ManifestSearchResponseItemDto> githubMatches = await githubCatalog
                .SearchAsync(opts, request, maxResults - matches.Count, cancellationToken)
                .ConfigureAwait(false);

            HashSet<string> seenIdentifiers = matches
                .Select(m => m.PackageIdentifier)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (ManifestSearchResponseItemDto gm in githubMatches)
            {
                if (matches.Count >= maxResults)
                {
                    break;
                }

                if (seenIdentifiers.Add(gm.PackageIdentifier))
                {
                    matches.Add(gm);
                }
            }
        }

        if (matches.Count < maxResults)
        {
            List<ManifestSearchResponseItemDto> runtimeMatches = await dotnetRuntimeCatalog
                .SearchAsync(request, cancellationToken)
                .ConfigureAwait(false);

            HashSet<string> seenIdentifiers = matches
                .Select(m => m.PackageIdentifier)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (ManifestSearchResponseItemDto rm in runtimeMatches)
            {
                if (matches.Count >= maxResults)
                {
                    break;
                }

                if (seenIdentifiers.Add(rm.PackageIdentifier))
                {
                    matches.Add(rm);
                }
            }
        }

        return new ManifestSearchResultDto
        {
            Data = matches,
        };
    }

    private async Task AddSearchVersionAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ParsedWinGetYamlManifest? buildYaml,
        string? preferredInstallerArtifactName,
        List<ManifestSearchVersionDto> versionDtos,
        HashSet<string> seenVersions,
        CancellationToken cancellationToken)
    {
        (string version, List<InspectedArtifactMetadata> inspectedList) =
            await ResolveBuildVersionAndCachedMetadataAsync(
                org,
                pkg,
                build,
                buildYaml,
                preferredInstallerArtifactName,
                forceInspectForVersion: pkg.VersionSource == VersionSourceMode.PackageMetadata && string.IsNullOrWhiteSpace(buildYaml?.PackageVersion),
                cancellationToken).ConfigureAwait(false);

        if (!seenVersions.Add(version))
        {
            return;
        }

        List<string> pfns = CollectDistinct(
            pkg.Installers.Select(i => i.PackageFamilyName)
                .Concat(buildYaml?.Installers.Select(i => i.PackageFamilyName) ?? [])
                .Concat(inspectedList.Select(m => m.PackageFamilyName)));
        List<string> productCodes = CollectDistinct(
            pkg.Installers.Select(i => i.ProductCode)
                .Concat(buildYaml?.Installers.Select(i => i.ProductCode) ?? [])
                .Concat(inspectedList.Select(m => m.ProductCode))
                .Concat(buildYaml?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.ProductCode) ?? []));
        List<string> upgradeCodes = CollectDistinct(
            pkg.Installers.Select(i => i.UpgradeCode)
                .Concat(buildYaml?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.UpgradeCode) ?? [])
                .Concat(inspectedList.Select(m => m.UpgradeCode)));
        List<string> arpVersions = CollectDistinct(
            pkg.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion)
                .Concat(buildYaml?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion) ?? [])
                .Concat(inspectedList.SelectMany(m => m.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion)));

        versionDtos.Add(new ManifestSearchVersionDto
        {
            PackageVersion = version,
            Channel = null,
            PackageFamilyNames = pfns.Count > 0 ? pfns : null,
            ProductCodes = productCodes.Count > 0 ? productCodes : null,
            UpgradeCodes = upgradeCodes.Count > 0 ? upgradeCodes : null,
            AppsAndFeaturesEntryVersions = arpVersions.Count > 0 ? arpVersions : null,
        });
    }

    public async Task<ManifestSingleResponseDto?> GetManifestAsync(
        string packageIdentifier,
        string? version,
        string? channel,
        string baseUrl,
        CancellationToken cancellationToken = default,
        string? contractVersion = null)
    {
        ManifestSingleResponseDto? response = await GetManifestCoreAsync(
            packageIdentifier,
            version,
            channel,
            baseUrl,
            cancellationToken).ConfigureAwait(false);
        return ApplyContractVersionCompatibility(response, contractVersion);
    }

    private async Task<ManifestSingleResponseDto?> GetManifestCoreAsync(
        string packageIdentifier,
        string? version,
        string? channel,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        RedirectorOptions opts = optionsMonitor.CurrentValue;

        // Precedence: explicit Packages -> explicit FeedPackages -> explicit NuGetPackages -> explicit GitHubPackages -> PipelineSources -> FeedSources -> NuGetSources -> GitHubSources -> proxied Microsoft.DotNet.* runtimes
        bool isExplicitPipeline = opts.Packages.Any(p => string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
        if (!isExplicitPipeline)
        {
            bool isExplicitFeed = opts.FeedPackages.Any(p => string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
            if (isExplicitFeed)
            {
                return await feedCatalog.GetManifestAsync(opts, packageIdentifier, version, channel, baseUrl, cancellationToken)
                    .ConfigureAwait(false);
            }

            bool isExplicitNuGet = opts.NuGetPackages.Any(p => string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
            if (isExplicitNuGet)
            {
                return await nugetCatalog.GetManifestAsync(opts, packageIdentifier, version, channel, baseUrl, cancellationToken)
                    .ConfigureAwait(false);
            }

            bool isExplicitGitHub = opts.GitHubPackages.Any(p => string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
            if (isExplicitGitHub)
            {
                return await githubCatalog.GetManifestAsync(opts, packageIdentifier, version, channel, baseUrl, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        CatalogPackageEntry? entry = await FindCatalogPackageAsync(opts, packageIdentifier, cancellationToken)
            .ConfigureAwait(false);

        if (entry is null)
        {
            ManifestSingleResponseDto? feedManifest = await feedCatalog
                .GetManifestAsync(opts, packageIdentifier, version, channel, baseUrl, cancellationToken)
                .ConfigureAwait(false);
            if (feedManifest is not null)
            {
                return feedManifest;
            }

            ManifestSingleResponseDto? nugetManifest = await nugetCatalog
                .GetManifestAsync(opts, packageIdentifier, version, channel, baseUrl, cancellationToken)
                .ConfigureAwait(false);
            if (nugetManifest is not null)
            {
                return nugetManifest;
            }

            ManifestSingleResponseDto? githubManifest = await githubCatalog
                .GetManifestAsync(opts, packageIdentifier, version, channel, baseUrl, cancellationToken)
                .ConfigureAwait(false);
            if (githubManifest is not null)
            {
                return githubManifest;
            }

            return await dotnetRuntimeCatalog
                .GetManifestAsync(packageIdentifier, version, cancellationToken)
                .ConfigureAwait(false);
        }

        PackageMappingConfig pkg = entry.Package;
        if (!string.IsNullOrWhiteSpace(channel) && !string.Equals(pkg.Channel, channel, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        AdoOrgContext org = ResolveOrg(opts, pkg);
        int top = Math.Max(1, pkg.BuildsCount ?? opts.BuildsPerPackage);
        AdoBuildQuery query = CreateBuildQuery(pkg, top, out string? wildcardBranchPattern);
        string buildsKey = BuildBuildsCacheKey(org, query, wildcardBranchPattern, pkg.BuildNumberRegex, pkg.RequiredStages, pkg.AllowStageWarnings);

        IReadOnlyList<AdoBuildInfo> builds = await metadataCache.GetOrFetchBuildsAsync(
            buildsKey,
            ct => adoClient.GetSucceededBuildsAsync(org, query, ct),
            cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AdoBuildInfo> filteredBuilds = await FilterBuildsForPackageAsync(
            org,
            pkg,
            builds,
            wildcardBranchPattern,
            top,
            cancellationToken).ConfigureAwait(false);

        if (filteredBuilds.Count == 0)
        {
            logger.LogWarning(
                "No succeeded builds found for package {PackageIdentifier} (Project={Project}, DefinitionId={DefinitionId}, Branch={Branch}).",
                pkg.PackageIdentifier, pkg.Project, pkg.DefinitionId, pkg.Branch ?? "<any>");
            return null;
        }

        ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
        List<PackageVersionDto> versions = [];
        HashSet<string> seenVersions = new(StringComparer.OrdinalIgnoreCase);

        foreach (AdoBuildInfo build in filteredBuilds)
        {
            if (entry.PreloadedBuildManifests is not null && !entry.PreloadedBuildManifests.ContainsKey(build.Id))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(version) && pkg.VersionSource != VersionSourceMode.PackageMetadata)
            {
                string candidateVersion = ResolveVersionString(pkg, build, localYaml, []);
                if (!string.Equals(candidateVersion, version, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            IReadOnlyList<ParsedWinGetYamlManifest> buildManifests = localYaml is not null
                ? [localYaml]
                : await TryLoadArtifactManifestsAsync(
                    org,
                    pkg,
                    build,
                    entry.PreloadedBuildManifests,
                    cancellationToken).ConfigureAwait(false);

            if (buildManifests.Count == 0)
            {
                await TryAddManifestVersionAsync(org, pkg, build, effectiveYaml: null, entry.PreferredInstallerArtifactName, version, baseUrl, versions, seenVersions, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                foreach (ParsedWinGetYamlManifest effectiveYaml in buildManifests)
                {
                    await TryAddManifestVersionAsync(org, pkg, build, effectiveYaml, entry.PreferredInstallerArtifactName, version, baseUrl, versions, seenVersions, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (versions.Count == 0)
        {
            logger.LogWarning(
                "No matching versions or installers resolved for configured package {PackageIdentifier} (VersionFilter={Version}).",
                pkg.PackageIdentifier, version ?? "<all>");
            return null;
        }

        return new ManifestSingleResponseDto
        {
            Data = new PackageManifestDto
            {
                PackageIdentifier = pkg.PackageIdentifier,
                Versions = versions,
            },
            UnsupportedQueryParameters = UnsupportedQueryParams,
        };
    }

    private async Task TryAddManifestVersionAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ParsedWinGetYamlManifest? effectiveYaml,
        string? preferredInstallerArtifactName,
        string? versionFilter,
        string baseUrl,
        List<PackageVersionDto> versions,
        HashSet<string> seenVersions,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(versionFilter)
            && pkg.VersionSource == VersionSourceMode.PackageMetadata
            && !string.IsNullOrWhiteSpace(effectiveYaml?.PackageVersion)
            && !string.Equals(effectiveYaml.PackageVersion, versionFilter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        List<ResolvedInstallerEntry> resolvedInstallers = await ResolveAndInspectInstallersAsync(
            org,
            pkg,
            build,
            effectiveYaml,
            preferredInstallerArtifactName,
            cancellationToken).ConfigureAwait(false);

        if (resolvedInstallers.Count == 0)
        {
            return;
        }

        string resolvedVersion = ResolveVersionString(pkg, build, effectiveYaml, resolvedInstallers.Select(r => r.Inspected));
        if (!string.IsNullOrWhiteSpace(versionFilter) && !string.Equals(resolvedVersion, versionFilter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!seenVersions.Add(resolvedVersion))
        {
            return;
        }

        List<InstallerDto> installerDtos = resolvedInstallers
            .Select(resolved => BuildInstallerDto(pkg, build, resolved, baseUrl, optionsMonitor.CurrentValue.CallerHeaderSecret))
            .ToList();

        string? firstName = resolvedInstallers.Select(r => r.Inspected.PackageName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        string? firstPublisher = resolvedInstallers.Select(r => r.Inspected.Publisher).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

        versions.Add(new PackageVersionDto
        {
            PackageVersion = resolvedVersion,
            // Channel is intentionally omitted: winget ManifestValidation rejects non-empty Channel (0x8a150039).
            Channel = null,
            DefaultLocale = new DefaultLocaleDto
            {
                PackageLocale = pkg.PackageLocale ?? effectiveYaml?.PackageLocale ?? "en-US",
                Publisher = pkg.Publisher ?? effectiveYaml?.Publisher ?? firstPublisher ?? "Unknown",
                PublisherUrl = pkg.PublisherUrl ?? effectiveYaml?.PublisherUrl,
                PackageName = pkg.PackageName ?? effectiveYaml?.PackageName ?? firstName ?? pkg.PackageIdentifier,
                PackageUrl = pkg.PackageUrl ?? effectiveYaml?.PackageUrl,
                License = pkg.License ?? effectiveYaml?.License ?? "Proprietary",
                LicenseUrl = pkg.LicenseUrl ?? effectiveYaml?.LicenseUrl,
                ShortDescription = pkg.ShortDescription ?? effectiveYaml?.ShortDescription ?? $"Build artifact package for {pkg.PackageIdentifier}",
                Description = pkg.Description ?? effectiveYaml?.Description,
                Moniker = pkg.Moniker ?? effectiveYaml?.Moniker,
                Tags = pkg.Tags ?? effectiveYaml?.Tags,
            },
            Locales = effectiveYaml?.Locales is { Count: > 0 } ? effectiveYaml.Locales : null,
            Installers = installerDtos,
        });
    }

    public async Task<ArtifactDownloadPlan?> PrepareArtifactDownloadAsync(
        string packageIdentifier,
        int buildId,
        string installerKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installerKey))
        {
            return null;
        }

        RedirectorOptions opts = optionsMonitor.CurrentValue;
        CatalogPackageEntry? entry = await FindCatalogPackageAsync(opts, packageIdentifier, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        PackageMappingConfig pkg = entry.Package;
        AdoOrgContext org = ResolveOrg(opts, pkg);
        int top = Math.Max(1, pkg.BuildsCount ?? opts.BuildsPerPackage);
        AdoBuildQuery query = CreateBuildQuery(pkg, top, out string? wildcardBranchPattern);
        string buildsKey = BuildBuildsCacheKey(org, query, wildcardBranchPattern, pkg.BuildNumberRegex, pkg.RequiredStages, pkg.AllowStageWarnings);

        IReadOnlyList<AdoBuildInfo> builds = await metadataCache.GetOrFetchBuildsAsync(
            buildsKey,
            ct => adoClient.GetSucceededBuildsAsync(org, query, ct),
            cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AdoBuildInfo> filteredBuilds = await FilterBuildsForPackageAsync(
            org,
            pkg,
            builds,
            wildcardBranchPattern,
            top,
            cancellationToken).ConfigureAwait(false);

        AdoBuildInfo? build = filteredBuilds.FirstOrDefault(b => b.Id == buildId);
        if (build is null)
        {
            return null;
        }

        ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
        IReadOnlyList<ParsedWinGetYamlManifest> buildManifests = localYaml is not null
            ? [localYaml]
            : await TryLoadArtifactManifestsAsync(org, pkg, build, entry.PreloadedBuildManifests, cancellationToken).ConfigureAwait(false);

        List<ResolvedInstallerTarget> targets = [];
        if (buildManifests.Count == 0)
        {
            targets.AddRange(await ResolveInstallerTargetsAsync(
                org,
                pkg,
                build,
                effectiveYaml: null,
                entry.PreferredInstallerArtifactName,
                cancellationToken).ConfigureAwait(false));
        }
        else
        {
            foreach (ParsedWinGetYamlManifest manifest in buildManifests)
            {
                targets.AddRange(await ResolveInstallerTargetsAsync(
                    org,
                    pkg,
                    build,
                    manifest,
                    entry.PreferredInstallerArtifactName,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        ResolvedInstallerTarget? target = targets.FirstOrDefault(t =>
            string.Equals(t.TargetKey, installerKey, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            logger.LogWarning(
                "Requested installer key '{InstallerKey}' not found for {PackageIdentifier} build {BuildId}.",
                installerKey, pkg.PackageIdentifier, buildId);
            return null;
        }

        if (target.IsFolderZip)
        {
            string prefix = NormalizeFolderPrefix(target.Mapping.FolderPath!);
            List<DeterministicZipInput> inputs = target.Files
                .Select(file =>
                {
                    string rel = file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? file.Path[prefix.Length..]
                        : file.Path.TrimStart('/');
                    return new DeterministicZipInput(
                        rel,
                        async ct => (await adoClient.OpenArtifactFileStreamAsync(org, pkg.Project, build.Id, target.Artifact, file, ct).ConfigureAwait(false)).Stream);
                })
                .ToList();

            string cacheKey = BuildInspectionCacheKey(org, pkg, build.Id, target.Mapping);
            long? length = metadataCache.TryGetInspectedMetadata(cacheKey, out InspectedArtifactMetadata? cached) ? cached?.SizeBytes : null;
            string zipName = $"{pkg.PackageIdentifier}-{build.BuildNumber}.zip";

            return new ArtifactDownloadPlan(
                zipName,
                length,
                (dest, ct) => DeterministicZipBuilder.WriteDeterministicZipAsync(dest, inputs, ct));
        }

        AdoArtifactFileEntry singleFile = target.Files[0];
        string fileName = Path.GetFileName(singleFile.Path);
        return new ArtifactDownloadPlan(
            fileName,
            singleFile.Size,
            async (dest, ct) =>
            {
                await using AdoFileStreamResult result = await adoClient.OpenArtifactFileStreamAsync(org, pkg.Project, build.Id, target.Artifact, singleFile, ct).ConfigureAwait(false);
                await result.Stream.CopyToAsync(dest, ct).ConfigureAwait(false);
            });
    }

    public Task<ArtifactDownloadPlan?> PrepareFeedArtifactDownloadAsync(
        string packageIdentifier,
        string version,
        string installerKey,
        CancellationToken cancellationToken = default)
        => feedCatalog.PrepareArtifactDownloadAsync(optionsMonitor.CurrentValue, packageIdentifier, version, installerKey, cancellationToken);

    public Task<ArtifactDownloadPlan?> PrepareNuGetArtifactDownloadAsync(
        string packageIdentifier,
        string version,
        string installerKey,
        CancellationToken cancellationToken = default)
        => nugetCatalog.PrepareArtifactDownloadAsync(optionsMonitor.CurrentValue, packageIdentifier, version, installerKey, cancellationToken);

    public Task<ArtifactDownloadPlan?> PrepareGitHubArtifactDownloadAsync(
        string packageIdentifier,
        string releaseTag,
        string installerKey,
        CancellationToken cancellationToken = default)
        => githubCatalog.PrepareArtifactDownloadAsync(optionsMonitor.CurrentValue, packageIdentifier, releaseTag, installerKey, cancellationToken);

    private async Task<CatalogPackageEntry?> FindCatalogPackageAsync(
        RedirectorOptions opts,
        string packageIdentifier,
        CancellationToken cancellationToken)
    {
        // Resolve explicit Packages first so discovery pipeline failures never affect known explicit packages.
        PackageMappingConfig? explicitPkg = opts.Packages.FirstOrDefault(p =>
            string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
        if (explicitPkg is not null)
        {
            return new CatalogPackageEntry(explicitPkg, null, null);
        }

        if (opts.PipelineSources.Count == 0)
        {
            return null;
        }

        IReadOnlyList<CatalogPackageEntry> all = await GetEffectiveCatalogPackagesAsync(opts, cancellationToken)
            .ConfigureAwait(false);

        return all.FirstOrDefault(e =>
            string.Equals(e.Package.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyList<CatalogPackageEntry>> GetEffectiveCatalogPackagesAsync(
        RedirectorOptions opts,
        CancellationToken cancellationToken)
    {
        List<CatalogPackageEntry> entries = opts.Packages
            .Select(p => new CatalogPackageEntry(p, null, null))
            .ToList();

        if (opts.PipelineSources.Count == 0)
        {
            return entries;
        }

        HashSet<string> claimedIds = opts.Packages
            .Select(p => p.PackageIdentifier)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> failedOwnerPatterns = [];

        foreach (PipelineSourceConfig source in opts.PipelineSources)
        {
            try
            {
                AdoOrgContext org = new(source.Organization ?? opts.DefaultOrganization, source.TenantId ?? opts.DefaultTenantId);
                int top = Math.Max(1, source.BuildsCount ?? opts.BuildsPerPackage);
                AdoBuildQuery query = CreateBuildQuery(source, top, out string? wildcardBranchPattern);
                string buildsKey = BuildBuildsCacheKey(org, query, wildcardBranchPattern, source.BuildNumberRegex, source.RequiredStages, source.AllowStageWarnings);

                IReadOnlyList<AdoBuildInfo> builds = await metadataCache.GetOrFetchBuildsAsync(
                    buildsKey,
                    ct => adoClient.GetSucceededBuildsAsync(org, query, ct),
                    cancellationToken).ConfigureAwait(false);
                IReadOnlyList<AdoBuildInfo> filteredBuilds = await FilterBuildsForPipelineSourceAsync(
                    org,
                    source,
                    builds,
                    wildcardBranchPattern,
                    top,
                    cancellationToken).ConfigureAwait(false);

                Dictionary<string, Dictionary<int, List<ParsedWinGetYamlManifest>>> discoveredByPkg = new(StringComparer.OrdinalIgnoreCase);
                bool anyBuildDiscoveryFailed = false;

                foreach (AdoBuildInfo build in filteredBuilds)
                {
                    IReadOnlyList<ParsedWinGetYamlManifest> manifests;
                    try
                    {
                        manifests = await DiscoverManifestsInBuildAsync(org, source, build.Id, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        anyBuildDiscoveryFailed = true;
                        logger.LogWarning(
                            ex,
                            "Failed discovering manifests in build {BuildId} for pipeline {Project}/{DefinitionId}.",
                            build.Id, source.Project, source.DefinitionId);
                        continue;
                    }

                    foreach (ParsedWinGetYamlManifest manifest in manifests)
                    {
                        if (string.IsNullOrWhiteSpace(manifest.PackageIdentifier))
                        {
                            continue;
                        }

                        if (source.AllowedPackageIdentifiers is { Count: > 0 } allowList
                            && !allowList.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, manifest.PackageIdentifier)))
                        {
                            logger.LogWarning(
                                "Discovered package '{PackageIdentifier}' in {Project}/{DefinitionId} is not permitted by AllowedPackageIdentifiers; skipping.",
                                manifest.PackageIdentifier, source.Project, source.DefinitionId);
                            continue;
                        }

                        if (failedOwnerPatterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, manifest.PackageIdentifier)))
                        {
                            logger.LogWarning(
                                "Discovered package '{PackageIdentifier}' in {Project}/{DefinitionId} is reserved by a higher-priority pipeline that failed; failing closed.",
                                manifest.PackageIdentifier, source.Project, source.DefinitionId);
                            continue;
                        }

                        if (claimedIds.Contains(manifest.PackageIdentifier))
                        {
                            logger.LogWarning(
                                "Discovered package '{PackageIdentifier}' in {Project}/{DefinitionId} is already claimed by another source; skipping.",
                                manifest.PackageIdentifier, source.Project, source.DefinitionId);
                            continue;
                        }

                        if (!discoveredByPkg.TryGetValue(manifest.PackageIdentifier, out Dictionary<int, List<ParsedWinGetYamlManifest>>? byBuild))
                        {
                            byBuild = [];
                            discoveredByPkg[manifest.PackageIdentifier] = byBuild;
                        }

                        if (!byBuild.TryGetValue(build.Id, out List<ParsedWinGetYamlManifest>? buildList))
                        {
                            buildList = [];
                            byBuild[build.Id] = buildList;
                        }

                        buildList.Add(manifest);
                    }
                }

                foreach ((string pkgId, Dictionary<int, List<ParsedWinGetYamlManifest>> byBuild) in discoveredByPkg)
                {
                    ParsedWinGetYamlManifest? latest = filteredBuilds
                        .SelectMany(b => byBuild.GetValueOrDefault(b.Id) ?? [])
                        .FirstOrDefault();

                    var synthetic = new PackageMappingConfig
                    {
                        PackageIdentifier = pkgId,
                        PackageLocale = latest?.PackageLocale,
                        Organization = source.Organization,
                        TenantId = source.TenantId,
                        Project = source.Project,
                        DefinitionId = source.DefinitionId,
                        Branch = source.Branch,
                        BuildTags = source.BuildTags,
                        BuildReasons = source.BuildReasons,
                        BuildResults = source.BuildResults,
                        BuildNumberPattern = source.BuildNumberPattern,
                        BuildNumberRegex = source.BuildNumberRegex,
                        RequiredStages = source.RequiredStages,
                        AllowStageWarnings = source.AllowStageWarnings,
                        Channel = source.Channel,
                        BuildsCount = source.BuildsCount,
                        VersionSource = source.VersionSource,
                        VersionRegex = source.VersionRegex,
                        ManifestArtifactName = source.ManifestArtifactName,
                        TrustManifestHashes = source.TrustManifestHashes,
                    };

                    entries.Add(new CatalogPackageEntry(synthetic, byBuild, source.InstallerArtifactName));
                    claimedIds.Add(pkgId);
                }

                if (anyBuildDiscoveryFailed && source.AllowedPackageIdentifiers is { Count: > 0 })
                {
                    failedOwnerPatterns.AddRange(source.AllowedPackageIdentifiers);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (source.AllowedPackageIdentifiers is { Count: > 0 })
                {
                    failedOwnerPatterns.AddRange(source.AllowedPackageIdentifiers);
                }

                logger.LogWarning(
                    ex,
                    "Pipeline discovery failed for {Project}/{DefinitionId}; continuing with remaining sources.",
                    source.Project, source.DefinitionId);
            }
        }

        return entries;
    }

    private async Task<IReadOnlyList<ParsedWinGetYamlManifest>> DiscoverManifestsInBuildAsync(
        AdoOrgContext org,
        PipelineSourceConfig source,
        int buildId,
        CancellationToken cancellationToken)
    {
        string key = string.Join('|',
            "pipeline-discover",
            org.OrganizationUrl,
            source.Project,
            source.DefinitionId.ToString(),
            source.Branch ?? string.Empty,
            source.BuildNumberPattern ?? string.Empty,
            source.BuildNumberRegex ?? string.Empty,
            BuildCacheListSegment(source.BuildTags),
            BuildCacheListSegment(source.BuildReasons?.Select(ToAdoBuildReasonName)),
            BuildCacheListSegment(source.BuildResults?.Select(ToAdoBuildResultName)),
            BuildCacheListSegment(source.RequiredStages),
            source.AllowStageWarnings.ToString(),
            buildId.ToString(),
            source.ManifestArtifactName,
            source.ManifestRootPath);
        return await metadataCache.GetOrCreateArtifactMetadataAsync(key, async ct =>
        {
            AdoArtifactDescriptor? artifact = await adoClient
                .GetArtifactAsync(org, source.Project, buildId, source.ManifestArtifactName, ct)
                .ConfigureAwait(false);

            if (artifact is null)
            {
                logger.LogWarning(
                    "Manifest artifact '{ArtifactName}' not found in build {BuildId} ({Project}/{DefinitionId}).",
                    source.ManifestArtifactName, buildId, source.Project, source.DefinitionId);
                return [];
            }

            IReadOnlyList<AdoArtifactFileEntry> files = await ListArtifactFilesCachedAsync(org, source.Project, buildId, artifact, ct)
                .ConfigureAwait(false);

            string rootPrefix = source.ManifestRootPath.Replace('\\', '/').Trim('/');
            List<AdoArtifactFileEntry> manifestFiles = files
                .Where(f => WinGetYamlManifestLoader.IsSupportedManifestFile(f.Path))
                .Where(f => string.IsNullOrEmpty(rootPrefix)
                    || f.Path.TrimStart('/').StartsWith(rootPrefix + "/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(f.Path.TrimStart('/'), rootPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (manifestFiles.Count == 0)
            {
                return [];
            }

            List<(string FileName, string Content)> loaded = await ReadArtifactTextFilesAsync(
                org,
                source.Project,
                buildId,
                artifact,
                manifestFiles,
                ct).ConfigureAwait(false);

            return WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage(loaded, logger).ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string Version, List<InspectedArtifactMetadata> Inspected)> ResolveBuildVersionAndCachedMetadataAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ParsedWinGetYamlManifest? effectiveYaml,
        string? preferredInstallerArtifactName,
        bool forceInspectForVersion,
        CancellationToken cancellationToken)
    {
        List<InspectedArtifactMetadata> inspected = [];
        if (forceInspectForVersion)
        {
            List<ResolvedInstallerEntry> resolved = await ResolveAndInspectInstallersAsync(
                org,
                pkg,
                build,
                effectiveYaml,
                preferredInstallerArtifactName,
                cancellationToken).ConfigureAwait(false);
            inspected.AddRange(resolved.Select(r => r.Inspected));
        }
        else
        {
            foreach (InstallerMappingConfig mapping in pkg.Installers)
            {
                string key = BuildInspectionCacheKey(org, pkg, build.Id, mapping);
                if (metadataCache.TryGetInspectedMetadata(key, out InspectedArtifactMetadata? cached) && cached is not null)
                {
                    inspected.Add(cached);
                }
            }
        }

        string version = ResolveVersionString(pkg, build, effectiveYaml, inspected);
        return (version, inspected);
    }

    private async Task<List<ResolvedInstallerEntry>> ResolveAndInspectInstallersAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ParsedWinGetYamlManifest? yaml,
        string? preferredInstallerArtifactName,
        CancellationToken cancellationToken)
    {
        List<ResolvedInstallerTarget> targets = await ResolveInstallerTargetsAsync(
            org,
            pkg,
            build,
            yaml,
            preferredInstallerArtifactName,
            cancellationToken).ConfigureAwait(false);

        List<ResolvedInstallerEntry> results = [];

        foreach (ResolvedInstallerTarget target in targets)
        {
            YamlInstallerTemplate? yamlInstaller = target.YamlOverride
                ?? MatchYamlInstallerUnambiguously(yaml, target.Mapping, target.Files[0]);
            InspectedArtifactMetadata inspected;

            bool canTrustYamlHash = pkg.TrustManifestHashes
                && !target.IsFolderZip
                && target.AllowHashTrust
                && yamlInstaller is not null
                && IsValidSha256(yamlInstaller.InstallerSha256);

            if (canTrustYamlHash)
            {
                inspected = BuildMetadataFromYaml(yamlInstaller!, target.Files[0].Size, yaml?.PackageVersion);
            }
            else
            {
                string cacheKey = BuildInspectionCacheKey(org, pkg, build.Id, target.Mapping);
                try
                {
                    inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                        cacheKey,
                        ct => InspectTargetAsync(org, pkg, build, target, ct),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (FileNotFoundException ex)
                {
                    logger.LogWarning(
                        ex,
                        "Skipping installer '{FilePath}' for {PackageIdentifier} build {BuildId} due to missing nested installer file.",
                        target.Files[0].Path, pkg.PackageIdentifier, build.Id);
                    continue;
                }

                yamlInstaller ??= MatchYamlInstaller(yaml, target.Mapping, inspected);
            }

            results.Add(new ResolvedInstallerEntry(target.Mapping, target.Files[0], target.TargetKey, inspected, yamlInstaller));
        }

        return results;
    }

    private async Task<InspectedArtifactMetadata> InspectTargetAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ResolvedInstallerTarget target,
        CancellationToken cancellationToken)
    {
        if (target.IsFolderZip)
        {
            string prefix = NormalizeFolderPrefix(target.Mapping.FolderPath!);
            List<DeterministicZipInput> inputs = target.Files
                .Select(file =>
                {
                    string rel = file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? file.Path[prefix.Length..]
                        : file.Path.TrimStart('/');
                    return new DeterministicZipInput(
                        rel,
                        async ct => (await adoClient.OpenArtifactFileStreamAsync(org, pkg.Project, build.Id, target.Artifact, file, ct).ConfigureAwait(false)).Stream);
                })
                .ToList();

            string tempZipPath = Path.Combine(Path.GetTempPath(), $"winget-folderzip-{Guid.NewGuid():N}.zip");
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
                    target.Mapping,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try { File.Delete(tempZipPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        AdoArtifactFileEntry entry = target.Files[0];
        await using AdoFileStreamResult streamResult = await adoClient
            .OpenArtifactFileStreamAsync(org, pkg.Project, build.Id, target.Artifact, entry, cancellationToken)
            .ConfigureAwait(false);

        return await inspector.InspectStreamAsync(
            streamResult.Stream,
            Path.GetFileName(entry.Path),
            target.Mapping,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<ResolvedInstallerTarget>> ResolveInstallerTargetsAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ParsedWinGetYamlManifest? effectiveYaml,
        string? preferredInstallerArtifactName,
        CancellationToken cancellationToken)
    {
        if (pkg.Installers.Count > 0)
        {
            return await ResolveExplicitInstallersAsync(org, pkg, build, cancellationToken).ConfigureAwait(false);
        }

        if (effectiveYaml?.Installers is not { Count: > 0 })
        {
            return [];
        }

        return await ResolveYamlDrivenInstallersAsync(
            org,
            pkg,
            build,
            effectiveYaml.Installers,
            preferredInstallerArtifactName,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<ResolvedInstallerTarget>> ResolveExplicitInstallersAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        CancellationToken cancellationToken)
    {
        List<ResolvedInstallerTarget> targets = [];
        foreach (InstallerMappingConfig mapping in pkg.Installers)
        {
            AdoArtifactDescriptor? artifact = await GetArtifactCachedAsync(org, pkg.Project, build.Id, mapping.ArtifactName, cancellationToken)
                .ConfigureAwait(false);
            if (artifact is null)
            {
                continue;
            }

            IReadOnlyList<AdoArtifactFileEntry> files = await ListArtifactFilesCachedAsync(org, pkg.Project, build.Id, artifact, cancellationToken)
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(mapping.FolderPath))
            {
                string prefix = NormalizeFolderPrefix(mapping.FolderPath);
                List<AdoArtifactFileEntry> folderFiles = files
                    .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && FileSystemName.MatchesSimpleExpression(mapping.FolderFilePattern, Path.GetFileName(f.Path)))
                    .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (folderFiles.Count > 0)
                {
                    string targetKey = BuildStableTargetKey(artifact.Name, $"folder:{mapping.FolderPath}:{mapping.FolderFilePattern}");
                    targets.Add(new ResolvedInstallerTarget(mapping, artifact, folderFiles, IsFolderZip: true, AllowHashTrust: false, targetKey, YamlOverride: null));
                }
                else
                {
                    logger.LogWarning(
                        "FolderPath '{FolderPath}' matched no files in artifact '{ArtifactName}' for {PackageIdentifier} build {BuildId}.",
                        mapping.FolderPath, mapping.ArtifactName, pkg.PackageIdentifier, build.Id);
                }
                continue;
            }

            AdoArtifactFileEntry? matchedFile = MatchSingleFile(files, mapping.FilePath, mapping.FilePattern);
            if (matchedFile is not null)
            {
                string targetKey = BuildStableTargetKey(artifact.Name, matchedFile.Path);
                targets.Add(new ResolvedInstallerTarget(mapping, artifact, [matchedFile], IsFolderZip: false, AllowHashTrust: true, targetKey, YamlOverride: null));
            }
            else
            {
                logger.LogWarning(
                    "Selector '{Selector}' matched no file in artifact '{ArtifactName}' for {PackageIdentifier} build {BuildId}.",
                    mapping.FilePath ?? mapping.FilePattern, mapping.ArtifactName, pkg.PackageIdentifier, build.Id);
            }
        }

        return targets;
    }

    private async Task<List<ResolvedInstallerTarget>> ResolveYamlDrivenInstallersAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        IReadOnlyList<YamlInstallerTemplate> yamlInstallers,
        string? preferredInstallerArtifactName,
        CancellationToken cancellationToken)
    {
        List<AdoArtifactDescriptor> candidateArtifacts = [];
        if (!string.IsNullOrWhiteSpace(preferredInstallerArtifactName))
        {
            AdoArtifactDescriptor? preferred = await GetArtifactCachedAsync(org, pkg.Project, build.Id, preferredInstallerArtifactName, cancellationToken)
                .ConfigureAwait(false);
            if (preferred is not null)
            {
                candidateArtifacts.Add(preferred);
            }
        }

        if (candidateArtifacts.Count == 0)
        {
            IReadOnlyList<AdoArtifactDescriptor> allArtifacts = await ListAllArtifactsCachedAsync(org, pkg.Project, build.Id, cancellationToken)
                .ConfigureAwait(false);
            candidateArtifacts.AddRange(allArtifacts);
        }

        List<(AdoArtifactDescriptor Artifact, IReadOnlyList<AdoArtifactFileEntry> Files)> artifactInventories = [];
        foreach (AdoArtifactDescriptor artifact in candidateArtifacts)
        {
            IReadOnlyList<AdoArtifactFileEntry> files = await ListArtifactFilesCachedAsync(org, pkg.Project, build.Id, artifact, cancellationToken)
                .ConfigureAwait(false);
            artifactInventories.Add((artifact, files));
        }

        List<ResolvedInstallerTarget> targets = [];
        foreach (YamlInstallerTemplate yamlInstaller in yamlInstallers)
        {
            (AdoArtifactDescriptor Artifact, AdoArtifactFileEntry File)? match = MatchYamlInstallerToArtifactFile(
                yamlInstaller,
                artifactInventories,
                pkg.PackageIdentifier,
                build.Id,
                logger);
            if (match is null)
            {
                continue;
            }

            var syntheticMapping = new InstallerMappingConfig
            {
                ArtifactName = match.Value.Artifact.Name,
                FilePath = match.Value.File.Path,
                InstallerType = yamlInstaller.InstallerType,
                NestedInstallerType = yamlInstaller.NestedInstallerType,
                Architecture = yamlInstaller.Architecture,
                Scope = yamlInstaller.Scope,
                InstallerLocale = yamlInstaller.InstallerLocale,
            };

            string targetKey = BuildStableTargetKey(match.Value.Artifact.Name, match.Value.File.Path);
            targets.Add(new ResolvedInstallerTarget(syntheticMapping, match.Value.Artifact, [match.Value.File], IsFolderZip: false, AllowHashTrust: true, targetKey, YamlOverride: yamlInstaller));
        }

        return targets;
    }

    private static (AdoArtifactDescriptor Artifact, AdoArtifactFileEntry File)? MatchYamlInstallerToArtifactFile(
        YamlInstallerTemplate yamlInstaller,
        List<(AdoArtifactDescriptor Artifact, IReadOnlyList<AdoArtifactFileEntry> Files)> inventories,
        string packageIdentifier,
        int buildId,
        ILogger logger)
    {
        if (!string.IsNullOrWhiteSpace(yamlInstaller.InstallerUrl))
        {
            string urlOrPath = yamlInstaller.InstallerUrl.Trim();
            string relativeCandidate = Uri.TryCreate(urlOrPath, UriKind.Absolute, out Uri? absUri)
                ? absUri.AbsolutePath
                : urlOrPath;

            string normalizedRel = relativeCandidate.Replace('\\', '/');
            if (!normalizedRel.StartsWith('/'))
            {
                normalizedRel = "/" + normalizedRel;
            }

            string targetFileName = Path.GetFileName(normalizedRel);

            List<(AdoArtifactDescriptor Artifact, AdoArtifactFileEntry File)> exactMatches = [];
            foreach ((AdoArtifactDescriptor artifact, IReadOnlyList<AdoArtifactFileEntry> files) in inventories)
            {
                foreach (AdoArtifactFileEntry file in files)
                {
                    if (string.Equals(file.Path, normalizedRel, StringComparison.OrdinalIgnoreCase))
                    {
                        exactMatches.Add((artifact, file));
                    }
                }
            }

            if (exactMatches.Count == 1)
            {
                return exactMatches[0];
            }

            if (exactMatches.Count > 1)
            {
                logger.LogWarning(
                    "Ambiguous exact path match for {PackageIdentifier} build {BuildId} URL '{InstallerUrl}': {Candidates}",
                    packageIdentifier, buildId, yamlInstaller.InstallerUrl,
                    string.Join(", ", exactMatches.Select(m => $"{m.Artifact.Name}:{m.File.Path}")));
                return null;
            }

            if (!string.IsNullOrWhiteSpace(targetFileName))
            {
                List<(AdoArtifactDescriptor Artifact, AdoArtifactFileEntry File)> nameMatches = [];
                foreach ((AdoArtifactDescriptor artifact, IReadOnlyList<AdoArtifactFileEntry> files) in inventories)
                {
                    foreach (AdoArtifactFileEntry file in files)
                    {
                        if (string.Equals(Path.GetFileName(file.Path), targetFileName, StringComparison.OrdinalIgnoreCase))
                        {
                            nameMatches.Add((artifact, file));
                        }
                    }
                }

                if (nameMatches.Count == 1)
                {
                    return nameMatches[0];
                }

                if (nameMatches.Count > 1)
                {
                    logger.LogWarning(
                        "Ambiguous basename match for {PackageIdentifier} build {BuildId} URL '{InstallerUrl}': {Candidates}",
                        packageIdentifier, buildId, yamlInstaller.InstallerUrl,
                        string.Join(", ", nameMatches.Select(m => $"{m.Artifact.Name}:{m.File.Path}")));
                    return null;
                }
            }

            logger.LogWarning(
                "Skipping manifest installer for {PackageIdentifier} build {BuildId}: URL '{InstallerUrl}' did not match any ADO build artifact file.",
                packageIdentifier, buildId, yamlInstaller.InstallerUrl);
            return null;
        }

        string[] candidateExtensions = (yamlInstaller.InstallerType?.ToLowerInvariant()) switch
        {
            "msix" => [".msix", ".msixbundle"],
            "appx" => [".appx", ".appxbundle"],
            "msi" or "wix" => [".msi"],
            "zip" => [".zip"],
            "font" => [".ttf", ".otf", ".ttc", ".otc"],
            "exe" or "inno" or "nullsoft" or "burn" or "portable" => [".exe"],
            _ => [".msixbundle", ".msix", ".appxbundle", ".appx", ".msi", ".exe", ".zip", ".ttf", ".otf", ".ttc", ".otc"],
        };

        string? arch = yamlInstaller.Architecture;
        List<(AdoArtifactDescriptor Artifact, AdoArtifactFileEntry File)> heuristicMatches = [];
        foreach ((AdoArtifactDescriptor artifact, IReadOnlyList<AdoArtifactFileEntry> files) in inventories)
        {
            foreach (AdoArtifactFileEntry file in files)
            {
                if (candidateExtensions.Any(ext => file.Path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                {
                    heuristicMatches.Add((artifact, file));
                }
            }
        }

        if (heuristicMatches.Count == 0)
        {
            logger.LogWarning(
                "Skipping manifest installer for {PackageIdentifier} build {BuildId}: no artifact files matched expected extensions.",
                packageIdentifier, buildId);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(arch))
        {
            List<(AdoArtifactDescriptor Artifact, AdoArtifactFileEntry File)> archMatches = heuristicMatches
                .Where(m => Path.GetFileName(m.File.Path).Contains(arch, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (archMatches.Count == 1)
            {
                return archMatches[0];
            }

            if (archMatches.Count > 1)
            {
                logger.LogWarning(
                    "Ambiguous architecture heuristic match ({Architecture}) for {PackageIdentifier} build {BuildId}: {Candidates}",
                    arch, packageIdentifier, buildId,
                    string.Join(", ", archMatches.Select(m => $"{m.Artifact.Name}:{m.File.Path}")));
                return null;
            }
        }

        if (heuristicMatches.Count == 1)
        {
            return heuristicMatches[0];
        }

        logger.LogWarning(
            "Ambiguous heuristic installer match for {PackageIdentifier} build {BuildId} (specify InstallerUrl or explicit Installers): {Candidates}",
            packageIdentifier, buildId,
            string.Join(", ", heuristicMatches.Select(m => $"{m.Artifact.Name}:{m.File.Path}")));
        return null;
    }

    private async Task<IReadOnlyList<ParsedWinGetYamlManifest>> TryLoadArtifactManifestsAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        IReadOnlyDictionary<int, List<ParsedWinGetYamlManifest>>? preloadedBuildManifests,
        CancellationToken cancellationToken)
    {
        if (preloadedBuildManifests is not null)
        {
            return preloadedBuildManifests.GetValueOrDefault(build.Id) ?? [];
        }

        if (string.IsNullOrWhiteSpace(pkg.ArtifactYamlPath))
        {
            return [];
        }

        List<string> candidateArtifactNames = !string.IsNullOrWhiteSpace(pkg.ManifestArtifactName)
            ? [pkg.ManifestArtifactName]
            : pkg.Installers.Count > 0
                ? pkg.Installers.Select(i => i.ArtifactName).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : [];

        string scopeKey = candidateArtifactNames.Count > 0
            ? string.Join(",", candidateArtifactNames.OrderBy(a => a, StringComparer.OrdinalIgnoreCase))
            : "*";
        string key = $"artifact-manifest|{org.OrganizationUrl}|{pkg.Project}|{build.Id}|{scopeKey}|{pkg.ArtifactYamlPath}";

        IReadOnlyList<ParsedWinGetYamlManifest> allParsed = await metadataCache.GetOrCreateArtifactMetadataAsync(key, async ct =>
        {
            List<AdoArtifactDescriptor> artifactsToSearch = [];
            if (candidateArtifactNames.Count > 0)
            {
                foreach (string artifactName in candidateArtifactNames)
                {
                    AdoArtifactDescriptor? artifact = await GetArtifactCachedAsync(org, pkg.Project, build.Id, artifactName, ct)
                        .ConfigureAwait(false);
                    if (artifact is not null)
                    {
                        artifactsToSearch.Add(artifact);
                    }
                }
            }
            else
            {
                IReadOnlyList<AdoArtifactDescriptor> all = await ListAllArtifactsCachedAsync(org, pkg.Project, build.Id, ct)
                    .ConfigureAwait(false);
                artifactsToSearch.AddRange(all);
            }

            string pattern = pkg.ArtifactYamlPath.Replace('\\', '/').TrimStart('/');
            if (pattern.StartsWith("**/", StringComparison.Ordinal))
            {
                pattern = pattern[3..];
            }
            string folderPrefix = pattern.TrimEnd('/') + "/";

            foreach (AdoArtifactDescriptor artifact in artifactsToSearch)
            {
                IReadOnlyList<AdoArtifactFileEntry> files = await ListArtifactFilesCachedAsync(org, pkg.Project, build.Id, artifact, ct)
                    .ConfigureAwait(false);

                List<AdoArtifactFileEntry> matchedFiles = files
                    .Where(f => WinGetYamlManifestLoader.IsSupportedManifestFile(f.Path))
                    .Where(f =>
                    {
                        string rel = f.Path.TrimStart('/');
                        return string.Equals(rel, pattern, StringComparison.OrdinalIgnoreCase)
                            || rel.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)
                            || FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(f.Path))
                            || FileSystemName.MatchesSimpleExpression(pattern, rel);
                    })
                    .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (matchedFiles.Count == 0)
                {
                    continue;
                }

                List<(string FileName, string Content)> loaded = await ReadArtifactTextFilesAsync(
                    org,
                    pkg.Project,
                    build.Id,
                    artifact,
                    matchedFiles,
                    ct).ConfigureAwait(false);

                IReadOnlyList<ParsedWinGetYamlManifest> grouped = WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage(loaded, logger);
                if (grouped.Count > 0)
                {
                    return grouped.ToArray();
                }

                ParsedWinGetYamlManifest single = WinGetYamlManifestLoader.ParseManifestFiles(loaded, logger);
                return [single];
            }

            logger.LogWarning(
                "ArtifactYamlPath '{ArtifactYamlPath}' matched no manifest files for {PackageIdentifier} in build {BuildId}.",
                pkg.ArtifactYamlPath, pkg.PackageIdentifier, build.Id);
            return Array.Empty<ParsedWinGetYamlManifest>();
        }, cancellationToken).ConfigureAwait(false);

        return allParsed
            .Where(m => string.IsNullOrWhiteSpace(m.PackageIdentifier)
                || string.Equals(m.PackageIdentifier, pkg.PackageIdentifier, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private async Task<List<(string FileName, string Content)>> ReadArtifactTextFilesAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        AdoArtifactDescriptor artifact,
        IReadOnlyList<AdoArtifactFileEntry> files,
        CancellationToken cancellationToken)
    {
        List<(string FileName, string Content)> loaded = new(files.Count);
        foreach (AdoArtifactFileEntry file in files)
        {
            await using AdoFileStreamResult stream = await adoClient
                .OpenArtifactFileStreamAsync(org, project, buildId, artifact, file, cancellationToken)
                .ConfigureAwait(false);
            using var reader = new StreamReader(stream.Stream);
            string text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            loaded.Add((file.Path, text));
        }
        return loaded;
    }

    private async Task<AdoArtifactDescriptor?> GetArtifactCachedAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        string artifactName,
        CancellationToken cancellationToken)
    {
        string artifactKey = $"artifact|{org.OrganizationUrl}|{project}|{buildId}|{artifactName}";
        AdoArtifactDescriptor result = await metadataCache.GetOrCreateArtifactMetadataAsync(
            artifactKey,
            async ct => await adoClient.GetArtifactAsync(org, project, buildId, artifactName, ct).ConfigureAwait(false)
                ?? new AdoArtifactDescriptor(string.Empty, null, null, null),
            cancellationToken).ConfigureAwait(false);

        return string.IsNullOrEmpty(result.Name) ? null : result;
    }

    private async Task<IReadOnlyList<AdoArtifactDescriptor>> ListAllArtifactsCachedAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        CancellationToken cancellationToken)
    {
        string key = $"artifacts-all|{org.OrganizationUrl}|{project}|{buildId}";
        return await metadataCache.GetOrCreateArtifactMetadataAsync(
            key,
            async ct => (await adoClient.ListArtifactsAsync(org, project, buildId, ct).ConfigureAwait(false)).ToArray(),
            cancellationToken).ConfigureAwait(false);
    }

    private Task<IReadOnlyList<AdoArtifactFileEntry>> ListArtifactFilesCachedAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        AdoArtifactDescriptor artifact,
        CancellationToken cancellationToken)
    {
        string filesKey = $"files|{org.OrganizationUrl}|{project}|{buildId}|{artifact.Name}";
        return metadataCache.GetOrListArtifactFilesAsync(
            filesKey,
            ct => adoClient.ListArtifactFilesAsync(org, project, buildId, artifact, ct),
            cancellationToken);
    }

    private static AdoArtifactFileEntry? MatchSingleFile(
        IReadOnlyList<AdoArtifactFileEntry> files,
        string? filePath,
        string? filePattern)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            string targetPath = filePath.Replace('\\', '/');
            if (!targetPath.StartsWith('/'))
            {
                targetPath = "/" + targetPath;
            }

            return files.FirstOrDefault(f => string.Equals(f.Path, targetPath, StringComparison.OrdinalIgnoreCase));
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

    private static InspectedArtifactMetadata BuildMetadataFromYaml(
        YamlInstallerTemplate yaml,
        long? sizeBytes,
        string? packageVersion)
        => new()
        {
            InstallerSha256 = yaml.InstallerSha256!.ToLowerInvariant(),
            SizeBytes = sizeBytes ?? 0,
            InstallerType = yaml.InstallerType,
            Architecture = yaml.Architecture,
            PackageVersion = packageVersion,
            MinimumOSVersion = yaml.MinimumOSVersion,
            PackageFamilyName = yaml.PackageFamilyName,
            SignatureSha256 = yaml.SignatureSha256?.ToLowerInvariant(),
            ProductCode = yaml.ProductCode,
            UpgradeCode = yaml.AppsAndFeaturesEntries?.Select(e => e.UpgradeCode).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)),
            Capabilities = yaml.Capabilities,
            RestrictedCapabilities = yaml.RestrictedCapabilities,
            AppsAndFeaturesEntries = yaml.AppsAndFeaturesEntries,
            NestedInstallerType = yaml.NestedInstallerType,
            NestedInstallerFiles = yaml.NestedInstallerFiles,
        };

    private static bool IsValidSha256(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && value.Length == 64
            && value.All(Uri.IsHexDigit);

    private static ParsedWinGetYamlManifest? LoadLocalYamlIfConfigured(PackageMappingConfig pkg)
        => string.IsNullOrWhiteSpace(pkg.YamlManifestPath)
            ? null
            : WinGetYamlManifestLoader.LoadFromPath(pkg.YamlManifestPath);

    private static InstallerDto BuildInstallerDto(
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ResolvedInstallerEntry entry,
        string baseUrl,
        string? callerHeaderSecret)
    {
        InstallerMappingConfig cfg = entry.Mapping;
        InspectedArtifactMetadata inspected = entry.Inspected;
        YamlInstallerTemplate? yaml = entry.Yaml;

        string installerType = cfg.InstallerType ?? yaml?.InstallerType ?? inspected.InstallerType ?? InferInstallerType(entry.PrimaryFile.Path);
        string architecture = cfg.Architecture ?? yaml?.Architecture ?? inspected.Architecture ?? "neutral";
        string url = $"{baseUrl.TrimEnd('/')}/artifacts/{Uri.EscapeDataString(pkg.PackageIdentifier)}/{build.Id}/{entry.TargetKey}";
        if (!string.IsNullOrEmpty(callerHeaderSecret))
        {
            long expires = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds();
            string sig = ArtifactUrlSignature.Sign(callerHeaderSecret, pkg.PackageIdentifier, build.Id, entry.TargetKey, expires);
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
            ReleaseDate = build.FinishTime?.ToString("yyyy-MM-dd"),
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

    private static string ResolveVersionString(
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ParsedWinGetYamlManifest? yaml,
        IEnumerable<InspectedArtifactMetadata> inspected)
    {
        if (pkg.VersionSource == VersionSourceMode.PackageMetadata)
        {
            // Declared manifest version takes precedence over binary PE/MSIX version so SearchAsync and GetManifestAsync agree.
            string? metaVer = yaml?.PackageVersion;
            if (string.IsNullOrWhiteSpace(metaVer))
            {
                metaVer = inspected.Select(i => i.PackageVersion).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            }
            if (!string.IsNullOrWhiteSpace(metaVer))
            {
                return metaVer;
            }
        }

        if (pkg.VersionSource == VersionSourceMode.BuildNumberRegex && !string.IsNullOrWhiteSpace(pkg.VersionRegex))
        {
            Match m = Regex.Match(build.BuildNumber, pkg.VersionRegex);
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

        return build.BuildNumber;
    }

    private static YamlInstallerTemplate? MatchYamlInstallerUnambiguously(
        ParsedWinGetYamlManifest? yaml,
        InstallerMappingConfig mapping,
        AdoArtifactFileEntry resolvedFile)
    {
        if (yaml?.Installers is not { Count: > 0 })
        {
            return null;
        }

        string resolvedFileName = Path.GetFileName(resolvedFile.Path);
        List<YamlInstallerTemplate> exactPathMatches = yaml.Installers
            .Where(y => !string.IsNullOrWhiteSpace(y.InstallerUrl)
                && string.Equals(NormalizeUrlPath(y.InstallerUrl), resolvedFile.Path, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (exactPathMatches.Count == 1)
        {
            return exactPathMatches[0];
        }

        List<YamlInstallerTemplate> urlMatches = yaml.Installers
            .Where(y => !string.IsNullOrWhiteSpace(y.InstallerUrl)
                && string.Equals(ExtractFileName(y.InstallerUrl), resolvedFileName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (urlMatches.Count == 1 && yaml.Installers.Count(y => !string.IsNullOrWhiteSpace(y.InstallerUrl)) == yaml.Installers.Count)
        {
            // Accept basename-only match only when no other file ambiguity is indicated by path mismatch.
            string urlPath = NormalizeUrlPath(urlMatches[0].InstallerUrl!);
            if (!urlPath.Contains('/', StringComparison.Ordinal) || resolvedFile.Path.EndsWith(urlPath, StringComparison.OrdinalIgnoreCase))
            {
                return urlMatches[0];
            }
        }

        if (!string.IsNullOrWhiteSpace(mapping.Architecture)
            && !string.IsNullOrWhiteSpace(mapping.InstallerType)
            && yaml.Installers.Count == 1
            && string.IsNullOrWhiteSpace(yaml.Installers[0].InstallerUrl)
            && string.Equals(yaml.Installers[0].Architecture, mapping.Architecture, StringComparison.OrdinalIgnoreCase)
            && string.Equals(yaml.Installers[0].InstallerType, mapping.InstallerType, StringComparison.OrdinalIgnoreCase))
        {
            return yaml.Installers[0];
        }

        return null;
    }

    private static string NormalizeUrlPath(string urlOrPath)
    {
        string trimmed = urlOrPath.Trim();
        string raw = Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ? uri.AbsolutePath : trimmed;
        string norm = raw.Replace('\\', '/');
        return norm.StartsWith('/') ? norm : "/" + norm;
    }

    private static YamlInstallerTemplate? MatchYamlInstaller(
        ParsedWinGetYamlManifest? yaml,
        InstallerMappingConfig mapping,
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

    private static string ExtractFileName(string urlOrPath)
    {
        string trimmed = urlOrPath.Trim();
        string path = Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ? uri.AbsolutePath : trimmed;
        return Path.GetFileName(path);
    }

    private List<InspectedArtifactMetadata> CollectCachedMetadataForPackage(
        AdoOrgContext org,
        PackageMappingConfig pkg)
        => metadataCache.GetInspectedForPackage(org.OrganizationUrl, pkg.Project, pkg.DefinitionId, pkg.PackageIdentifier).ToList();

    private static bool MatchesSearchCriteria(
        PackageMappingConfig pkg,
        ParsedWinGetYamlManifest? yaml,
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
                if (!MatchesFilter(pkg, yaml, cachedInspected, filter))
                {
                    return false;
                }
            }
        }

        if (request.Query is { KeyWord: { Length: > 0 } keyword })
        {
            bool matchesQuery = MatchesAnyField(pkg, yaml, cachedInspected, keyword, request.Query.MatchType);
            if (!matchesQuery && request.Inclusions is { Count: > 0 })
            {
                matchesQuery = request.Inclusions.Any(inc => MatchesFilter(pkg, yaml, cachedInspected, inc));
            }
            return matchesQuery;
        }

        if (request.Inclusions is { Count: > 0 })
        {
            return request.Inclusions.Any(inc => MatchesFilter(pkg, yaml, cachedInspected, inc));
        }

        return true;
    }

    private static bool MatchesFilter(
        PackageMappingConfig pkg,
        ParsedWinGetYamlManifest? yaml,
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
            "packagename" => [
                pkg.PackageName,
                yaml?.PackageName,
                .. cachedInspected.Select(m => m.PackageName),
                pkg.PackageIdentifier,
            ],
            "moniker" => [pkg.Moniker ?? yaml?.Moniker],
            "tag" => (pkg.Tags ?? Enumerable.Empty<string?>()).Concat(yaml?.Tags ?? Enumerable.Empty<string?>()),
            "command" => pkg.Installers.SelectMany(i => i.Commands ?? [])
                .Concat(yaml?.Installers.SelectMany(i => i.Commands ?? []) ?? [])
                .Concat(pkg.Installers.SelectMany(i => i.NestedInstallerFiles ?? []).Select(f => f.PortableCommandAlias))
                .Concat(cachedInspected.SelectMany(m => m.NestedInstallerFiles ?? []).Select(f => f.PortableCommandAlias)),
            "packagefamilyname" => pkg.Installers.Select(i => i.PackageFamilyName)
                .Concat(yaml?.Installers.Select(i => i.PackageFamilyName) ?? [])
                .Concat(cachedInspected.Select(m => m.PackageFamilyName)),
            "productcode" => pkg.Installers.Select(i => i.ProductCode)
                .Concat(yaml?.Installers.Select(i => i.ProductCode) ?? [])
                .Concat(cachedInspected.Select(m => m.ProductCode))
                .Concat(pkg.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.ProductCode))
                .Concat(cachedInspected.SelectMany(m => m.AppsAndFeaturesEntries ?? []).Select(e => e.ProductCode)),
            "upgradecode" => pkg.Installers.Select(i => i.UpgradeCode)
                .Concat(pkg.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.UpgradeCode))
                .Concat(yaml?.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.UpgradeCode) ?? [])
                .Concat(cachedInspected.Select(m => m.UpgradeCode))
                .Concat(cachedInspected.SelectMany(m => m.AppsAndFeaturesEntries ?? []).Select(e => e.UpgradeCode)),
            "hasinstallertype" => pkg.Installers.Select(i => i.InstallerType)
                .Concat(pkg.Installers.Select(i => i.NestedInstallerType))
                .Concat(yaml?.Installers.Select(i => i.InstallerType) ?? [])
                .Concat(yaml?.Installers.Select(i => i.NestedInstallerType) ?? [])
                .Concat(cachedInspected.Select(m => m.InstallerType))
                .Concat(cachedInspected.Select(m => m.NestedInstallerType)),
            "normalizedpackagenameandpublisher" => [
                pkg.PackageName ?? yaml?.PackageName ?? cachedInspected.Select(m => m.PackageName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
                pkg.Publisher ?? yaml?.Publisher ?? cachedInspected.Select(m => m.Publisher).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
            ],
            _ => [
                pkg.PackageIdentifier,
                pkg.PackageName ?? yaml?.PackageName ?? cachedInspected.Select(m => m.PackageName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
                pkg.Publisher ?? yaml?.Publisher ?? cachedInspected.Select(m => m.Publisher).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
            ],
        };

        return values.Any(v => v is not null && MatchesText(v, keyword, matchType));
    }

    private static bool MatchesAnyField(
        PackageMappingConfig pkg,
        ParsedWinGetYamlManifest? yaml,
        IReadOnlyList<InspectedArtifactMetadata> cachedInspected,
        string keyword,
        string? matchType)
    {
        IEnumerable<string?> candidates =
        [
            pkg.PackageIdentifier,
            pkg.PackageName ?? yaml?.PackageName,
            pkg.Publisher ?? yaml?.Publisher,
            pkg.Moniker ?? yaml?.Moniker,
            pkg.ShortDescription ?? yaml?.ShortDescription,
        ];

        candidates = candidates
            .Concat(cachedInspected.Select(m => m.PackageName))
            .Concat(cachedInspected.Select(m => m.Publisher))
            .Concat(pkg.Tags ?? yaml?.Tags ?? Enumerable.Empty<string?>())
            .Concat(pkg.Installers.SelectMany(i => i.Commands ?? []))
            .Concat(yaml?.Installers.SelectMany(i => i.Commands ?? []) ?? []);

        return candidates.Any(c => c is not null && MatchesText(c, keyword, matchType));
    }

    private static bool MatchesText(string candidate, string keyword, string? matchType)
    {
        return matchType?.ToLowerInvariant() switch
        {
            "exact" => string.Equals(candidate, keyword, StringComparison.Ordinal),
            "caseinsensitive" => string.Equals(candidate, keyword, StringComparison.OrdinalIgnoreCase),
            "startswith" => candidate.StartsWith(keyword, StringComparison.OrdinalIgnoreCase),
            "wildcard" => FileSystemName.MatchesSimpleExpression(keyword, candidate),
            _ => candidate.Contains(keyword, StringComparison.OrdinalIgnoreCase),
        };
    }

    private static string InferInstallerType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".msix" or ".msixbundle" => "msix",
        ".appx" or ".appxbundle" => "appx",
        ".msi" => "msi",
        ".zip" => "zip",
        ".ttf" or ".otf" or ".ttc" or ".otc" => "font",
        _ => "exe",
    };

    internal static ManifestSingleResponseDto? ApplyContractVersionCompatibility(
        ManifestSingleResponseDto? response,
        string? contractVersion)
    {
        if (response?.Data is null || string.IsNullOrWhiteSpace(contractVersion))
        {
            return response;
        }

        if (!TryParseContractVersion(contractVersion, out Version? negotiated))
        {
            return response;
        }

        bool allowFont = negotiated >= ContractVersion112;
        bool allowDsc = negotiated >= ContractVersion128;
        if (allowFont && allowDsc)
        {
            return response;
        }

        List<PackageVersionDto> filteredVersions = [];
        foreach (PackageVersionDto ver in response.Data.Versions)
        {
            List<InstallerDto> filteredInstallers = [];
            foreach (InstallerDto inst in ver.Installers)
            {
                if (!allowFont && (string.Equals(inst.InstallerType, "font", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inst.NestedInstallerType, "font", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!allowDsc && inst.DesiredStateConfiguration is not null)
                {
                    filteredInstallers.Add(CloneWithoutDesiredStateConfiguration(inst));
                }
                else
                {
                    filteredInstallers.Add(inst);
                }
            }

            if (filteredInstallers.Count > 0)
            {
                filteredVersions.Add(new PackageVersionDto
                {
                    PackageVersion = ver.PackageVersion,
                    Channel = ver.Channel,
                    DefaultLocale = ver.DefaultLocale,
                    Locales = ver.Locales,
                    Installers = filteredInstallers,
                });
            }
        }

        if (filteredVersions.Count == 0)
        {
            return null;
        }

        return new ManifestSingleResponseDto
        {
            Data = new PackageManifestDto
            {
                PackageIdentifier = response.Data.PackageIdentifier,
                Versions = filteredVersions,
            },
            ContinuationToken = response.ContinuationToken,
            UnsupportedQueryParameters = response.UnsupportedQueryParameters,
            RequiredQueryParameters = response.RequiredQueryParameters,
        };
    }

    private static bool TryParseContractVersion(string raw, out Version? parsed)
    {
        string trimmed = raw.Trim();
        int dash = trimmed.IndexOf('-');
        if (dash >= 0)
        {
            trimmed = trimmed[..dash];
        }

        return Version.TryParse(trimmed, out parsed);
    }

    private static InstallerDto CloneWithoutDesiredStateConfiguration(InstallerDto inst)
        => new()
        {
            InstallerIdentifier = inst.InstallerIdentifier,
            InstallerSha256 = inst.InstallerSha256,
            InstallerUrl = inst.InstallerUrl,
            Architecture = inst.Architecture,
            InstallerLocale = inst.InstallerLocale,
            Platform = inst.Platform,
            MinimumOSVersion = inst.MinimumOSVersion,
            InstallerType = inst.InstallerType,
            Scope = inst.Scope,
            SignatureSha256 = inst.SignatureSha256,
            InstallModes = inst.InstallModes,
            InstallerSwitches = inst.InstallerSwitches,
            InstallerSuccessCodes = inst.InstallerSuccessCodes,
            ExpectedReturnCodes = inst.ExpectedReturnCodes,
            UpgradeBehavior = inst.UpgradeBehavior,
            Commands = inst.Commands,
            Protocols = inst.Protocols,
            FileExtensions = inst.FileExtensions,
            Dependencies = inst.Dependencies,
            PackageFamilyName = inst.PackageFamilyName,
            ProductCode = inst.ProductCode,
            Capabilities = inst.Capabilities,
            RestrictedCapabilities = inst.RestrictedCapabilities,
            ReleaseDate = inst.ReleaseDate,
            ElevationRequirement = inst.ElevationRequirement,
            AppsAndFeaturesEntries = inst.AppsAndFeaturesEntries,
            NestedInstallerType = inst.NestedInstallerType,
            NestedInstallerFiles = inst.NestedInstallerFiles,
            RepairBehavior = inst.RepairBehavior,
            ArchiveBinariesDependOnPath = inst.ArchiveBinariesDependOnPath,
            DesiredStateConfiguration = null,
        };

    private static AdoBuildQuery CreateBuildQuery(
        PackageMappingConfig pkg,
        int requestedTop,
        out string? wildcardBranchPattern)
    {
        wildcardBranchPattern = NormalizeWildcardBranchPattern(pkg.Branch);
        bool requiresClientFiltering = RequiresClientFiltering(pkg, wildcardBranchPattern);
        int fetchTop = ComputeBuildFetchTop(requestedTop, requiresClientFiltering);

        return new AdoBuildQuery(
            pkg.Project,
            pkg.DefinitionId,
            fetchTop,
            wildcardBranchPattern is null ? pkg.Branch : null,
            pkg.BuildTags,
            pkg.BuildReasons,
            pkg.BuildResults,
            pkg.BuildNumberPattern);
    }

    private static AdoBuildQuery CreateBuildQuery(
        PipelineSourceConfig source,
        int requestedTop,
        out string? wildcardBranchPattern)
    {
        wildcardBranchPattern = NormalizeWildcardBranchPattern(source.Branch);
        bool requiresClientFiltering = RequiresClientFiltering(source, wildcardBranchPattern);
        int fetchTop = ComputeBuildFetchTop(requestedTop, requiresClientFiltering);

        return new AdoBuildQuery(
            source.Project,
            source.DefinitionId,
            fetchTop,
            wildcardBranchPattern is null ? source.Branch : null,
            source.BuildTags,
            source.BuildReasons,
            source.BuildResults,
            source.BuildNumberPattern);
    }

    private static string BuildBuildsCacheKey(
        AdoOrgContext org,
        AdoBuildQuery query,
        string? wildcardBranchPattern,
        string? buildNumberRegex,
        IReadOnlyList<string>? requiredStages,
        bool allowStageWarnings)
        => string.Join('|',
            "builds",
            org.OrganizationUrl,
            query.Project,
            query.DefinitionId.ToString(),
            query.Top.ToString(),
            query.BranchName ?? string.Empty,
            wildcardBranchPattern ?? string.Empty,
            query.BuildNumberPattern ?? string.Empty,
            buildNumberRegex ?? string.Empty,
            BuildCacheListSegment(query.BuildTags),
            BuildCacheListSegment(query.BuildReasons?.Select(ToAdoBuildReasonName)),
            BuildCacheListSegment(query.BuildResults?.Select(ToAdoBuildResultName)),
            BuildCacheListSegment(requiredStages),
            allowStageWarnings.ToString());

    private static IReadOnlyList<AdoBuildInfo> ApplyBuildFilters(
        IReadOnlyList<AdoBuildInfo> builds,
        string? wildcardBranchPattern,
        string? buildNumberPattern,
        string? buildNumberRegex)
    {
        IEnumerable<AdoBuildInfo> filtered = builds;

        if (!string.IsNullOrWhiteSpace(wildcardBranchPattern))
        {
            filtered = filtered.Where(build =>
            {
                if (string.IsNullOrWhiteSpace(build.SourceBranch))
                {
                    return false;
                }

                string sourceBranch = NormalizeBranchRef(build.SourceBranch);
                return FileSystemName.MatchesSimpleExpression(wildcardBranchPattern, sourceBranch);
            });
        }

        if (!string.IsNullOrWhiteSpace(buildNumberPattern))
        {
            string pattern = buildNumberPattern.Trim();
            filtered = filtered.Where(build => FileSystemName.MatchesSimpleExpression(pattern, build.BuildNumber));
        }

        if (!string.IsNullOrWhiteSpace(buildNumberRegex))
        {
            var regex = new Regex(buildNumberRegex, RegexOptions.None, TimeSpan.FromSeconds(1));
            filtered = filtered.Where(build => regex.IsMatch(build.BuildNumber));
        }

        return filtered.ToList();
    }

    private async Task<IReadOnlyList<AdoBuildInfo>> FilterBuildsForPackageAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        IReadOnlyList<AdoBuildInfo> builds,
        string? wildcardBranchPattern,
        int requestedTop,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AdoBuildInfo> filtered = ApplyBuildFilters(
            builds,
            wildcardBranchPattern,
            pkg.BuildNumberPattern,
            pkg.BuildNumberRegex);

        int targetCount = Math.Max(1, requestedTop);
        bool needsArtifactPresence = RequiresPackageArtifactPresenceCheck(pkg);
        bool needsStageChecks = HasRequiredStages(pkg.RequiredStages);
        if (needsArtifactPresence || needsStageChecks)
        {
            return await ApplyAdditionalBuildEligibilityFiltersAsync(
                org,
                pkg.Project,
                filtered,
                pkg.RequiredStages,
                pkg.AllowStageWarnings,
                targetCount,
                async build => !needsArtifactPresence || await BuildHasRequiredArtifactsForPackageAsync(org, pkg, build.Id, cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        return filtered.Take(targetCount).ToList();
    }

    private async Task<IReadOnlyList<AdoBuildInfo>> FilterBuildsForPipelineSourceAsync(
        AdoOrgContext org,
        PipelineSourceConfig source,
        IReadOnlyList<AdoBuildInfo> builds,
        string? wildcardBranchPattern,
        int requestedTop,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AdoBuildInfo> filtered = ApplyBuildFilters(
            builds,
            wildcardBranchPattern,
            source.BuildNumberPattern,
            source.BuildNumberRegex);

        int targetCount = Math.Max(1, requestedTop);
        return await ApplyAdditionalBuildEligibilityFiltersAsync(
            org,
            source.Project,
            filtered,
            source.RequiredStages,
            source.AllowStageWarnings,
            targetCount,
            build => BuildHasRequiredArtifactsForPipelineSourceAsync(org, source, build.Id, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<AdoBuildInfo>> ApplyAdditionalBuildEligibilityFiltersAsync(
        AdoOrgContext org,
        string project,
        IReadOnlyList<AdoBuildInfo> builds,
        IReadOnlyList<string>? requiredStages,
        bool allowStageWarnings,
        int maxResults,
        Func<AdoBuildInfo, Task<bool>> artifactPredicateAsync,
        CancellationToken cancellationToken)
    {
        List<string> normalizedRequiredStages = NormalizeRequiredStages(requiredStages);
        bool requiresStageChecks = normalizedRequiredStages.Count > 0;

        List<AdoBuildInfo> eligible = [];
        foreach (AdoBuildInfo build in builds)
        {
            if (eligible.Count >= maxResults)
            {
                break;
            }

            if (!await artifactPredicateAsync(build).ConfigureAwait(false))
            {
                continue;
            }

            if (requiresStageChecks)
            {
                bool stageEligible = await BuildSatisfiesRequiredStagesAsync(
                    org,
                    project,
                    build.Id,
                    normalizedRequiredStages,
                    allowStageWarnings,
                    cancellationToken).ConfigureAwait(false);
                if (!stageEligible)
                {
                    continue;
                }
            }

            eligible.Add(build);
        }

        return eligible;
    }

    private async Task<bool> BuildHasRequiredArtifactsForPackageAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        int buildId,
        CancellationToken cancellationToken)
    {
        if (!RequiresPackageArtifactPresenceCheck(pkg))
        {
            return true;
        }

        IReadOnlyList<AdoArtifactDescriptor> artifacts = await ListAllArtifactsCachedAsync(
            org,
            pkg.Project,
            buildId,
            cancellationToken).ConfigureAwait(false);
        HashSet<string> artifactNames = artifacts
            .Select(a => a.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(pkg.ManifestArtifactName)
            && !artifactNames.Contains(pkg.ManifestArtifactName))
        {
            return false;
        }

        if (pkg.Installers.Count > 0)
        {
            List<string> configuredInstallerArtifacts = pkg.Installers
                .Select(i => i.ArtifactName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (configuredInstallerArtifacts.Count > 0
                && !configuredInstallerArtifacts.Any(artifactNames.Contains))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<bool> BuildHasRequiredArtifactsForPipelineSourceAsync(
        AdoOrgContext org,
        PipelineSourceConfig source,
        int buildId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AdoArtifactDescriptor> artifacts = await ListAllArtifactsCachedAsync(
            org,
            source.Project,
            buildId,
            cancellationToken).ConfigureAwait(false);
        HashSet<string> artifactNames = artifacts
            .Select(a => a.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!artifactNames.Contains(source.ManifestArtifactName))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(source.InstallerArtifactName)
            || artifactNames.Contains(source.InstallerArtifactName);
    }

    private async Task<bool> BuildSatisfiesRequiredStagesAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        IReadOnlyList<string> requiredStages,
        bool allowStageWarnings,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AdoTimelineRecord> timeline = await GetBuildTimelineCachedAsync(
            org,
            project,
            buildId,
            cancellationToken).ConfigureAwait(false);

        List<AdoTimelineRecord> stages = timeline
            .Where(record => string.Equals(record.Type, "Stage", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (stages.Count == 0)
        {
            return false;
        }

        foreach (string requiredStage in requiredStages)
        {
            List<AdoTimelineRecord> matches = stages
                .Where(record =>
                    string.Equals(record.Identifier, requiredStage, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.Name, requiredStage, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 0 || !matches.Any(record => IsSuccessfulStageRecord(record, allowStageWarnings)))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<IReadOnlyList<AdoTimelineRecord>> GetBuildTimelineCachedAsync(
        AdoOrgContext org,
        string project,
        int buildId,
        CancellationToken cancellationToken)
    {
        string key = $"timeline|{org.OrganizationUrl}|{project}|{buildId}";
        return await metadataCache.GetOrCreateArtifactMetadataAsync(
            key,
            ct => adoClient.GetBuildTimelineAsync(org, project, buildId, ct),
            cancellationToken).ConfigureAwait(false);
    }

    private static bool IsSuccessfulStageRecord(AdoTimelineRecord record, bool allowStageWarnings)
    {
        if (!string.Equals(record.State, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(record.Result, "succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return allowStageWarnings
            && string.Equals(record.Result, "succeededWithIssues", StringComparison.OrdinalIgnoreCase);
    }

    private static int ComputeBuildFetchTop(int requestedTop, bool requiresClientFiltering)
        => requiresClientFiltering
            ? Math.Clamp(Math.Max(requestedTop * 3, requestedTop + 10), requestedTop, 100)
            : requestedTop;

    private static bool RequiresClientFiltering(PackageMappingConfig pkg, string? wildcardBranchPattern)
        => wildcardBranchPattern is not null
            || !string.IsNullOrWhiteSpace(pkg.BuildNumberPattern)
            || !string.IsNullOrWhiteSpace(pkg.BuildNumberRegex)
            || HasRequiredStages(pkg.RequiredStages)
            || RequiresPackageArtifactPresenceCheck(pkg);

    private static bool RequiresClientFiltering(PipelineSourceConfig source, string? wildcardBranchPattern)
        => wildcardBranchPattern is not null
            || !string.IsNullOrWhiteSpace(source.BuildNumberPattern)
            || !string.IsNullOrWhiteSpace(source.BuildNumberRegex)
            || HasRequiredStages(source.RequiredStages)
            || RequiresPipelineSourceArtifactPresenceCheck(source);

    private static bool RequiresPackageArtifactPresenceCheck(PackageMappingConfig pkg)
        => !string.IsNullOrWhiteSpace(pkg.ManifestArtifactName)
            || pkg.Installers.Count > 0;

    private static bool RequiresPipelineSourceArtifactPresenceCheck(PipelineSourceConfig source)
        => !string.IsNullOrWhiteSpace(source.ManifestArtifactName)
            || !string.IsNullOrWhiteSpace(source.InstallerArtifactName);

    private static bool HasRequiredStages(IReadOnlyList<string>? requiredStages)
        => requiredStages is not null && requiredStages.Any(stage => !string.IsNullOrWhiteSpace(stage));

    private static List<string> NormalizeRequiredStages(IReadOnlyList<string>? requiredStages)
        => requiredStages is null
            ? []
            : requiredStages
                .Where(stage => !string.IsNullOrWhiteSpace(stage))
                .Select(stage => stage.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    private static string? NormalizeWildcardBranchPattern(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return null;
        }

        string trimmed = branch.Trim();
        if (!HasGlobWildcards(trimmed))
        {
            return null;
        }

        return NormalizeBranchRef(trimmed);
    }

    private static bool HasGlobWildcards(string value)
        => value.IndexOf('*', StringComparison.Ordinal) >= 0
            || value.IndexOf('?', StringComparison.Ordinal) >= 0;

    private static string NormalizeBranchRef(string branch)
    {
        string trimmed = branch.Trim();
        if (trimmed.StartsWith("refs/", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.StartsWith("heads/", StringComparison.OrdinalIgnoreCase))
        {
            return $"refs/{trimmed}";
        }

        return $"refs/heads/{trimmed.TrimStart('/')}";
    }

    private static string BuildCacheListSegment(IEnumerable<string>? values)
        => values is null
            ? string.Empty
            : string.Join(
                ',',
                values
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Select(value => value.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(value => value, StringComparer.OrdinalIgnoreCase));

    private static string ToAdoBuildReasonName(AdoBuildReason reason)
        => reason.ToString();

    private static string ToAdoBuildResultName(AdoBuildResult result)
        => result.ToString();

    private static string BuildInspectionCacheKey(AdoOrgContext org, PackageMappingConfig pkg, int buildId, InstallerMappingConfig mapping)
    {
        string target = !string.IsNullOrWhiteSpace(mapping.FolderPath)
            ? $"folder:{mapping.FolderPath}:{mapping.FolderFilePattern}"
            : mapping.FilePath ?? mapping.FilePattern ?? "*";
        string nested = mapping.NestedInstallerFiles is { Count: > 0 }
            ? string.Join(",", mapping.NestedInstallerFiles.Select(n => $"{n.RelativeFilePath}:{n.PortableCommandAlias}"))
            : "";
        return $"inspect|{org.OrganizationUrl}|{pkg.Project}|{pkg.DefinitionId}|{pkg.PackageIdentifier}|{buildId}|{mapping.ArtifactName}|{target}|{mapping.InstallerType ?? ""}|{mapping.NestedInstallerType ?? ""}|{nested}";
    }

    private static string BuildStableTargetKey(string artifactName, string targetPath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{artifactName.ToLowerInvariant()}|{targetPath.Replace('\\', '/').ToLowerInvariant()}"));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private static string NormalizeFolderPrefix(string folderPath)
    {
        string normalized = folderPath.Replace('\\', '/').Trim('/');
        return normalized.Length == 0 ? "/" : "/" + normalized + "/";
    }

    private static AdoOrgContext ResolveOrg(RedirectorOptions opts, PackageMappingConfig pkg)
        => new(pkg.Organization ?? opts.DefaultOrganization, pkg.TenantId ?? opts.DefaultTenantId);

    private static List<string> CollectDistinct(IEnumerable<string?> values)
        => values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private sealed record CatalogPackageEntry(
        PackageMappingConfig Package,
        IReadOnlyDictionary<int, List<ParsedWinGetYamlManifest>>? PreloadedBuildManifests,
        string? PreferredInstallerArtifactName);

    private sealed record ResolvedInstallerTarget(
        InstallerMappingConfig Mapping,
        AdoArtifactDescriptor Artifact,
        List<AdoArtifactFileEntry> Files,
        bool IsFolderZip,
        bool AllowHashTrust,
        string TargetKey,
        YamlInstallerTemplate? YamlOverride);

    private sealed record ResolvedInstallerEntry(
        InstallerMappingConfig Mapping,
        AdoArtifactFileEntry PrimaryFile,
        string TargetKey,
        InspectedArtifactMetadata Inspected,
        YamlInstallerTemplate? Yaml);
}
