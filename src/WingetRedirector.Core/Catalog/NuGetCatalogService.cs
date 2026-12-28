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

internal sealed class NuGetCatalogService(
    INuGetV3Client nugetClient,
    IMetadataCache metadataCache,
    CompositeInstallerInspector inspector,
    ILogger<NuGetCatalogService> logger)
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
        IReadOnlyList<NuGetCatalogEntry> entries = await GetEffectivePackagesAsync(opts, cancellationToken)
            .ConfigureAwait(false);

        foreach (NuGetCatalogEntry entry in entries)
        {
            if (matches.Count >= maxResults)
            {
                break;
            }

            NuGetPackageConfig pkg = entry.Package;
            NuGetFeedContext feed = ToFeedContext(pkg);
            int top = Math.Max(1, pkg.VersionsCount ?? opts.BuildsPerPackage);
            IReadOnlyList<NuGetPackageVersionInfo> versions = await GetVersionsCachedAsync(feed, pkg, top, cancellationToken)
                .ConfigureAwait(false);

            if (versions.Count == 0)
            {
                continue;
            }

            NuGetPackageVersionInfo latestVer = versions[0];
            FeedPackageMetadata? latestMeta = await GetMetadataCachedAsync(feed, pkg.NuGetPackageId, latestVer.NormalizedVersion, cancellationToken)
                .ConfigureAwait(false);
            ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
            ParsedWinGetYamlManifest? latestArchiveManifest = localYaml ?? await TryGetEmbeddedManifestAsync(feed, pkg, latestVer, cancellationToken)
                .ConfigureAwait(false);
            DotnetToolPackageAnalysis? latestTool = pkg.Installers.Count == 0
                ? await AnalyzeDotnetToolCachedAsync(feed, pkg, latestVer.NormalizedVersion, latestMeta, cancellationToken).ConfigureAwait(false)
                : null;

            List<InspectedArtifactMetadata> cachedInspected = metadataCache
                .GetInspectedForPrefix(BuildInspectionKeyPrefix(feed, pkg))
                .ToList();

            if (!MatchesSearchCriteria(pkg, latestMeta, latestArchiveManifest, latestTool, cachedInspected, request))
            {
                continue;
            }

            List<ManifestSearchVersionDto> versionDtos = [];
            HashSet<string> seenVersions = new(StringComparer.OrdinalIgnoreCase);
            foreach (NuGetPackageVersionInfo ver in versions)
            {
                ParsedWinGetYamlManifest? archiveManifest = localYaml ?? await TryGetEmbeddedManifestAsync(feed, pkg, ver, cancellationToken)
                    .ConfigureAwait(false);
                string resolvedVersion = ResolveVersionString(pkg, ver, archiveManifest);
                if (!seenVersions.Add(resolvedVersion))
                {
                    continue;
                }

                versionDtos.Add(new ManifestSearchVersionDto
                {
                    PackageVersion = resolvedVersion,
                    Channel = null,
                });
            }

            if (versionDtos.Count == 0)
            {
                continue;
            }

            matches.Add(new ManifestSearchResponseItemDto
            {
                PackageIdentifier = pkg.PackageIdentifier,
                PackageName = pkg.PackageName ?? latestArchiveManifest?.PackageName ?? latestMeta?.PackageName ?? pkg.PackageIdentifier,
                Publisher = pkg.Publisher ?? latestArchiveManifest?.Publisher ?? latestMeta?.Publisher ?? "Unknown",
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
        NuGetCatalogEntry? entry = await FindPackageAsync(opts, packageIdentifier, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        NuGetPackageConfig pkg = entry.Package;
        if (!string.IsNullOrWhiteSpace(channel) && !string.Equals(pkg.Channel, channel, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        NuGetFeedContext feed = ToFeedContext(pkg);
        int top = Math.Max(1, pkg.VersionsCount ?? opts.BuildsPerPackage);
        IReadOnlyList<NuGetPackageVersionInfo> versions = await GetVersionsCachedAsync(feed, pkg, top, cancellationToken)
            .ConfigureAwait(false);
        if (versions.Count == 0)
        {
            return null;
        }

        ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
        List<PackageVersionDto> versionDtos = [];
        HashSet<string> seenVersions = new(StringComparer.OrdinalIgnoreCase);

        foreach (NuGetPackageVersionInfo ver in versions)
        {
            ParsedWinGetYamlManifest? archiveManifest = localYaml ?? await TryGetEmbeddedManifestAsync(feed, pkg, ver, cancellationToken)
                .ConfigureAwait(false);
            string resolvedVersion = ResolveVersionString(pkg, ver, archiveManifest);
            if (!string.IsNullOrWhiteSpace(versionFilter) && !string.Equals(resolvedVersion, versionFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FeedPackageMetadata? meta = await GetMetadataCachedAsync(feed, pkg.NuGetPackageId, ver.NormalizedVersion, cancellationToken)
                .ConfigureAwait(false);

            List<InstallerDto> installerDtos = await ResolveAndBuildInstallersAsync(
                feed,
                pkg,
                ver,
                resolvedVersion,
                meta,
                archiveManifest,
                baseUrl,
                opts.CallerHeaderSecret,
                cancellationToken).ConfigureAwait(false);

            if (installerDtos.Count == 0 || !seenVersions.Add(resolvedVersion))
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
                    Publisher = pkg.Publisher ?? archiveManifest?.Publisher ?? meta?.Publisher ?? "Unknown",
                    PublisherUrl = pkg.PublisherUrl ?? archiveManifest?.PublisherUrl,
                    PackageName = pkg.PackageName ?? archiveManifest?.PackageName ?? meta?.PackageName ?? pkg.PackageIdentifier,
                    PackageUrl = pkg.PackageUrl ?? archiveManifest?.PackageUrl ?? meta?.PackageUrl,
                    License = pkg.License ?? archiveManifest?.License ?? meta?.License ?? "Proprietary",
                    LicenseUrl = pkg.LicenseUrl ?? archiveManifest?.LicenseUrl ?? meta?.LicenseUrl,
                    ShortDescription = pkg.ShortDescription ?? archiveManifest?.ShortDescription ?? meta?.ShortDescription ?? $"NuGet package {pkg.NuGetPackageId}",
                    Description = pkg.Description ?? archiveManifest?.Description ?? meta?.Description,
                    Moniker = pkg.Moniker ?? archiveManifest?.Moniker,
                    Tags = pkg.Tags ?? archiveManifest?.Tags ?? meta?.Tags?.ToList(),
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

        NuGetCatalogEntry? entry = await FindPackageAsync(opts, packageIdentifier, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        NuGetPackageConfig pkg = entry.Package;
        NuGetFeedContext feed = ToFeedContext(pkg);
        int top = Math.Max(1, pkg.VersionsCount ?? opts.BuildsPerPackage);
        IReadOnlyList<NuGetPackageVersionInfo> versions = await GetVersionsCachedAsync(feed, pkg, top, cancellationToken)
            .ConfigureAwait(false);

        ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
        NuGetPackageVersionInfo? matchedVersion = null;
        foreach (NuGetPackageVersionInfo ver in versions)
        {
            ParsedWinGetYamlManifest? archiveManifest = localYaml ?? await TryGetEmbeddedManifestAsync(feed, pkg, ver, cancellationToken)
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

        // Check synthesized .NET tool targets first when no explicit Installers override them.
        if (pkg.Installers.Count == 0)
        {
            FeedPackageMetadata? meta = await GetMetadataCachedAsync(feed, pkg.NuGetPackageId, matchedVersion.NormalizedVersion, cancellationToken)
                .ConfigureAwait(false);
            DotnetToolPackageAnalysis tool = await AnalyzeDotnetToolCachedAsync(feed, pkg, matchedVersion.NormalizedVersion, meta, cancellationToken)
                .ConfigureAwait(false);
            DotnetToolResolvedTarget? toolTarget = tool.Targets.FirstOrDefault(t =>
                string.Equals(t.TargetKey, installerKey, StringComparison.OrdinalIgnoreCase));
            if (toolTarget is not null)
            {
                string cacheKey = BuildToolInspectionCacheKey(feed, pkg, matchedVersion.NormalizedVersion, toolTarget);
                long? length = metadataCache.TryGetInspectedMetadata(cacheKey, out InspectedArtifactMetadata? cached) ? cached?.SizeBytes : null;
                List<DeterministicZipInput> inputs = DotnetToolPackageResolver.BuildZipInputs(
                    toolTarget,
                    async (srcPkgId, path, ct) => (await nugetClient.OpenArchiveEntryStreamAsync(feed, srcPkgId, matchedVersion.NormalizedVersion, path, ct).ConfigureAwait(false)).Stream);
                string zipName = $"{pkg.PackageIdentifier}-{matchedVersion.NormalizedVersion}-{toolTarget.Architecture}.zip";
                return new ArtifactDownloadPlan(
                    zipName,
                    length,
                    (dest, ct) => DeterministicZipBuilder.WriteDeterministicZipAsync(dest, inputs, ct));
            }
        }

        // Fall back to explicit FeedInstallerMappingConfig selectors or whole-nupkg ZIP.
        IReadOnlyList<FeedInstallerMappingConfig> mappings = pkg.Installers.Count > 0
            ? pkg.Installers
            : [new FeedInstallerMappingConfig { InstallerType = "zip" }];

        IReadOnlyList<FeedArchiveFileEntry>? files = null;
        foreach (FeedInstallerMappingConfig mapping in mappings)
        {
            if (!string.IsNullOrWhiteSpace(mapping.FolderPath))
            {
                files ??= await ListArchiveFilesCachedAsync(feed, pkg.NuGetPackageId, matchedVersion.NormalizedVersion, cancellationToken).ConfigureAwait(false);
                string prefix = NormalizeFolderPrefix(mapping.FolderPath);
                List<FeedArchiveFileEntry> folderFiles = files
                    .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && FileSystemName.MatchesSimpleExpression(mapping.FolderFilePattern, Path.GetFileName(f.Path)))
                    .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                string key = BuildStableTargetKey(feed.ServiceIndexUrl, pkg.NuGetPackageId, $"folder:{mapping.FolderPath}:{mapping.FolderFilePattern}");
                if (string.Equals(key, installerKey, StringComparison.OrdinalIgnoreCase) && folderFiles.Count > 0)
                {
                    List<DeterministicZipInput> inputs = folderFiles.Select(f =>
                    {
                        string rel = f.Path[prefix.Length..];
                        return new DeterministicZipInput(
                            rel,
                            async ct => (await nugetClient.OpenArchiveEntryStreamAsync(feed, pkg.NuGetPackageId, matchedVersion.NormalizedVersion, f.Path, ct).ConfigureAwait(false)).Stream);
                    }).ToList();
                    return new ArtifactDownloadPlan(
                        $"{pkg.PackageIdentifier}-{matchedVersion.NormalizedVersion}.zip",
                        null,
                        (dest, ct) => DeterministicZipBuilder.WriteDeterministicZipAsync(dest, inputs, ct));
                }
            }
            else if (!string.IsNullOrWhiteSpace(mapping.FilePath) || !string.IsNullOrWhiteSpace(mapping.FilePattern))
            {
                files ??= await ListArchiveFilesCachedAsync(feed, pkg.NuGetPackageId, matchedVersion.NormalizedVersion, cancellationToken).ConfigureAwait(false);
                FeedArchiveFileEntry? matched = MatchSingleFile(files, mapping.FilePath, mapping.FilePattern);
                if (matched is not null)
                {
                    string key = BuildStableTargetKey(feed.ServiceIndexUrl, pkg.NuGetPackageId, matched.Path);
                    if (string.Equals(key, installerKey, StringComparison.OrdinalIgnoreCase))
                    {
                        return new ArtifactDownloadPlan(
                            Path.GetFileName(matched.Path),
                            matched.Size,
                            async (dest, ct) =>
                            {
                                await using AdoFileStreamResult res = await nugetClient
                                    .OpenArchiveEntryStreamAsync(feed, pkg.NuGetPackageId, matchedVersion.NormalizedVersion, matched.Path, ct)
                                    .ConfigureAwait(false);
                                await res.Stream.CopyToAsync(dest, ct).ConfigureAwait(false);
                            });
                    }
                }
            }
            else
            {
                string key = BuildStableTargetKey(feed.ServiceIndexUrl, pkg.NuGetPackageId, $"whole:{mapping.Architecture ?? ""}:{mapping.InstallerType ?? "zip"}");
                if (string.Equals(key, installerKey, StringComparison.OrdinalIgnoreCase))
                {
                    return new ArtifactDownloadPlan(
                        $"{pkg.PackageIdentifier}-{matchedVersion.NormalizedVersion}.zip",
                        null,
                        async (dest, ct) =>
                        {
                            await using AdoFileStreamResult res = await nugetClient
                                .OpenPackageArchiveStreamAsync(feed, pkg.NuGetPackageId, matchedVersion.NormalizedVersion, ct)
                                .ConfigureAwait(false);
                            await res.Stream.CopyToAsync(dest, ct).ConfigureAwait(false);
                        });
                }
            }
        }

        return null;
    }

    private async Task<List<InstallerDto>> ResolveAndBuildInstallersAsync(
        NuGetFeedContext feed,
        NuGetPackageConfig pkg,
        NuGetPackageVersionInfo ver,
        string resolvedVersion,
        FeedPackageMetadata? meta,
        ParsedWinGetYamlManifest? archiveManifest,
        string baseUrl,
        string? callerHeaderSecret,
        CancellationToken cancellationToken)
    {
        if (pkg.Installers.Count == 0)
        {
            DotnetToolPackageAnalysis tool = await AnalyzeDotnetToolCachedAsync(feed, pkg, ver.NormalizedVersion, meta, cancellationToken)
                .ConfigureAwait(false);

            if (tool.IsDotnetTool && tool.Targets.Count > 0)
            {
                List<InstallerDto> toolDtos = [];
                foreach (DotnetToolResolvedTarget target in tool.Targets)
                {
                    string cacheKey = BuildToolInspectionCacheKey(feed, pkg, ver.NormalizedVersion, target);
                    InspectedArtifactMetadata inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                        cacheKey,
                        async ct =>
                        {
                            List<DeterministicZipInput> inputs = DotnetToolPackageResolver.BuildZipInputs(
                                target,
                                async (srcPkgId, path, c) => (await nugetClient.OpenArchiveEntryStreamAsync(feed, srcPkgId, ver.NormalizedVersion, path, c).ConfigureAwait(false)).Stream);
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

                    string url = BuildDownloadUrl(baseUrl, pkg.PackageIdentifier, resolvedVersion, target.TargetKey, callerHeaderSecret);
                    YamlInstallerTemplate? yaml = archiveManifest?.Installers.FirstOrDefault(y =>
                        string.Equals(y.Architecture, target.Architecture, StringComparison.OrdinalIgnoreCase));

                    DependenciesDto? deps = yaml?.Dependencies
                        ?? (target.RuntimeDependencies.Count > 0
                            ? new DependenciesDto { PackageDependencies = target.RuntimeDependencies.ToList() }
                            : null);

                    toolDtos.Add(new InstallerDto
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

                return toolDtos;
            }
        }

        // Non-DotnetTool NuGet package or explicit Installers override.
        IReadOnlyList<FeedInstallerMappingConfig> mappings = pkg.Installers.Count > 0
            ? pkg.Installers
            : [new FeedInstallerMappingConfig { InstallerType = "zip" }];

        List<InstallerDto> results = [];
        IReadOnlyList<FeedArchiveFileEntry>? files = null;
        foreach (FeedInstallerMappingConfig mapping in mappings)
        {
            string targetKey;
            InspectedArtifactMetadata inspected;
            string primaryPath;

            if (!string.IsNullOrWhiteSpace(mapping.FolderPath))
            {
                files ??= await ListArchiveFilesCachedAsync(feed, pkg.NuGetPackageId, ver.NormalizedVersion, cancellationToken).ConfigureAwait(false);
                string prefix = NormalizeFolderPrefix(mapping.FolderPath);
                List<FeedArchiveFileEntry> folderFiles = files
                    .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && FileSystemName.MatchesSimpleExpression(mapping.FolderFilePattern, Path.GetFileName(f.Path)))
                    .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (folderFiles.Count == 0)
                {
                    continue;
                }

                targetKey = BuildStableTargetKey(feed.ServiceIndexUrl, pkg.NuGetPackageId, $"folder:{mapping.FolderPath}:{mapping.FolderFilePattern}");
                primaryPath = folderFiles[0].Path;
                string cacheKey = $"{BuildInspectionKeyPrefix(feed, pkg)}{ver.NormalizedVersion}|{targetKey}";
                inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                    cacheKey,
                    async ct =>
                    {
                        List<DeterministicZipInput> inputs = folderFiles.Select(f =>
                        {
                            string rel = f.Path[prefix.Length..];
                            return new DeterministicZipInput(
                                rel,
                                async c => (await nugetClient.OpenArchiveEntryStreamAsync(feed, pkg.NuGetPackageId, ver.NormalizedVersion, f.Path, c).ConfigureAwait(false)).Stream);
                        }).ToList();
                        string tempZip = Path.Combine(Path.GetTempPath(), $"winget-nugetzip-{Guid.NewGuid():N}.zip");
                        try
                        {
                            await using (FileStream fs = new(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                await DeterministicZipBuilder.WriteDeterministicZipAsync(fs, inputs, ct).ConfigureAwait(false);
                            }

                            await using FileStream readStream = File.OpenRead(tempZip);
                            return await inspector.InspectStreamAsync(readStream, $"{pkg.PackageIdentifier}.zip", ToInspectorMapping(mapping), ct)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            try { File.Delete(tempZip); } catch { }
                        }
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(mapping.FilePath) || !string.IsNullOrWhiteSpace(mapping.FilePattern))
            {
                files ??= await ListArchiveFilesCachedAsync(feed, pkg.NuGetPackageId, ver.NormalizedVersion, cancellationToken).ConfigureAwait(false);
                FeedArchiveFileEntry? matched = MatchSingleFile(files, mapping.FilePath, mapping.FilePattern);
                if (matched is null)
                {
                    continue;
                }

                targetKey = BuildStableTargetKey(feed.ServiceIndexUrl, pkg.NuGetPackageId, matched.Path);
                primaryPath = matched.Path;
                string cacheKey = $"{BuildInspectionKeyPrefix(feed, pkg)}{ver.NormalizedVersion}|{targetKey}";
                inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                    cacheKey,
                    async ct =>
                    {
                        await using AdoFileStreamResult res = await nugetClient
                            .OpenArchiveEntryStreamAsync(feed, pkg.NuGetPackageId, ver.NormalizedVersion, matched.Path, ct)
                            .ConfigureAwait(false);
                        return await inspector.InspectStreamAsync(res.Stream, Path.GetFileName(matched.Path), ToInspectorMapping(mapping), ct)
                            .ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                targetKey = BuildStableTargetKey(feed.ServiceIndexUrl, pkg.NuGetPackageId, $"whole:{mapping.Architecture ?? ""}:{mapping.InstallerType ?? "zip"}");
                primaryPath = $"{pkg.NuGetPackageId}.zip";
                string cacheKey = $"{BuildInspectionKeyPrefix(feed, pkg)}{ver.NormalizedVersion}|{targetKey}";
                inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                    cacheKey,
                    async ct =>
                    {
                        await using AdoFileStreamResult res = await nugetClient
                            .OpenPackageArchiveStreamAsync(feed, pkg.NuGetPackageId, ver.NormalizedVersion, ct)
                            .ConfigureAwait(false);
                        return await inspector.InspectStreamAsync(res.Stream, $"{pkg.PackageIdentifier}.zip", ToInspectorMapping(mapping), ct)
                            .ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            string installerType = mapping.InstallerType ?? inspected.InstallerType ?? "zip";
            string arch = mapping.Architecture ?? inspected.Architecture ?? "neutral";
            string url = BuildDownloadUrl(baseUrl, pkg.PackageIdentifier, resolvedVersion, targetKey, callerHeaderSecret);
            results.Add(new InstallerDto
            {
                InstallerIdentifier = $"{arch}-{installerType}-{targetKey}",
                InstallerSha256 = inspected.InstallerSha256,
                InstallerUrl = url,
                Architecture = arch,
                InstallerType = installerType,
                Scope = mapping.Scope,
                Commands = mapping.Commands,
                Dependencies = mapping.Dependencies,
                NestedInstallerType = mapping.NestedInstallerType ?? inspected.NestedInstallerType,
                NestedInstallerFiles = mapping.NestedInstallerFiles?.Select(n => new NestedInstallerFileDto
                {
                    RelativeFilePath = n.RelativeFilePath,
                    PortableCommandAlias = n.PortableCommandAlias,
                }).ToList() ?? inspected.NestedInstallerFiles,
                PackageFamilyName = mapping.PackageFamilyName ?? inspected.PackageFamilyName,
                ProductCode = mapping.ProductCode ?? inspected.ProductCode,
                AppsAndFeaturesEntries = mapping.AppsAndFeaturesEntries ?? inspected.AppsAndFeaturesEntries,
                ArchiveBinariesDependOnPath = mapping.ArchiveBinariesDependOnPath,
                DesiredStateConfiguration = mapping.DesiredStateConfiguration,
            });
        }

        return results;
    }

    private async Task<NuGetCatalogEntry?> FindPackageAsync(
        RedirectorOptions opts,
        string packageIdentifier,
        CancellationToken cancellationToken)
    {
        NuGetPackageConfig? explicitPkg = opts.NuGetPackages.FirstOrDefault(p =>
            string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
        if (explicitPkg is not null)
        {
            return new NuGetCatalogEntry(explicitPkg);
        }

        if (opts.NuGetSources.Count == 0)
        {
            return null;
        }

        IReadOnlyList<NuGetCatalogEntry> all = await GetEffectivePackagesAsync(opts, cancellationToken).ConfigureAwait(false);
        return all.FirstOrDefault(e =>
            string.Equals(e.Package.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyList<NuGetCatalogEntry>> GetEffectivePackagesAsync(
        RedirectorOptions opts,
        CancellationToken cancellationToken)
    {
        List<NuGetCatalogEntry> entries = opts.NuGetPackages.Select(p => new NuGetCatalogEntry(p)).ToList();
        if (opts.NuGetSources.Count == 0)
        {
            return entries;
        }

        HashSet<string> claimedIds = opts.Packages.Select(p => p.PackageIdentifier)
            .Concat(opts.FeedPackages.Select(p => p.PackageIdentifier))
            .Concat(opts.NuGetPackages.Select(p => p.PackageIdentifier))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (NuGetSourceConfig source in opts.NuGetSources)
        {
            try
            {
                var feed = new NuGetFeedContext(
                    source.ServiceIndexUrl,
                    source.TokenEnvironmentVariable,
                    source.UsernameEnvironmentVariable,
                    source.ApiKeyHeaderName,
                    source.UseGhCliAuth);

                int requestedTop = Math.Min(Math.Max(source.MaxPackages * 3, source.MaxPackages + 10), 200);
                SearchListBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
                    $"nuget-search|{source.ServiceIndexUrl}|{source.PackageNameQuery ?? ""}|{source.IncludePrerelease}|{requestedTop}",
                    async ct => new SearchListBox(await nugetClient.SearchPackagesAsync(feed, source.PackageNameQuery, source.IncludePrerelease, requestedTop, ct).ConfigureAwait(false)),
                    cancellationToken).ConfigureAwait(false);

                int discovered = 0;
                foreach (NuGetPackageSummary summary in box.Value)
                {
                    if (discovered >= source.MaxPackages)
                    {
                        break;
                    }

                    if (DotnetToolInspector.IsDotnetToolRidPackage(summary.PackageTypes)
                        && !DotnetToolInspector.HasPackageType(summary.PackageTypes, DotnetToolInspector.DotnetToolPackageType))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(source.PackageNamePattern)
                        && !FileSystemName.MatchesSimpleExpression(source.PackageNamePattern, summary.Id, ignoreCase: true))
                    {
                        continue;
                    }

                    string? latestVer = summary.Versions
                        .Where(v => source.IncludePrerelease || !AdoFeedClient.IsPrereleaseVersion(FeedProtocol.NuGet, v))
                        .FirstOrDefault(v => MatchesVersionFilters(source.VersionPattern, source.ExcludeVersionPattern, source.VersionFilterRegex, v));
                    if (string.IsNullOrWhiteSpace(latestVer))
                    {
                        continue;
                    }

                    string candidateId = BuildDiscoveredPackageIdentifier(source.PackageIdentifierPrefix, summary.Id);
                    if (source.AllowedPackageIdentifiers is { Count: > 0 } allowList
                        && !allowList.Any(p => FileSystemName.MatchesSimpleExpression(p, candidateId, ignoreCase: true)))
                    {
                        continue;
                    }

                    if (source.ExcludedPackageIdentifiers is { Count: > 0 } blockList
                        && blockList.Any(p => FileSystemName.MatchesSimpleExpression(p, candidateId, ignoreCase: true)))
                    {
                        continue;
                    }

                    if (claimedIds.Contains(candidateId))
                    {
                        continue;
                    }

                    var synthetic = new NuGetPackageConfig
                    {
                        PackageIdentifier = candidateId,
                        ServiceIndexUrl = source.ServiceIndexUrl,
                        NuGetPackageId = summary.Id,
                        TokenEnvironmentVariable = source.TokenEnvironmentVariable,
                        UsernameEnvironmentVariable = source.UsernameEnvironmentVariable,
                        ApiKeyHeaderName = source.ApiKeyHeaderName,
                        UseGhCliAuth = source.UseGhCliAuth,
                        TargetFramework = source.TargetFramework,
                        Channel = source.Channel,
                        VersionsCount = source.VersionsCount,
                        VersionPattern = source.VersionPattern,
                        ExcludeVersionPattern = source.ExcludeVersionPattern,
                        VersionFilterRegex = source.VersionFilterRegex,
                        IncludePrerelease = source.IncludePrerelease,
                        IncludeUnlisted = source.IncludeUnlisted,
                        TrustManifestHashes = source.TrustManifestHashes,
                    };

                    FeedPackageMetadata? meta = await GetMetadataCachedAsync(feed, summary.Id, latestVer, cancellationToken)
                        .ConfigureAwait(false);
                    if (DotnetToolInspector.IsDotnetToolRidPackage(meta?.PackageTypes)
                        && !DotnetToolInspector.HasPackageType(meta?.PackageTypes, DotnetToolInspector.DotnetToolPackageType))
                    {
                        continue;
                    }

                    DotnetToolPackageAnalysis tool = await AnalyzeDotnetToolCachedAsync(feed, synthetic, latestVer, meta, cancellationToken)
                        .ConfigureAwait(false);
                    if (!tool.IsDotnetTool)
                    {
                        IReadOnlyList<FeedArchiveFileEntry> files = await ListArchiveFilesCachedAsync(feed, summary.Id, latestVer, cancellationToken)
                            .ConfigureAwait(false);
                        bool hasInstallable = files.Any(f => InstallableArchiveExtensions.Any(ext => f.Path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)));
                        if (!hasInstallable)
                        {
                            continue;
                        }
                    }

                    claimedIds.Add(synthetic.PackageIdentifier);
                    entries.Add(new NuGetCatalogEntry(synthetic));
                    discovered++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "NuGet v3 auto-discovery failed for '{Url}'; continuing.", source.ServiceIndexUrl);
            }
        }

        return entries;
    }

    private async Task<IReadOnlyList<NuGetPackageVersionInfo>> GetVersionsCachedAsync(
        NuGetFeedContext feed,
        NuGetPackageConfig pkg,
        int top,
        CancellationToken cancellationToken)
    {
        bool hasFilters = !string.IsNullOrWhiteSpace(pkg.VersionPattern)
            || !string.IsNullOrWhiteSpace(pkg.ExcludeVersionPattern)
            || !string.IsNullOrWhiteSpace(pkg.VersionFilterRegex);
        int fetchTop = hasFilters ? Math.Min(Math.Max(top * 4, top + 20), 400) : top;
        string key = $"nuget-vers|{feed.ServiceIndexUrl}|{pkg.NuGetPackageId}|{pkg.IncludePrerelease}|{top}|{fetchTop}|{pkg.VersionPattern ?? ""}|{pkg.ExcludeVersionPattern ?? ""}|{pkg.VersionFilterRegex ?? ""}";
        VersionsBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
            key,
            async ct =>
            {
                IReadOnlyList<NuGetPackageVersionInfo> raw = await nugetClient
                    .GetPackageVersionsAsync(feed, pkg.NuGetPackageId, pkg.IncludePrerelease, fetchTop, ct)
                    .ConfigureAwait(false);
                if (!hasFilters)
                {
                    return new VersionsBox(raw);
                }

                return new VersionsBox(raw
                    .Where(v => MatchesVersionFilters(pkg.VersionPattern, pkg.ExcludeVersionPattern, pkg.VersionFilterRegex, v.Version))
                    .Take(top)
                    .ToList());
            },
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private async Task<FeedPackageMetadata?> GetMetadataCachedAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken)
    {
        MetaBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
            $"nuget-meta|{feed.ServiceIndexUrl}|{packageId}|{version}",
            async ct => new MetaBox(await nugetClient.GetPackageMetadataAsync(feed, packageId, version, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private async Task<IReadOnlyList<FeedArchiveFileEntry>> ListArchiveFilesCachedAsync(
        NuGetFeedContext feed,
        string packageId,
        string version,
        CancellationToken cancellationToken)
    {
        FilesBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
            $"nuget-files|{feed.ServiceIndexUrl}|{packageId}|{version}",
            async ct => new FilesBox(await nugetClient.ListArchiveFilesAsync(feed, packageId, version, ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private async Task<DotnetToolPackageAnalysis> AnalyzeDotnetToolCachedAsync(
        NuGetFeedContext feed,
        NuGetPackageConfig pkg,
        string version,
        FeedPackageMetadata? meta,
        CancellationToken cancellationToken)
    {
        string key = $"nuget-tool|{feed.ServiceIndexUrl}|{pkg.NuGetPackageId}|{version}|{pkg.TargetFramework ?? ""}";
        ToolBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
            key,
            async ct => new ToolBox(await DotnetToolPackageResolver.AnalyzeAsync(
                feed.ServiceIndexUrl,
                pkg.NuGetPackageId,
                version,
                pkg.TargetFramework,
                meta,
                (pid, ver, c) => ListArchiveFilesCachedAsync(feed, pid, ver, c),
                async (pid, ver, path, c) =>
                {
                    await using AdoFileStreamResult res = await nugetClient.OpenArchiveEntryStreamAsync(feed, pid, ver, path, c).ConfigureAwait(false);
                    using var reader = new StreamReader(res.Stream, Encoding.UTF8);
                    return await reader.ReadToEndAsync(c).ConfigureAwait(false);
                },
                logger,
                ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private async Task<ParsedWinGetYamlManifest?> TryGetEmbeddedManifestAsync(
        NuGetFeedContext feed,
        NuGetPackageConfig pkg,
        NuGetPackageVersionInfo ver,
        CancellationToken cancellationToken)
    {
        string key = $"nuget-yaml|{feed.ServiceIndexUrl}|{pkg.NuGetPackageId}|{ver.NormalizedVersion}";
        YamlBox box = await metadataCache.GetOrCreateArtifactMetadataAsync(
            key,
            async ct =>
            {
                IReadOnlyList<FeedArchiveFileEntry> files = await ListArchiveFilesCachedAsync(feed, pkg.NuGetPackageId, ver.NormalizedVersion, ct)
                    .ConfigureAwait(false);
                List<FeedArchiveFileEntry> manifestFiles = files
                    .Where(f => WinGetYamlManifestLoader.IsSupportedManifestFile(f.Path)
                        && (f.Path.Contains("/winget/", StringComparison.OrdinalIgnoreCase)
                            || f.Path.EndsWith(".installer.yaml", StringComparison.OrdinalIgnoreCase)
                            || f.Path.EndsWith(".installer.yml", StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (manifestFiles.Count == 0)
                {
                    return new YamlBox(null);
                }

                List<(string FileName, string Content)> loaded = [];
                foreach (FeedArchiveFileEntry mf in manifestFiles)
                {
                    await using AdoFileStreamResult res = await nugetClient
                        .OpenArchiveEntryStreamAsync(feed, pkg.NuGetPackageId, ver.NormalizedVersion, mf.Path, ct)
                        .ConfigureAwait(false);
                    using var reader = new StreamReader(res.Stream, Encoding.UTF8);
                    loaded.Add((Path.GetFileName(mf.Path), await reader.ReadToEndAsync(ct).ConfigureAwait(false)));
                }

                return new YamlBox(WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage(loaded, logger).FirstOrDefault());
            },
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private static string BuildDownloadUrl(string baseUrl, string packageIdentifier, string resolvedVersion, string targetKey, string? callerHeaderSecret)
    {
        string url = $"{baseUrl.TrimEnd('/')}/nuget-artifacts/{Uri.EscapeDataString(packageIdentifier)}/{Uri.EscapeDataString(resolvedVersion)}/{targetKey}";
        if (!string.IsNullOrEmpty(callerHeaderSecret))
        {
            long expires = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds();
            string sig = ArtifactUrlSignature.SignNuGet(callerHeaderSecret, packageIdentifier, resolvedVersion, targetKey, expires);
            url = $"{url}?sig={sig}&exp={expires}";
        }

        return url;
    }

    private static NuGetFeedContext ToFeedContext(NuGetPackageConfig pkg)
        => new(pkg.ServiceIndexUrl, pkg.TokenEnvironmentVariable, pkg.UsernameEnvironmentVariable, pkg.ApiKeyHeaderName, pkg.UseGhCliAuth);

    private static string BuildInspectionKeyPrefix(NuGetFeedContext feed, NuGetPackageConfig pkg)
        => $"nuget-inspect|{feed.ServiceIndexUrl}|{pkg.NuGetPackageId}|{pkg.PackageIdentifier}|";

    private static string BuildToolInspectionCacheKey(NuGetFeedContext feed, NuGetPackageConfig pkg, string version, DotnetToolResolvedTarget target)
        => $"{BuildInspectionKeyPrefix(feed, pkg)}{version}|tool|{target.TargetKey}";

    private static string BuildStableTargetKey(string feedUrl, string packageId, string descriptor)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"nuget|{feedUrl.ToLowerInvariant()}|{packageId.ToLowerInvariant()}|{descriptor.Replace('\\', '/').ToLowerInvariant()}"));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private static InstallerMappingConfig ToInspectorMapping(FeedInstallerMappingConfig mapping)
        => new()
        {
            ArtifactName = "nuget",
            FilePath = mapping.FilePath,
            FilePattern = mapping.FilePattern,
            FolderPath = mapping.FolderPath,
            FolderFilePattern = mapping.FolderFilePattern,
            InstallerType = mapping.InstallerType ?? (string.IsNullOrWhiteSpace(mapping.FilePath) && string.IsNullOrWhiteSpace(mapping.FilePattern) ? "zip" : null),
            NestedInstallerType = mapping.NestedInstallerType,
            NestedInstallerFiles = mapping.NestedInstallerFiles,
            Architecture = mapping.Architecture,
        };

    private static string ResolveVersionString(NuGetPackageConfig pkg, NuGetPackageVersionInfo ver, ParsedWinGetYamlManifest? yaml)
    {
        if (pkg.VersionSource == VersionSourceMode.PackageMetadata && !string.IsNullOrWhiteSpace(yaml?.PackageVersion))
        {
            return yaml.PackageVersion;
        }

        if (pkg.VersionSource == VersionSourceMode.BuildNumberRegex && !string.IsNullOrWhiteSpace(pkg.VersionRegex))
        {
            Match m = Regex.Match(ver.Version, pkg.VersionRegex);
            if (m.Success)
            {
                return m.Groups["version"].Success ? m.Groups["version"].Value : (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value);
            }
        }

        return ver.NormalizedVersion;
    }

    private static bool MatchesVersionFilters(string? include, string? exclude, string? regex, string version)
    {
        if (!string.IsNullOrWhiteSpace(include) && !FileSystemName.MatchesSimpleExpression(include, version, ignoreCase: true))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(exclude) && FileSystemName.MatchesSimpleExpression(exclude, version, ignoreCase: true))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(regex) && !Regex.IsMatch(version, regex, RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesSearchCriteria(
        NuGetPackageConfig pkg,
        FeedPackageMetadata? meta,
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
                if (!MatchesFilter(pkg, meta, yaml, tool, cachedInspected, filter))
                {
                    return false;
                }
            }
        }

        if (request.Query is { KeyWord: { Length: > 0 } keyword })
        {
            bool matched = MatchesAnyField(pkg, meta, yaml, tool, cachedInspected, keyword, request.Query.MatchType);
            if (!matched && request.Inclusions is { Count: > 0 })
            {
                matched = request.Inclusions.Any(inc => MatchesFilter(pkg, meta, yaml, tool, cachedInspected, inc));
            }

            return matched;
        }

        if (request.Inclusions is { Count: > 0 })
        {
            return request.Inclusions.Any(inc => MatchesFilter(pkg, meta, yaml, tool, cachedInspected, inc));
        }

        return true;
    }

    private static bool MatchesFilter(
        NuGetPackageConfig pkg,
        FeedPackageMetadata? meta,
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
            "packagename" => [pkg.PackageName, yaml?.PackageName, meta?.PackageName, pkg.PackageIdentifier],
            "moniker" => [pkg.Moniker ?? yaml?.Moniker],
            "tag" => (pkg.Tags ?? Enumerable.Empty<string?>()).Concat(yaml?.Tags ?? Enumerable.Empty<string?>()).Concat(meta?.Tags ?? Enumerable.Empty<string?>()),
            "command" => pkg.Installers.SelectMany(i => i.Commands ?? [])
                .Concat(yaml?.Installers.SelectMany(i => i.Commands ?? []) ?? [])
                .Concat(tool?.CommandNames ?? Enumerable.Empty<string?>())
                .Concat(cachedInspected.SelectMany(m => m.NestedInstallerFiles ?? []).Select(f => f.PortableCommandAlias)),
            _ => [pkg.PackageIdentifier, pkg.PackageName ?? yaml?.PackageName ?? meta?.PackageName, pkg.Publisher ?? yaml?.Publisher ?? meta?.Publisher],
        };

        return values.Any(v => v is not null && MatchesText(v, keyword, matchType));
    }

    private static bool MatchesAnyField(
        NuGetPackageConfig pkg,
        FeedPackageMetadata? meta,
        ParsedWinGetYamlManifest? yaml,
        DotnetToolPackageAnalysis? tool,
        IReadOnlyList<InspectedArtifactMetadata> cachedInspected,
        string keyword,
        string? matchType)
    {
        IEnumerable<string?> candidates =
        [
            pkg.PackageIdentifier,
            pkg.PackageName ?? yaml?.PackageName ?? meta?.PackageName,
            pkg.Publisher ?? yaml?.Publisher ?? meta?.Publisher,
            pkg.Moniker ?? yaml?.Moniker,
            pkg.ShortDescription ?? yaml?.ShortDescription ?? meta?.ShortDescription,
        ];

        candidates = candidates
            .Concat(pkg.Tags ?? yaml?.Tags ?? meta?.Tags ?? Enumerable.Empty<string?>())
            .Concat(tool?.CommandNames ?? Enumerable.Empty<string?>())
            .Concat(pkg.Installers.SelectMany(i => i.Commands ?? []))
            .Concat(cachedInspected.SelectMany(m => m.NestedInstallerFiles ?? []).Select(n => n.PortableCommandAlias));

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

    private static ParsedWinGetYamlManifest? LoadLocalYamlIfConfigured(NuGetPackageConfig pkg)
        => string.IsNullOrWhiteSpace(pkg.YamlManifestPath) ? null : WinGetYamlManifestLoader.LoadFromPath(pkg.YamlManifestPath);

    private static string BuildDiscoveredPackageIdentifier(string? prefix, string rawId)
    {
        string sanitized = Regex.Replace(rawId.Trim(), @"[^A-Za-z0-9._-]+", ".");
        sanitized = Regex.Replace(sanitized, @"\.{2,}", ".").Trim('.');
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = "NuGetPackage";
        }

        return string.IsNullOrWhiteSpace(prefix) ? sanitized : $"{prefix.TrimEnd('.')}.{sanitized}";
    }

    private static FeedArchiveFileEntry? MatchSingleFile(IReadOnlyList<FeedArchiveFileEntry> files, string? filePath, string? filePattern)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            string target = filePath.Replace('\\', '/');
            if (!target.StartsWith('/')) target = "/" + target;
            return files.FirstOrDefault(f => string.Equals(f.Path, target, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filePattern))
        {
            string pattern = filePattern.Replace('\\', '/').TrimStart('/');
            if (pattern.StartsWith("**/", StringComparison.Ordinal)) pattern = pattern[3..];
            return files.FirstOrDefault(f =>
                FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(f.Path))
                || FileSystemName.MatchesSimpleExpression(pattern, f.Path.TrimStart('/')));
        }

        return null;
    }

    private static string NormalizeFolderPrefix(string folderPath)
    {
        string normalized = folderPath.Replace('\\', '/').Trim('/');
        return normalized.Length == 0 ? "/" : "/" + normalized + "/";
    }

    private sealed record NuGetCatalogEntry(NuGetPackageConfig Package);
    private sealed record SearchListBox(IReadOnlyList<NuGetPackageSummary> Value);
    private sealed record VersionsBox(IReadOnlyList<NuGetPackageVersionInfo> Value);
    private sealed record MetaBox(FeedPackageMetadata? Value);
    private sealed record FilesBox(IReadOnlyList<FeedArchiveFileEntry> Value);
    private sealed record ToolBox(DotnetToolPackageAnalysis Value);
    private sealed record YamlBox(ParsedWinGetYamlManifest? Value);
}
