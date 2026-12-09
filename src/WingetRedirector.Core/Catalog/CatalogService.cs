using System.IO.Enumeration;
using System.Text.RegularExpressions;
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
        CancellationToken cancellationToken = default);

    Task<ArtifactDownloadPlan?> PrepareArtifactDownloadAsync(
        string packageIdentifier,
        int buildId,
        string installerKey,
        CancellationToken cancellationToken = default);
}

internal sealed class CatalogService(
    IOptionsMonitor<RedirectorOptions> optionsMonitor,
    IAdoArtifactClient adoClient,
    IMetadataCache metadataCache,
    CompositeInstallerInspector inspector) : ICatalogService
{
    private static readonly IReadOnlyList<string> SupportedContractVersions = ["1.4.0", "1.6.0", "1.10.0"];
    private static readonly IReadOnlyList<string> UnsupportedQueryParams = ["Channel", "Market"];

    public InformationResponseData GetInformation()
    {
        RedirectorOptions opts = optionsMonitor.CurrentValue;
        return new InformationResponseData
        {
            SourceIdentifier = opts.SourceIdentifier,
            ServerSupportedVersions = SupportedContractVersions,
            UnsupportedQueryParameters = UnsupportedQueryParams,
            Authentication = new SourceAuthenticationDto { AuthenticationType = "none" },
        };
    }

    public async Task<ManifestSearchResultDto> SearchAsync(
        ManifestSearchRequestDto request,
        CancellationToken cancellationToken = default)
    {
        RedirectorOptions opts = optionsMonitor.CurrentValue;
        List<ManifestSearchResponseItemDto> matches = [];
        int maxResults = request.MaximumResults is > 0 ? request.MaximumResults.Value : int.MaxValue;

        foreach (PackageMappingConfig pkg in opts.Packages)
        {
            if (matches.Count >= maxResults)
            {
                break;
            }

            AdoOrgContext org = ResolveOrg(opts, pkg);
            ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
            IReadOnlyList<InspectedArtifactMetadata> cachedInspected = metadataCache
                .GetInspectedForPipeline(org.OrganizationUrl, pkg.Project, pkg.DefinitionId);

            if (!MatchesSearchCriteria(pkg, localYaml, cachedInspected, request))
            {
                continue;
            }

            int top = Math.Max(1, pkg.BuildsCount ?? opts.BuildsPerPackage);
            string buildsKey = $"builds|{org.OrganizationUrl}|{pkg.Project}|{pkg.DefinitionId}|{pkg.Branch ?? ""}|{top}";

            IReadOnlyList<AdoBuildInfo> builds = await metadataCache.GetOrFetchBuildsAsync(
                buildsKey,
                ct => adoClient.GetSucceededBuildsAsync(org, pkg.Project, pkg.DefinitionId, pkg.Branch, top, ct),
                cancellationToken).ConfigureAwait(false);

            if (builds.Count == 0)
            {
                continue;
            }

            List<ManifestSearchVersionDto> versionDtos = [];
            foreach (AdoBuildInfo build in builds)
            {
                (string version, List<InspectedArtifactMetadata> inspectedList) =
                    await ResolveBuildVersionAndCachedMetadataAsync(org, pkg, build, localYaml, forceInspectForVersion: pkg.VersionSource == VersionSourceMode.PackageMetadata, cancellationToken)
                    .ConfigureAwait(false);

                List<string> pfns = CollectDistinct(
                    pkg.Installers.Select(i => i.PackageFamilyName)
                        .Concat(inspectedList.Select(m => m.PackageFamilyName)));
                List<string> productCodes = CollectDistinct(
                    pkg.Installers.Select(i => i.ProductCode)
                        .Concat(inspectedList.Select(m => m.ProductCode)));
                List<string> upgradeCodes = CollectDistinct(
                    pkg.Installers.Select(i => i.UpgradeCode)
                        .Concat(inspectedList.Select(m => m.UpgradeCode)));
                List<string> arpVersions = CollectDistinct(
                    pkg.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.DisplayVersion)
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

            string? firstCachedName = cachedInspected.Select(m => m.PackageName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            string? firstCachedPublisher = cachedInspected.Select(m => m.Publisher).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

            matches.Add(new ManifestSearchResponseItemDto
            {
                PackageIdentifier = pkg.PackageIdentifier,
                PackageName = pkg.PackageName ?? localYaml?.PackageName ?? firstCachedName ?? pkg.PackageIdentifier,
                Publisher = pkg.Publisher ?? localYaml?.Publisher ?? firstCachedPublisher ?? "Unknown",
                Versions = versionDtos,
            });
        }

        return new ManifestSearchResultDto
        {
            Data = matches,
        };
    }

    public async Task<ManifestSingleResponseDto?> GetManifestAsync(
        string packageIdentifier,
        string? version,
        string? channel,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        RedirectorOptions opts = optionsMonitor.CurrentValue;
        PackageMappingConfig? pkg = opts.Packages.FirstOrDefault(p =>
            string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));

        if (pkg is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(channel) && !string.Equals(pkg.Channel, channel, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        AdoOrgContext org = ResolveOrg(opts, pkg);
        int top = Math.Max(1, pkg.BuildsCount ?? opts.BuildsPerPackage);
        string buildsKey = $"builds|{org.OrganizationUrl}|{pkg.Project}|{pkg.DefinitionId}|{pkg.Branch ?? ""}|{top}";

        IReadOnlyList<AdoBuildInfo> builds = await metadataCache.GetOrFetchBuildsAsync(
            buildsKey,
            ct => adoClient.GetSucceededBuildsAsync(org, pkg.Project, pkg.DefinitionId, pkg.Branch, top, ct),
            cancellationToken).ConfigureAwait(false);

        if (builds.Count == 0)
        {
            return null;
        }

        ParsedWinGetYamlManifest? localYaml = LoadLocalYamlIfConfigured(pkg);
        List<PackageVersionDto> versions = [];

        foreach (AdoBuildInfo build in builds)
        {
            if (!string.IsNullOrWhiteSpace(version) && pkg.VersionSource != VersionSourceMode.PackageMetadata)
            {
                string candidateVersion = ResolveVersionString(pkg, build, localYaml, []);
                if (!string.Equals(candidateVersion, version, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            ParsedWinGetYamlManifest? effectiveYaml = localYaml ?? await TryLoadArtifactYamlAsync(org, pkg, build, cancellationToken).ConfigureAwait(false);
            List<ResolvedInstallerEntry> resolvedInstallers = await ResolveAndInspectInstallersAsync(org, pkg, build, effectiveYaml, cancellationToken).ConfigureAwait(false);

            if (resolvedInstallers.Count == 0)
            {
                continue;
            }

            string resolvedVersion = ResolveVersionString(pkg, build, effectiveYaml, resolvedInstallers.Select(r => r.Inspected));
            if (!string.IsNullOrWhiteSpace(version) && !string.Equals(resolvedVersion, version, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            List<InstallerDto> installerDtos = resolvedInstallers
                .Select((entry, idx) => BuildInstallerDto(pkg, build, idx, entry, baseUrl))
                .ToList();

            string? firstName = resolvedInstallers.Select(r => r.Inspected.PackageName).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            string? firstPublisher = resolvedInstallers.Select(r => r.Inspected.Publisher).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

            versions.Add(new PackageVersionDto
            {
                PackageVersion = resolvedVersion,
                Channel = null,
                DefaultLocale = new DefaultLocaleDto
                {
                    PackageLocale = pkg.PackageLocale,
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

        if (versions.Count == 0)
        {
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

    public async Task<ArtifactDownloadPlan?> PrepareArtifactDownloadAsync(
        string packageIdentifier,
        int buildId,
        string installerKey,
        CancellationToken cancellationToken = default)
    {
        if (!int.TryParse(installerKey, out int installerIndex) || installerIndex < 0)
        {
            return null;
        }

        RedirectorOptions opts = optionsMonitor.CurrentValue;
        PackageMappingConfig? pkg = opts.Packages.FirstOrDefault(p =>
            string.Equals(p.PackageIdentifier, packageIdentifier, StringComparison.OrdinalIgnoreCase));
        if (pkg is null)
        {
            return null;
        }

        AdoOrgContext org = ResolveOrg(opts, pkg);
        int top = Math.Max(1, pkg.BuildsCount ?? opts.BuildsPerPackage);
        string buildsKey = $"builds|{org.OrganizationUrl}|{pkg.Project}|{pkg.DefinitionId}|{pkg.Branch ?? ""}|{top}";

        IReadOnlyList<AdoBuildInfo> builds = await metadataCache.GetOrFetchBuildsAsync(
            buildsKey,
            ct => adoClient.GetSucceededBuildsAsync(org, pkg.Project, pkg.DefinitionId, pkg.Branch, top, ct),
            cancellationToken).ConfigureAwait(false);

        AdoBuildInfo? build = builds.FirstOrDefault(b => b.Id == buildId);
        if (build is null)
        {
            return null;
        }

        List<ResolvedInstallerTarget> targets = await ResolveInstallerTargetsAsync(org, pkg, build, cancellationToken).ConfigureAwait(false);
        if (installerIndex >= targets.Count)
        {
            return null;
        }

        ResolvedInstallerTarget target = targets[installerIndex];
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

    private async Task<(string Version, List<InspectedArtifactMetadata> Inspected)> ResolveBuildVersionAndCachedMetadataAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ParsedWinGetYamlManifest? localYaml,
        bool forceInspectForVersion,
        CancellationToken cancellationToken)
    {
        List<InspectedArtifactMetadata> inspected = [];
        if (forceInspectForVersion)
        {
            List<ResolvedInstallerEntry> resolved = await ResolveAndInspectInstallersAsync(org, pkg, build, localYaml, cancellationToken).ConfigureAwait(false);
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

        string version = ResolveVersionString(pkg, build, localYaml, inspected);
        return (version, inspected);
    }

    private async Task<List<ResolvedInstallerEntry>> ResolveAndInspectInstallersAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        ParsedWinGetYamlManifest? yaml,
        CancellationToken cancellationToken)
    {
        List<ResolvedInstallerTarget> targets = await ResolveInstallerTargetsAsync(org, pkg, build, cancellationToken).ConfigureAwait(false);
        List<ResolvedInstallerEntry> results = [];

        foreach (ResolvedInstallerTarget target in targets)
        {
            string cacheKey = BuildInspectionCacheKey(org, pkg, build.Id, target.Mapping);
            InspectedArtifactMetadata inspected = await metadataCache.GetOrComputeInspectedMetadataAsync(
                cacheKey,
                ct => InspectTargetAsync(org, pkg, build, target, ct),
                cancellationToken).ConfigureAwait(false);

            YamlInstallerTemplate? yamlInstaller = MatchYamlInstaller(yaml, target.Mapping, inspected);
            results.Add(new ResolvedInstallerEntry(target.Mapping, target.Files[0], inspected, yamlInstaller));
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
        CancellationToken cancellationToken)
    {
        List<ResolvedInstallerTarget> targets = [];
        foreach (InstallerMappingConfig mapping in pkg.Installers)
        {
            string artifactKey = $"artifact|{org.OrganizationUrl}|{pkg.Project}|{build.Id}|{mapping.ArtifactName}";
            AdoArtifactDescriptor? artifact = await metadataCache.GetOrCreateArtifactMetadataAsync(
                artifactKey,
                async ct => await adoClient.GetArtifactAsync(org, pkg.Project, build.Id, mapping.ArtifactName, ct).ConfigureAwait(false)
                    ?? new AdoArtifactDescriptor(string.Empty, null, null, null),
                cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrEmpty(artifact.Name))
            {
                continue;
            }

            string filesKey = $"files|{org.OrganizationUrl}|{pkg.Project}|{build.Id}|{mapping.ArtifactName}";
            IReadOnlyList<AdoArtifactFileEntry> files = await metadataCache.GetOrListArtifactFilesAsync(
                filesKey,
                ct => adoClient.ListArtifactFilesAsync(org, pkg.Project, build.Id, artifact, ct),
                cancellationToken).ConfigureAwait(false);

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
                    targets.Add(new ResolvedInstallerTarget(mapping, artifact, folderFiles, IsFolderZip: true));
                }
                continue;
            }

            AdoArtifactFileEntry? matchedFile = null;
            if (!string.IsNullOrWhiteSpace(mapping.FilePath))
            {
                string targetPath = mapping.FilePath.Replace('\\', '/');
                if (!targetPath.StartsWith('/'))
                {
                    targetPath = "/" + targetPath;
                }

                matchedFile = files.FirstOrDefault(f => string.Equals(f.Path, targetPath, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrWhiteSpace(mapping.FilePattern))
            {
                string pattern = mapping.FilePattern.Replace('\\', '/').TrimStart('/');
                if (pattern.StartsWith("**/", StringComparison.Ordinal))
                {
                    pattern = pattern[3..];
                }

                matchedFile = files.FirstOrDefault(f =>
                    FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(f.Path))
                    || FileSystemName.MatchesSimpleExpression(pattern, f.Path.TrimStart('/')));
            }

            if (matchedFile is not null)
            {
                targets.Add(new ResolvedInstallerTarget(mapping, artifact, [matchedFile], IsFolderZip: false));
            }
        }

        return targets;
    }

    private async Task<ParsedWinGetYamlManifest?> TryLoadArtifactYamlAsync(
        AdoOrgContext org,
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pkg.ArtifactYamlPath))
        {
            return null;
        }

        string key = $"artifact-yaml|{org.OrganizationUrl}|{pkg.Project}|{build.Id}|{pkg.ArtifactYamlPath}";
        return await metadataCache.GetOrCreateArtifactMetadataAsync(key, async ct =>
        {
            foreach (string artifactName in pkg.Installers.Select(i => i.ArtifactName).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                AdoArtifactDescriptor? artifact = await adoClient.GetArtifactAsync(org, pkg.Project, build.Id, artifactName, ct).ConfigureAwait(false);
                if (artifact is null)
                {
                    continue;
                }

                IReadOnlyList<AdoArtifactFileEntry> files = await adoClient.ListArtifactFilesAsync(org, pkg.Project, build.Id, artifact, ct).ConfigureAwait(false);
                string pattern = pkg.ArtifactYamlPath.Replace('\\', '/').TrimStart('/');
                if (pattern.StartsWith("**/", StringComparison.Ordinal))
                {
                    pattern = pattern[3..];
                }

                AdoArtifactFileEntry? yamlFile = files.FirstOrDefault(f =>
                    string.Equals(f.Path.TrimStart('/'), pattern, StringComparison.OrdinalIgnoreCase)
                    || FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(f.Path))
                    || FileSystemName.MatchesSimpleExpression(pattern, f.Path.TrimStart('/')));

                if (yamlFile is null)
                {
                    continue;
                }

                await using AdoFileStreamResult stream = await adoClient.OpenArtifactFileStreamAsync(org, pkg.Project, build.Id, artifact, yamlFile, ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream.Stream);
                string text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                return WinGetYamlManifestLoader.ParseYaml(text);
            }

            return new ParsedWinGetYamlManifest();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static ParsedWinGetYamlManifest? LoadLocalYamlIfConfigured(PackageMappingConfig pkg)
        => string.IsNullOrWhiteSpace(pkg.YamlManifestPath)
            ? null
            : WinGetYamlManifestLoader.LoadFromPath(pkg.YamlManifestPath);

    private static InstallerDto BuildInstallerDto(
        PackageMappingConfig pkg,
        AdoBuildInfo build,
        int installerIndex,
        ResolvedInstallerEntry entry,
        string baseUrl)
    {
        InstallerMappingConfig cfg = entry.Mapping;
        InspectedArtifactMetadata inspected = entry.Inspected;
        YamlInstallerTemplate? yaml = entry.Yaml;

        string installerType = cfg.InstallerType ?? yaml?.InstallerType ?? inspected.InstallerType ?? InferInstallerType(entry.PrimaryFile.Path);
        string architecture = cfg.Architecture ?? yaml?.Architecture ?? inspected.Architecture ?? "neutral";
        string url = $"{baseUrl.TrimEnd('/')}/artifacts/{Uri.EscapeDataString(pkg.PackageIdentifier)}/{build.Id}/{installerIndex}";

        return new InstallerDto
        {
            InstallerIdentifier = $"{architecture}-{installerType}-{installerIndex}",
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
            string? metaVer = inspected.Select(i => i.PackageVersion).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
                ?? yaml?.PackageVersion;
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

    private static YamlInstallerTemplate? MatchYamlInstaller(
        ParsedWinGetYamlManifest? yaml,
        InstallerMappingConfig mapping,
        InspectedArtifactMetadata inspected)
    {
        if (yaml?.Installers is not { Count: > 0 })
        {
            return null;
        }

        string targetArch = mapping.Architecture ?? inspected.Architecture ?? string.Empty;
        string targetType = mapping.InstallerType ?? inspected.InstallerType ?? string.Empty;

        return yaml.Installers.FirstOrDefault(y =>
            (string.IsNullOrEmpty(targetArch) || string.Equals(y.Architecture, targetArch, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(targetType) || string.Equals(y.InstallerType, targetType, StringComparison.OrdinalIgnoreCase)))
            ?? yaml.Installers[0];
    }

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
        _ => "exe",
    };

    private static string BuildInspectionCacheKey(AdoOrgContext org, PackageMappingConfig pkg, int buildId, InstallerMappingConfig mapping)
    {
        string target = !string.IsNullOrWhiteSpace(mapping.FolderPath)
            ? $"folder:{mapping.FolderPath}:{mapping.FolderFilePattern}"
            : mapping.FilePath ?? mapping.FilePattern ?? "*";
        return $"inspect|{org.OrganizationUrl}|{pkg.Project}|{pkg.DefinitionId}|{buildId}|{mapping.ArtifactName}|{target}";
    }

    private static string NormalizeFolderPrefix(string folderPath)
    {
        string normalized = folderPath.Replace('\\', '/').Trim('/');
        return "/" + normalized + "/";
    }

    private static AdoOrgContext ResolveOrg(RedirectorOptions opts, PackageMappingConfig pkg)
        => new(pkg.Organization ?? opts.DefaultOrganization, pkg.TenantId ?? opts.DefaultTenantId);

    private static List<string> CollectDistinct(IEnumerable<string?> values)
        => values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private sealed record ResolvedInstallerTarget(
        InstallerMappingConfig Mapping,
        AdoArtifactDescriptor Artifact,
        List<AdoArtifactFileEntry> Files,
        bool IsFolderZip);

    private sealed record ResolvedInstallerEntry(
        InstallerMappingConfig Mapping,
        AdoArtifactFileEntry PrimaryFile,
        InspectedArtifactMetadata Inspected,
        YamlInstallerTemplate? Yaml);
}
