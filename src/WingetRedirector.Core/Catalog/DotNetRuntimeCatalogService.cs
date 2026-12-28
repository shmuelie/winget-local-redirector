using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.GitHub;
using WingetRedirector.Core.Models;
using WingetRedirector.Core.NuGet;

namespace WingetRedirector.Core.Catalog;

internal sealed partial class DotNetRuntimeCatalogService : IDisposable
{
    internal const string WinGetPkgsApiBase = "https://api.github.com/repos/microsoft/winget-pkgs/contents/manifests/m/Microsoft/DotNet";
    internal const string WinGetPkgsRawBase = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/m/Microsoft/DotNet";
    internal const string DotNetReleasesIndexUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json";

    private readonly IMetadataCache _metadataCache;
    private readonly IGitHubTokenProvider _gitHubTokenProvider;
    private readonly ILogger<DotNetRuntimeCatalogService> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHandler;
    private readonly HttpMessageHandler? _handler;

    [GeneratedRegex(@"^Microsoft\.DotNet\.(?<kind>Runtime|DesktopRuntime|AspNetCore)\.(?<channel>\d+|\d+_\d+|Preview)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RuntimePackageIdRegex();

    [GeneratedRegex(@"^(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?(?:-(?<pre>.+))?$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionOrderRegex();

    public DotNetRuntimeCatalogService(
        IMetadataCache metadataCache,
        IGitHubTokenProvider gitHubTokenProvider,
        ILogger<DotNetRuntimeCatalogService> logger,
        HttpMessageHandler? httpMessageHandler = null)
    {
        _metadataCache = metadataCache;
        _gitHubTokenProvider = gitHubTokenProvider;
        _logger = logger;
        if (httpMessageHandler is null)
        {
            _handler = new HttpClientHandler { AllowAutoRedirect = true };
            _httpClient = new HttpClient(_handler, disposeHandler: false);
            _ownsHandler = true;
        }
        else
        {
            _httpClient = new HttpClient(httpMessageHandler, disposeHandler: false);
            _ownsHandler = false;
        }

        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("WinGetLocalRedirector/1.0");
    }

    public static bool TryParseRuntimePackageId(string packageIdentifier, out string canonicalId, out string kind, out string channel)
    {
        canonicalId = string.Empty;
        kind = string.Empty;
        channel = string.Empty;
        if (string.IsNullOrWhiteSpace(packageIdentifier))
        {
            return false;
        }

        Match m = RuntimePackageIdRegex().Match(packageIdentifier.Trim());
        if (!m.Success)
        {
            return false;
        }

        kind = m.Groups["kind"].Value.ToLowerInvariant() switch
        {
            "runtime" => "Runtime",
            "desktopruntime" => "DesktopRuntime",
            "aspnetcore" => "AspNetCore",
            _ => m.Groups["kind"].Value,
        };

        string rawChannel = m.Groups["channel"].Value;
        channel = rawChannel.Equals("preview", StringComparison.OrdinalIgnoreCase) ? "Preview" : rawChannel;
        canonicalId = $"Microsoft.DotNet.{kind}.{channel}";
        return true;
    }

    public async Task<List<ManifestSearchResponseItemDto>> SearchAsync(
        ManifestSearchRequestDto request,
        CancellationToken cancellationToken)
    {
        // Only respond to explicit PackageIdentifier lookups (matching WinGet's DependencyNodeProcessor) so broad searches stay clean.
        HashSet<string> requestedIds = new(StringComparer.OrdinalIgnoreCase);

        if (request.Filters is { Count: > 0 })
        {
            foreach (SearchRequestPackageMatchFilterDto filter in request.Filters)
            {
                if (string.Equals(filter.PackageMatchField, "PackageIdentifier", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(filter.RequestMatch?.KeyWord)
                    && TryParseRuntimePackageId(filter.RequestMatch.KeyWord, out string canonical, out _, out _))
                {
                    requestedIds.Add(canonical);
                }
            }
        }

        if (requestedIds.Count == 0
            && request.Query is { KeyWord: { Length: > 0 } kw }
            && TryParseRuntimePackageId(kw, out string queryCanonical, out _, out _))
        {
            requestedIds.Add(queryCanonical);
        }

        List<ManifestSearchResponseItemDto> results = [];
        foreach (string id in requestedIds)
        {
            ManifestSingleResponseDto? manifest = await GetManifestAsync(id, versionFilter: null, cancellationToken)
                .ConfigureAwait(false);
            if (manifest?.Data is not { Versions.Count: > 0 } data)
            {
                continue;
            }

            List<ManifestSearchVersionDto> versions = data.Versions.Select(v =>
            {
                List<string> productCodes = v.Installers
                    .Select(i => i.ProductCode)
                    .Concat(v.Installers.SelectMany(i => i.AppsAndFeaturesEntries ?? []).Select(e => e.ProductCode))
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                List<string> upgradeCodes = v.Installers
                    .SelectMany(i => i.AppsAndFeaturesEntries ?? [])
                    .Select(e => e.UpgradeCode)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                List<string> arpVersions = v.Installers
                    .SelectMany(i => i.AppsAndFeaturesEntries ?? [])
                    .Select(e => e.DisplayVersion)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return new ManifestSearchVersionDto
                {
                    PackageVersion = v.PackageVersion,
                    Channel = null,
                    ProductCodes = productCodes.Count > 0 ? productCodes : null,
                    UpgradeCodes = upgradeCodes.Count > 0 ? upgradeCodes : null,
                    AppsAndFeaturesEntryVersions = arpVersions.Count > 0 ? arpVersions : null,
                };
            }).ToList();

            DefaultLocaleDto loc = data.Versions[0].DefaultLocale;
            results.Add(new ManifestSearchResponseItemDto
            {
                PackageIdentifier = data.PackageIdentifier,
                PackageName = loc.PackageName,
                Publisher = loc.Publisher,
                Versions = versions,
            });
        }

        return results;
    }

    public async Task<ManifestSingleResponseDto?> GetManifestAsync(
        string packageIdentifier,
        string? versionFilter,
        CancellationToken cancellationToken)
    {
        if (!TryParseRuntimePackageId(packageIdentifier, out string canonicalId, out string kind, out string channel))
        {
            return null;
        }

        string cacheKey = $"dotnet-runtime-manifest|{canonicalId}|{versionFilter ?? ""}";
        ManifestBox box = await _metadataCache.GetOrCreateArtifactMetadataAsync(
            cacheKey,
            async ct =>
            {
                ManifestSingleResponseDto? primary = await TryFetchFromWinGetPkgsAsync(canonicalId, kind, channel, versionFilter, ct)
                    .ConfigureAwait(false);
                if (primary is not null)
                {
                    return new ManifestBox(primary);
                }

                ManifestSingleResponseDto? fallback = await TryFetchFromDotNetReleasesAsync(canonicalId, kind, channel, versionFilter, ct)
                    .ConfigureAwait(false);
                return new ManifestBox(fallback);
            },
            cancellationToken).ConfigureAwait(false);

        return box.Value;
    }

    private async Task<ManifestSingleResponseDto?> TryFetchFromWinGetPkgsAsync(
        string canonicalId,
        string kind,
        string channel,
        string? versionFilter,
        CancellationToken cancellationToken)
    {
        try
        {
            string? selectedVersion = versionFilter;
            if (string.IsNullOrWhiteSpace(selectedVersion))
            {
                string dirUrl = $"{WinGetPkgsApiBase}/{kind}/{channel}";
                using var req = new HttpRequestMessage(HttpMethod.Get, dirUrl);
                req.Headers.Accept.ParseAdd("application/vnd.github+json");
                string? token = await _gitHubTokenProvider
                    .GetTokenAsync("https://api.github.com/", null, useGhCliAuth: true, forceRefresh: false, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                using HttpResponseMessage resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogDebug("winget-pkgs directory lookup for {Id} returned {StatusCode}; will try release-metadata fallback.", canonicalId, (int)resp.StatusCode);
                    return null;
                }

                string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                List<GitHubContentItemDto>? items = JsonSerializer.Deserialize(json, NuGetJsonContext.Default.ListGitHubContentItemDto);
                selectedVersion = items?
                    .Where(i => string.Equals(i.Type, "dir", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(i.Name))
                    .Select(i => i.Name!.Trim())
                    .OrderByDescending(ParseVersionRank)
                    .ThenByDescending(v => v, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                if (string.IsNullOrWhiteSpace(selectedVersion))
                {
                    return null;
                }
            }

            string rawDir = $"{WinGetPkgsRawBase}/{kind}/{channel}/{Uri.EscapeDataString(selectedVersion)}";
            List<(string FileName, string Content)> files = [];
            foreach (string suffix in new[] { ".yaml", ".installer.yaml", ".locale.en-US.yaml" })
            {
                string fileName = $"{canonicalId}{suffix}";
                using HttpResponseMessage fileResp = await _httpClient
                    .GetAsync($"{rawDir}/{Uri.EscapeDataString(fileName)}", HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                if (fileResp.StatusCode == HttpStatusCode.NotFound && suffix == ".yaml")
                {
                    continue;
                }

                if (!fileResp.IsSuccessStatusCode)
                {
                    _logger.LogDebug("winget-pkgs manifest file {File} returned {StatusCode}.", fileName, (int)fileResp.StatusCode);
                    return null;
                }

                files.Add((fileName, await fileResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)));
            }

            IReadOnlyList<ParsedWinGetYamlManifest> parsedList = WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage(files, _logger);
            ParsedWinGetYamlManifest? parsed = parsedList.FirstOrDefault();
            if (parsed is null || parsed.Installers.Count == 0)
            {
                return null;
            }

            List<InstallerDto> installers = [];
            foreach (YamlInstallerTemplate inst in parsed.Installers)
            {
                if (string.IsNullOrWhiteSpace(inst.InstallerUrl) || string.IsNullOrWhiteSpace(inst.InstallerSha256))
                {
                    continue;
                }

                string arch = inst.Architecture ?? "x64";
                string type = inst.InstallerType ?? "burn";
                installers.Add(new InstallerDto
                {
                    InstallerIdentifier = $"{arch}-{type}-{canonicalId}",
                    InstallerUrl = inst.InstallerUrl,
                    InstallerSha256 = inst.InstallerSha256.ToLowerInvariant(),
                    Architecture = arch,
                    InstallerType = type,
                    Scope = inst.Scope ?? "machine",
                    MinimumOSVersion = inst.MinimumOSVersion,
                    InstallerSwitches = inst.InstallerSwitches,
                    InstallerSuccessCodes = inst.InstallerSuccessCodes,
                    ExpectedReturnCodes = inst.ExpectedReturnCodes,
                    UpgradeBehavior = inst.UpgradeBehavior,
                    ProductCode = inst.ProductCode,
                    AppsAndFeaturesEntries = inst.AppsAndFeaturesEntries,
                });
            }

            if (installers.Count == 0)
            {
                return null;
            }

            return new ManifestSingleResponseDto
            {
                Data = new PackageManifestDto
                {
                    PackageIdentifier = canonicalId,
                    Versions =
                    [
                        new PackageVersionDto
                        {
                            PackageVersion = parsed.PackageVersion ?? selectedVersion,
                            Channel = null,
                            DefaultLocale = new DefaultLocaleDto
                            {
                                PackageLocale = parsed.PackageLocale ?? "en-US",
                                Publisher = parsed.Publisher ?? "Microsoft Corporation",
                                PublisherUrl = parsed.PublisherUrl ?? "https://www.microsoft.com/",
                                PackageName = parsed.PackageName ?? FormatDisplayTitle(kind, channel),
                                PackageUrl = parsed.PackageUrl ?? "https://dotnet.microsoft.com/",
                                License = parsed.License ?? "MIT",
                                LicenseUrl = parsed.LicenseUrl,
                                ShortDescription = parsed.ShortDescription ?? FormatDisplayTitle(kind, channel),
                                Description = parsed.Description,
                                Moniker = parsed.Moniker,
                                Tags = parsed.Tags,
                            },
                            Installers = installers,
                        },
                    ],
                },
                UnsupportedQueryParameters = ["Channel", "Market"],
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed fetching winget-pkgs manifest for {Id}; trying .NET release metadata fallback.", canonicalId);
            return null;
        }
    }

    private async Task<ManifestSingleResponseDto?> TryFetchFromDotNetReleasesAsync(
        string canonicalId,
        string kind,
        string channel,
        string? versionFilter,
        CancellationToken cancellationToken)
    {
        try
        {
            DotNetReleasesIndexDto? index = await GetReleasesIndexCachedAsync(cancellationToken).ConfigureAwait(false);
            if (index?.ReleasesIndex is not { Count: > 0 })
            {
                return null;
            }

            DotNetReleaseChannelDto? channelDto = SelectReleaseChannel(index.ReleasesIndex, channel);
            if (channelDto is null || string.IsNullOrWhiteSpace(channelDto.ReleasesJsonUrl))
            {
                return null;
            }

            DotNetChannelReleasesDto? channelReleases = await GetChannelReleasesCachedAsync(channelDto.ReleasesJsonUrl, cancellationToken)
                .ConfigureAwait(false);
            if (channelReleases?.Releases is not { Count: > 0 })
            {
                return null;
            }

            DotNetReleaseEntryDto? selectedRelease = null;
            DotNetReleaseProductDto? selectedProduct = null;
            foreach (DotNetReleaseEntryDto rel in channelReleases.Releases)
            {
                DotNetReleaseProductDto? prod = kind switch
                {
                    "Runtime" => rel.Runtime,
                    "DesktopRuntime" => rel.WindowsDesktop,
                    "AspNetCore" => rel.AspNetCoreRuntime,
                    _ => null,
                };

                if (prod is null || string.IsNullOrWhiteSpace(prod.Version) || prod.Files is not { Count: > 0 })
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(versionFilter)
                    && !string.Equals(prod.Version, versionFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                selectedRelease = rel;
                selectedProduct = prod;
                break;
            }

            if (selectedRelease is null || selectedProduct is null || string.IsNullOrWhiteSpace(selectedProduct.Version))
            {
                return null;
            }

            List<InstallerDto> installers = [];
            foreach ((string rid, string arch) in new[] { ("win-x64", "x64"), ("win-arm64", "arm64"), ("win-x86", "x86") })
            {
                DotNetReleaseFileDto? file = selectedProduct.Files!.FirstOrDefault(f =>
                    string.Equals(f.Rid, rid, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(f.Name)
                    && f.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    && !f.Name.Contains("hosting", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(f.Url));

                if (file is null || string.IsNullOrWhiteSpace(file.Url))
                {
                    continue;
                }

                string sha256 = await ComputeRemoteSha256CachedAsync(file.Url, cancellationToken).ConfigureAwait(false);
                string arpName = FormatArpDisplayName(kind, selectedProduct.Version, arch);
                installers.Add(new InstallerDto
                {
                    InstallerIdentifier = $"{arch}-burn-{canonicalId}",
                    InstallerUrl = file.Url,
                    InstallerSha256 = sha256,
                    Architecture = arch,
                    InstallerType = "burn",
                    Scope = "machine",
                    ReleaseDate = selectedRelease.ReleaseDate,
                    InstallerSwitches = new InstallerSwitchesDto
                    {
                        Silent = "/quiet",
                        SilentWithProgress = "/passive",
                        Custom = "/norestart",
                    },
                    AppsAndFeaturesEntries =
                    [
                        new AppsAndFeaturesEntryDto
                        {
                            DisplayName = arpName,
                            DisplayVersion = selectedProduct.Version,
                            Publisher = "Microsoft Corporation",
                        },
                    ],
                });
            }

            if (installers.Count == 0)
            {
                return null;
            }

            return new ManifestSingleResponseDto
            {
                Data = new PackageManifestDto
                {
                    PackageIdentifier = canonicalId,
                    Versions =
                    [
                        new PackageVersionDto
                        {
                            PackageVersion = selectedProduct.Version,
                            Channel = null,
                            DefaultLocale = new DefaultLocaleDto
                            {
                                PackageLocale = "en-US",
                                Publisher = "Microsoft Corporation",
                                PublisherUrl = "https://www.microsoft.com/",
                                PackageName = FormatDisplayTitle(kind, channel),
                                PackageUrl = "https://dotnet.microsoft.com/",
                                License = "MIT",
                                ShortDescription = FormatDisplayTitle(kind, channel),
                            },
                            Installers = installers,
                        },
                    ],
                },
                UnsupportedQueryParameters = ["Channel", "Market"],
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed fetching .NET release metadata fallback for {Id}.", canonicalId);
            return null;
        }
    }

    private async Task<DotNetReleasesIndexDto?> GetReleasesIndexCachedAsync(CancellationToken cancellationToken)
    {
        ReleasesIndexBox box = await _metadataCache.GetOrCreateArtifactMetadataAsync(
            "dotnet-releases-index",
            async ct =>
            {
                using HttpResponseMessage resp = await _httpClient
                    .GetAsync(DotNetReleasesIndexUrl, HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return new ReleasesIndexBox(null);
                }

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return new ReleasesIndexBox(JsonSerializer.Deserialize(json, NuGetJsonContext.Default.DotNetReleasesIndexDto));
            },
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private async Task<DotNetChannelReleasesDto?> GetChannelReleasesCachedAsync(string url, CancellationToken cancellationToken)
    {
        ChannelReleasesBox box = await _metadataCache.GetOrCreateArtifactMetadataAsync(
            $"dotnet-channel-releases|{url}",
            async ct =>
            {
                using HttpResponseMessage resp = await _httpClient
                    .GetAsync(url, HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return new ChannelReleasesBox(null);
                }

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return new ChannelReleasesBox(JsonSerializer.Deserialize(json, NuGetJsonContext.Default.DotNetChannelReleasesDto));
            },
            cancellationToken).ConfigureAwait(false);
        return box.Value;
    }

    private async Task<string> ComputeRemoteSha256CachedAsync(string installerUrl, CancellationToken cancellationToken)
    {
        Inspection.InspectedArtifactMetadata inspected = await _metadataCache.GetOrComputeInspectedMetadataAsync(
            $"dotnet-runtime-sha256|{installerUrl}",
            async ct =>
            {
                using HttpResponseMessage resp = await _httpClient
                    .GetAsync(installerUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
                return new Inspection.InspectedArtifactMetadata
                {
                    InstallerSha256 = Convert.ToHexStringLower(hash),
                    SizeBytes = resp.Content.Headers.ContentLength ?? 0,
                    InstallerType = "burn",
                };
            },
            cancellationToken).ConfigureAwait(false);
        return inspected.InstallerSha256;
    }

    private static DotNetReleaseChannelDto? SelectReleaseChannel(
        List<DotNetReleaseChannelDto> channels,
        string channel)
    {
        if (channel.Equals("Preview", StringComparison.OrdinalIgnoreCase))
        {
            return channels
                .Where(c => string.Equals(c.SupportPhase, "preview", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.SupportPhase, "go-live", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => ParseVersionRank(c.ChannelVersion ?? "0.0"))
                .FirstOrDefault();
        }

        string expectedChannelVersion = channel.Contains('_')
            ? channel.Replace('_', '.')
            : $"{channel}.0";
        return channels.FirstOrDefault(c =>
            string.Equals(c.ChannelVersion, expectedChannelVersion, StringComparison.OrdinalIgnoreCase));
    }

    private static string FormatDisplayTitle(string kind, string channel)
    {
        string verLabel = channel.Equals("Preview", StringComparison.OrdinalIgnoreCase)
            ? "Preview"
            : channel.Contains('_') ? channel.Replace('_', '.') : $"{channel}.0";
        return kind switch
        {
            "DesktopRuntime" => $"Microsoft .NET Windows Desktop Runtime {verLabel}",
            "AspNetCore" => $"Microsoft ASP.NET Core Runtime {verLabel}",
            _ => $"Microsoft .NET Runtime {verLabel}",
        };
    }

    private static string FormatArpDisplayName(string kind, string version, string arch)
        => kind switch
        {
            "DesktopRuntime" => $"Microsoft Windows Desktop Runtime - {version} ({arch})",
            "AspNetCore" => $"Microsoft ASP.NET Core {version} - Shared Framework ({arch})",
            _ => $"Microsoft .NET Runtime - {version} ({arch})",
        };

    private static (int Major, int Minor, int Patch, int IsStable) ParseVersionRank(string version)
    {
        Match m = VersionOrderRegex().Match(version.Trim());
        if (!m.Success)
        {
            return (0, 0, 0, 0);
        }

        return (
            int.Parse(m.Groups["major"].Value),
            int.Parse(m.Groups["minor"].Value),
            m.Groups["patch"].Success ? int.Parse(m.Groups["patch"].Value) : 0,
            m.Groups["pre"].Success ? 0 : 1);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        if (_ownsHandler)
        {
            _handler?.Dispose();
        }
    }

    private sealed record ManifestBox(ManifestSingleResponseDto? Value);
    private sealed record ReleasesIndexBox(DotNetReleasesIndexDto? Value);
    private sealed record ChannelReleasesBox(DotNetChannelReleasesDto? Value);
}
