using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Models;
using WingetRedirector.Server;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class FeedIntegrationTests
{
    [Fact]
    public async Task AdoFeedClient_Handles401Refresh_CrossHostSasRedirectDropBearer_AndNpmTarGz()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(FeedIntegrationTests).Assembly.Location);
        byte[] tgzBytes = CreateNpmTarGz(
            ("package/package.json", Encoding.UTF8.GetBytes("""{"name":"@contoso/cli","version":"1.2.3","description":"Contoso CLI tool","author":"Contoso Inc","license":"MIT","keywords":["cli"]}""")),
            ("package/bin/contoso.exe", exeBytes));

        var tokenProvider = new RotatingTokenProvider();
        bool externalSawAuth = false;
        int packagingCalls = 0;

        using var handler = new DelegatingStubHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.StartsWith("https://feeds.dev.azure.com/", StringComparison.OrdinalIgnoreCase))
            {
                packagingCalls++;
                if (req.Headers.Authorization?.Parameter == "stale-token")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string json = """
                    {
                      "count": 1,
                      "value": [
                        {
                          "name": "@contoso/cli",
                          "normalizedName": "@contoso/cli",
                          "protocolType": "Npm",
                          "versions": [
                            {
                              "version": "1.2.3",
                              "normalizedVersion": "1.2.3",
                              "isListed": true,
                              "publishDate": "2026-12-01T00:00:00Z",
                              "views": [{ "name": "Release" }]
                            },
                            {
                              "version": "1.2.4-beta.1",
                              "normalizedVersion": "1.2.4-beta.1",
                              "isListed": true,
                              "publishDate": "2026-12-02T00:00:00Z",
                              "views": [{ "name": "Local" }]
                            }
                          ]
                        }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.StartsWith("https://pkgs.dev.azure.com/contoso/_packaging/Tools@Release/npm/registry/%40contoso/cli", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("https://pkgs.dev.azure.com/contoso/_packaging/Tools%40Release/npm/registry/%40contoso/cli", StringComparison.OrdinalIgnoreCase))
            {
                string regJson = """
                    {
                      "name": "@contoso/cli",
                      "versions": {
                        "1.2.3": {
                          "name": "@contoso/cli",
                          "version": "1.2.3",
                          "description": "Contoso CLI tool",
                          "author": "Contoso Inc",
                          "license": "MIT",
                          "dist": {
                            "tarball": "https://pkgs.dev.azure.com/contoso/_packaging/Tools%40Release/npm/registry/%40contoso/cli/-/cli-1.2.3.tgz"
                          }
                        }
                      }
                    }
                    """;
                if (url.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.SeeOther);
                    redirect.Headers.Location = new Uri("https://vsblobprodcus.vsblob.vsassets.io/container/cli-1.2.3.tgz?sig=sas");
                    return redirect;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(regJson, Encoding.UTF8, "application/json"),
                };
            }

            if (req.RequestUri.Host.EndsWith(".vsassets.io", StringComparison.OrdinalIgnoreCase))
            {
                externalSawAuth = req.Headers.Authorization is not null;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(tgzBytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new AdoFeedClient(tokenProvider, NullLogger<AdoFeedClient>.Instance, handler);
        var org = new AdoOrgContext("https://dev.azure.com/contoso/", "contoso.com");

        CancellationToken ct = TestContext.Current.CancellationToken;
        IReadOnlyList<FeedPackageVersionInfo> versions = await client.GetPackageVersionsAsync(
            org,
            project: null,
            feed: "Tools@Release",
            feedPackageName: "@contoso/cli",
            protocol: FeedProtocol.Auto,
            includePrerelease: true,
            includeUnlisted: false,
            top: 5,
            ct);

        Assert.Equal(2, packagingCalls);
        Assert.Equal(1, tokenProvider.Invalidations);
        FeedPackageVersionInfo ver = Assert.Single(versions);
        Assert.Equal("1.2.3", ver.NormalizedVersion);
        Assert.Equal(FeedProtocol.Npm, ver.Protocol);

        FeedPackageMetadata? meta = await client.GetPackageMetadataAsync(org, null, "Tools@Release", ver, ct);
        Assert.NotNull(meta);
        Assert.Equal("Contoso Inc", meta!.Publisher);
        Assert.Equal("MIT", meta.License);

        IReadOnlyList<FeedArchiveFileEntry> files = await client.ListArchiveFilesAsync(org, null, "Tools@Release", ver, ct);
        Assert.False(externalSawAuth);
        Assert.Contains(files, f => f.Path == "/package/bin/contoso.exe");

        await using AdoFileStreamResult entryStream = await client.OpenArchiveEntryStreamAsync(org, null, "Tools@Release", ver, "/package/bin/contoso.exe", ct);
        using var ms = new MemoryStream();
        await entryStream.Stream.CopyToAsync(ms, ct);
        Assert.Equal(exeBytes, ms.ToArray());

        // Path traversal entries must be rejected.
        Assert.False(FeedArchiveHelper.TryNormalizeEntryPath("../../Windows/System32/evil.exe", out _));
    }

    [Fact]
    public async Task FeedPackages_NuGetSubZip_AndNpmTarGzToZip_ServeValidWinGetManifestsAndSignedDownloads()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(FeedIntegrationTests).Assembly.Location);
        string expectedExeSha = Convert.ToHexStringLower(SHA256.HashData(exeBytes));

        byte[] nupkgBytes = CreateZipBytes(
            ("MyTool.nuspec", Encoding.UTF8.GetBytes("""
                <?xml version="1.0"?>
                <package>
                  <metadata>
                    <id>Contoso.Tool</id>
                    <version>2.3.4</version>
                    <title>Contoso Tool</title>
                    <authors>Contoso Corp</authors>
                    <description>Diagnostic CLI from NuGet feed</description>
                    <tags>diag cli</tags>
                  </metadata>
                </package>
                """)),
            ("tools/x64/ContosoTool.exe", exeBytes),
            ("tools/x64/readme.txt", Encoding.UTF8.GetBytes("x64 docs")),
            ("tools/arm64/ContosoTool.exe", exeBytes));

        byte[] npmTgzBytes = CreateNpmTarGz(
            ("package/package.json", Encoding.UTF8.GetBytes("""{"name":"@contoso/npmtool","version":"3.0.0","description":"NPM CLI tool","author":"Contoso NPM","license":"MIT"}""")),
            ("package/bin/npmtool.exe", exeBytes));

        byte[] pureLibNupkgBytes = CreateZipBytes(
            ("PureLib.nuspec", Encoding.UTF8.GetBytes("""<package><metadata><id>Contoso.PureLib</id><version>1.0.0</version><authors>Lib</authors><description>Lib</description></metadata></package>""")),
            ("lib/net10.0/PureLib.dll", Encoding.UTF8.GetBytes("not-an-installer")));

        var fakeFeed = new FakeAdoFeedClient();
        fakeFeed.AddArchivePackage(
            project: "ToolsProj",
            feed: "Tools-feed",
            name: "Contoso.Tool",
            protocol: FeedProtocol.NuGet,
            version: "2.3.4",
            archiveKind: FeedArchiveKind.Zip,
            archiveBytes: nupkgBytes,
            metadata: new FeedPackageMetadata("Contoso Tool", "Contoso Corp", "Proprietary", null, null, "Diagnostic CLI from NuGet feed", null, ["diag", "cli"]));

        fakeFeed.AddArchivePackage(
            project: null,
            feed: "OrgFeed",
            name: "@contoso/npmtool",
            protocol: FeedProtocol.Npm,
            version: "3.0.0",
            archiveKind: FeedArchiveKind.TarGz,
            archiveBytes: npmTgzBytes,
            metadata: new FeedPackageMetadata("@contoso/npmtool", "Contoso NPM", "MIT", null, null, "NPM CLI tool", null, null));

        fakeFeed.AddArchivePackage(
            project: null,
            feed: "OrgFeed",
            name: "Contoso.PureLib",
            protocol: FeedProtocol.NuGet,
            version: "1.0.0",
            archiveKind: FeedArchiveKind.Zip,
            archiveBytes: pureLibNupkgBytes,
            metadata: new FeedPackageMetadata("PureLib", "Lib", null, null, null, "Library", null, null));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-feed-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoFeedClient>();
                builder.Services.AddSingleton<IAdoFeedClient>(fakeFeed);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.Feeds";
                    opts.MetadataCachePath = tempCachePath;
                    opts.CallerHeaderSecret = "feed-secret";
                    opts.Packages = [];
                    opts.PipelineSources = [];
                    opts.FeedPackages =
                    [
                        new FeedPackageConfig
                        {
                            PackageIdentifier = "Contoso.NuGetTool",
                            Project = "ToolsProj",
                            Feed = "Tools-feed",
                            FeedPackageName = "Contoso.Tool",
                            Moniker = "ctool",
                            Installers =
                            [
                                new FeedInstallerMappingConfig
                                {
                                    FolderPath = "/tools/x64",
                                    Architecture = "x64",
                                    InstallerType = "zip",
                                    NestedInstallerType = "portable",
                                    NestedInstallerFiles =
                                    [
                                        new NestedInstallerFileConfig
                                        {
                                            RelativeFilePath = "ContosoTool.exe",
                                            PortableCommandAlias = "ctool",
                                        },
                                    ],
                                },
                                new FeedInstallerMappingConfig
                                {
                                    FilePath = "/tools/arm64/ContosoTool.exe",
                                    Architecture = "arm64",
                                    InstallerType = "portable",
                                },
                            ],
                        },
                    ];
                    opts.FeedSources =
                    [
                        new FeedSourceConfig
                        {
                            Feed = "OrgFeed",
                            PackageIdentifierPrefix = "FeedAuto",
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");
            client.DefaultRequestHeaders.Add("Windows-Package-Manager", "feed-secret");

            // 1. /manifestSearch surfaces Contoso.NuGetTool + auto-discovered npm binary, skipping Contoso.PureLib
            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto { FetchAllManifests = true }, ct);
            Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
            ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.NotNull(searchResult);
            Assert.Equal(2, searchResult!.Data.Count);
            Assert.Contains(searchResult.Data, d => d.PackageIdentifier == "Contoso.NuGetTool");
            Assert.Contains(searchResult.Data, d => d.PackageIdentifier == "FeedAuto.contoso.npmtool");
            Assert.DoesNotContain(searchResult.Data, d => d.PackageIdentifier.Contains("PureLib", StringComparison.OrdinalIgnoreCase));

            // 2. /packageManifests for NuGet multi-installer (x64 folder sub-zip + arm64 single exe)
            ManifestSingleResponseDto? nugetManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.NuGetTool", ct);
            Assert.NotNull(nugetManifest?.Data);
            PackageVersionDto nugetVer = Assert.Single(nugetManifest!.Data!.Versions);
            Assert.Equal("2.3.4", nugetVer.PackageVersion);
            Assert.Equal("Contoso Corp", nugetVer.DefaultLocale.Publisher);
            Assert.Equal(2, nugetVer.Installers.Count);

            InstallerDto x64Zip = nugetVer.Installers.First(i => i.Architecture == "x64");
            Assert.Equal("zip", x64Zip.InstallerType);
            Assert.Contains("/feed-artifacts/Contoso.NuGetTool/2.3.4/", x64Zip.InstallerUrl);

            // Anonymous download (stock winget behavior) with HMAC signature succeeds and matches SHA256
            using HttpClient anonClient = app.GetTestClient();
            anonClient.BaseAddress = new Uri("https://localhost:50443/");
            byte[] downloadedZip = await anonClient.GetByteArrayAsync(x64Zip.InstallerUrl, ct);
            Assert.Equal(x64Zip.InstallerSha256, Convert.ToHexStringLower(SHA256.HashData(downloadedZip)));

            // Unsigned request is rejected
            HttpResponseMessage unauth = await anonClient.GetAsync(x64Zip.InstallerUrl.Split('?')[0], ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // arm64 single extracted exe matches exact exe SHA256
            InstallerDto arm64Exe = nugetVer.Installers.First(i => i.Architecture == "arm64");
            Assert.Equal(expectedExeSha, arm64Exe.InstallerSha256);
            byte[] downloadedExe = await anonClient.GetByteArrayAsync(arm64Exe.InstallerUrl, ct);
            Assert.Equal(expectedExeSha, Convert.ToHexStringLower(SHA256.HashData(downloadedExe)));

            // 3. Auto-discovered npm .tgz -> deterministic .zip download matches SHA256
            ManifestSingleResponseDto? npmManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/FeedAuto.contoso.npmtool", ct);
            Assert.NotNull(npmManifest?.Data);
            InstallerDto npmZip = Assert.Single(npmManifest!.Data!.Versions[0].Installers);
            Assert.Equal("zip", npmZip.InstallerType);
            Assert.Equal("exe", npmZip.NestedInstallerType);
            Assert.Equal("bin/npmtool.exe", npmZip.NestedInstallerFiles![0].RelativeFilePath);

            byte[] downloadedNpmZip = await anonClient.GetByteArrayAsync(npmZip.InstallerUrl, ct);
            Assert.Equal(npmZip.InstallerSha256, Convert.ToHexStringLower(SHA256.HashData(downloadedNpmZip)));

            await app.StopAsync(ct);
        }
        finally
        {
            if (File.Exists(tempCachePath))
            {
                File.Delete(tempCachePath);
            }
        }
    }

    [Fact]
    public async Task FeedFilters_ApplyVersionAndPackagePatterns_AndVersionCacheKeysRemainIsolated()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(FeedIntegrationTests).Assembly.Location);
        byte[] v2Zip = CreateZipBytes(("tools/Contoso.exe", exeBytes));
        byte[] v3Zip = CreateZipBytes(("tools/Contoso.exe", exeBytes));
        byte[] blockedZip = CreateZipBytes(("tools/Blocked.exe", exeBytes));
        byte[] otherZip = CreateZipBytes(("tools/Other.exe", exeBytes));

        var fakeFeed = new FakeAdoFeedClient();
        fakeFeed.AddArchivePackage(
            project: "ToolsProj",
            feed: "Tools-feed",
            name: "Contoso.Tool",
            protocol: FeedProtocol.NuGet,
            version: "3.0.0",
            archiveKind: FeedArchiveKind.Zip,
            archiveBytes: v3Zip,
            metadata: new FeedPackageMetadata("Contoso Tool", "Contoso", "MIT", null, null, "v3", null, null));
        fakeFeed.AddArchivePackage(
            project: "ToolsProj",
            feed: "Tools-feed",
            name: "Contoso.Tool",
            protocol: FeedProtocol.NuGet,
            version: "2.1.0",
            archiveKind: FeedArchiveKind.Zip,
            archiveBytes: v2Zip,
            metadata: new FeedPackageMetadata("Contoso Tool", "Contoso", "MIT", null, null, "v2", null, null));
        fakeFeed.AddArchivePackage(
            project: "ToolsProj",
            feed: "Tools-feed",
            name: "Contoso.Blocked",
            protocol: FeedProtocol.NuGet,
            version: "2.0.0",
            archiveKind: FeedArchiveKind.Zip,
            archiveBytes: blockedZip,
            metadata: new FeedPackageMetadata("Contoso Blocked", "Contoso", "MIT", null, null, "blocked", null, null));
        fakeFeed.AddArchivePackage(
            project: "ToolsProj",
            feed: "Tools-feed",
            name: "Fabrikam.Tool",
            protocol: FeedProtocol.NuGet,
            version: "2.0.0",
            archiveKind: FeedArchiveKind.Zip,
            archiveBytes: otherZip,
            metadata: new FeedPackageMetadata("Fabrikam Tool", "Fabrikam", "MIT", null, null, "other", null, null));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-feed-filters-{Guid.NewGuid():N}.json");
        try
        {
            await using WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoFeedClient>();
                builder.Services.AddSingleton<IAdoFeedClient>(fakeFeed);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.FeedFilters";
                    opts.DefaultOrganization = "https://dev.azure.com/contoso/";
                    opts.MetadataCachePath = tempCachePath;
                    opts.Packages = [];
                    opts.PipelineSources = [];
                    opts.FeedPackages =
                    [
                        new FeedPackageConfig
                        {
                            PackageIdentifier = "Contoso.Tool.V2",
                            Project = "ToolsProj",
                            Feed = "Tools-feed",
                            FeedPackageName = "Contoso.Tool",
                            VersionsCount = 1,
                            VersionPattern = "2.*",
                        },
                        new FeedPackageConfig
                        {
                            PackageIdentifier = "Contoso.Tool.V3",
                            Project = "ToolsProj",
                            Feed = "Tools-feed",
                            FeedPackageName = "Contoso.Tool",
                            VersionsCount = 1,
                            VersionPattern = "3.*",
                        },
                    ];
                    opts.FeedSources =
                    [
                        new FeedSourceConfig
                        {
                            Project = "ToolsProj",
                            Feed = "Tools-feed",
                            PackageIdentifierPrefix = "Auto",
                            PackageNamePattern = "Contoso.*",
                            ExcludedPackageIdentifiers = ["Auto.Contoso.Blocked"],
                            VersionPattern = "2.*",
                            MaxPackages = 10,
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            using HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            ManifestSingleResponseDto? v2Manifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.Tool.V2", ct);
            ManifestSingleResponseDto? v3Manifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.Tool.V3", ct);

            Assert.NotNull(v2Manifest?.Data);
            Assert.NotNull(v3Manifest?.Data);
            Assert.Equal("2.1.0", Assert.Single(v2Manifest!.Data!.Versions).PackageVersion);
            Assert.Equal("3.0.0", Assert.Single(v3Manifest!.Data!.Versions).PackageVersion);

            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(
                client,
                "/manifestSearch",
                new ManifestSearchRequestDto { FetchAllManifests = true },
                ct);
            Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
            ManifestSearchResultDto? search = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.NotNull(search);
            Assert.Contains(search!.Data, d => d.PackageIdentifier == "Auto.Contoso.Tool");
            Assert.DoesNotContain(search.Data, d => d.PackageIdentifier == "Auto.Contoso.Blocked");
            Assert.DoesNotContain(search.Data, d => d.PackageIdentifier == "Auto.Fabrikam.Tool");

            await app.StopAsync(ct);
        }
        finally
        {
            if (File.Exists(tempCachePath))
            {
                File.Delete(tempCachePath);
            }
        }
    }

    [Fact]
    public void RedirectorOptionsValidator_ValidatesFeedPackagesAndFeedSources()
    {
        var validator = new RedirectorOptionsValidator();

        var valid = new RedirectorOptions
        {
            FeedPackages =
            [
                new FeedPackageConfig
                {
                    PackageIdentifier = "Contoso.Tool",
                    Feed = "OrgFeed",
                    FeedPackageName = "Contoso.Tool",
                    VersionPattern = "2.*",
                    ExcludeVersionPattern = "*-rc.*",
                    VersionFilterRegex = "^2\\.",
                },
            ],
            FeedSources =
            [
                new FeedSourceConfig
                {
                    Feed = "OrgFeed",
                    PackageNamePattern = "Contoso.*",
                    ExcludedPackageIdentifiers = ["Contoso.Legacy*"],
                    VersionPattern = "2.*",
                    ExcludeVersionPattern = "*-preview.*",
                    VersionFilterRegex = "^2\\.",
                },
            ],
        };
        Assert.True(validator.Validate(null, valid).Succeeded);

        var invalid = new RedirectorOptions
        {
            FeedPackages =
            [
                new FeedPackageConfig
                {
                    PackageIdentifier = "",
                    Feed = "",
                    FeedPackageName = "",
                    Organization = "http://insecure.example",
                    VersionsCount = 0,
                    VersionFilterRegex = "(invalid",
                },
            ],
            FeedSources =
            [
                new FeedSourceConfig
                {
                    Feed = "",
                    MaxPackages = 0,
                    VersionFilterRegex = "(invalid",
                },
            ],
        };
        var result = validator.Validate(null, invalid);
        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("FeedPackages[0]:VersionFilterRegex", StringComparison.Ordinal));
        Assert.Contains(result.Failures!, f => f.Contains("FeedSources[0]:VersionFilterRegex", StringComparison.Ordinal));
    }

    private static byte[] CreateZipBytes(params (string Path, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, byte[] content) in entries)
            {
                ZipArchiveEntry e = zip.CreateEntry(path);
                using Stream s = e.Open();
                s.Write(content, 0, content.Length);
            }
        }
        return ms.ToArray();
    }

    private static byte[] CreateNpmTarGz(params (string Path, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach ((string path, byte[] content) in entries)
            {
                var entry = new UstarTarEntry(TarEntryType.RegularFile, path)
                {
                    DataStream = new MemoryStream(content),
                };
                tar.WriteEntry(entry);
            }
        }
        return ms.ToArray();
    }

    private sealed class RotatingTokenProvider : IAdoTokenProvider
    {
        private string _current = "stale-token";
        public int Invalidations { get; private set; }

        public Task<string> GetAccessTokenAsync(string tenantId, CancellationToken cancellationToken = default)
            => Task.FromResult(_current);

        public Task<string> InteractiveSignInAsync(string tenantId, CancellationToken cancellationToken = default)
            => Task.FromResult(_current);

        public void Invalidate(string tenantId)
        {
            Invalidations++;
            _current = "fresh-token";
        }
    }

    private sealed class DelegatingStubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class FakeAdoFeedClient : IAdoFeedClient
    {
        private readonly List<(string? Project, string Feed, string Name, FeedProtocol Protocol, FeedPackageVersionInfo Version, FeedArchiveKind Kind, byte[] Bytes, FeedPackageMetadata? Meta)> _packages = [];

        public void AddArchivePackage(
            string? project,
            string feed,
            string name,
            FeedProtocol protocol,
            string version,
            FeedArchiveKind archiveKind,
            byte[] archiveBytes,
            FeedPackageMetadata? metadata)
        {
            var ver = new FeedPackageVersionInfo(name, protocol, version, version, DateTimeOffset.UtcNow, true, ["Local"], ArchiveKind: archiveKind);
            _packages.Add((project, feed, name, protocol, ver, archiveKind, archiveBytes, metadata));
        }

        public Task<IReadOnlyList<FeedPackageSummary>> ListFeedPackagesAsync(
            AdoOrgContext org,
            string? project,
            string feed,
            FeedProtocol protocol,
            string? packageNameQuery,
            int top,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<FeedPackageSummary> list = _packages
                .Where(p => string.Equals(p.Project ?? "", project ?? "", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Feed, feed, StringComparison.OrdinalIgnoreCase)
                    && (protocol == FeedProtocol.Auto || p.Protocol == protocol)
                    && (string.IsNullOrWhiteSpace(packageNameQuery) || p.Name.Contains(packageNameQuery, StringComparison.OrdinalIgnoreCase)))
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new FeedPackageSummary(g.Key, g.Key.ToLowerInvariant(), g.First().Protocol, g.Select(x => x.Version).ToList()))
                .Take(top)
                .ToList();
            return Task.FromResult(list);
        }

        public Task<IReadOnlyList<FeedPackageVersionInfo>> GetPackageVersionsAsync(
            AdoOrgContext org,
            string? project,
            string feed,
            string feedPackageName,
            FeedProtocol protocol,
            bool includePrerelease,
            bool includeUnlisted,
            int top,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<FeedPackageVersionInfo> list = _packages
                .Where(p => string.Equals(p.Project ?? "", project ?? "", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Feed, feed, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Name, feedPackageName, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Version)
                .Take(top)
                .ToList();
            return Task.FromResult(list);
        }

        public Task<FeedPackageMetadata?> GetPackageMetadataAsync(
            AdoOrgContext org,
            string? project,
            string feed,
            FeedPackageVersionInfo versionInfo,
            CancellationToken cancellationToken = default)
        {
            var matched = _packages.FirstOrDefault(p =>
                string.Equals(p.Project ?? "", project ?? "", StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Feed, feed, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Name, versionInfo.PackageName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Version.NormalizedVersion, versionInfo.NormalizedVersion, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(matched.Meta);
        }

        public async Task<IReadOnlyList<FeedArchiveFileEntry>> ListArchiveFilesAsync(
            AdoOrgContext org,
            string? project,
            string feed,
            FeedPackageVersionInfo versionInfo,
            CancellationToken cancellationToken = default)
        {
            var matched = Find(project, feed, versionInfo);
            string temp = WriteTemp(matched.Bytes);
            try
            {
                return await FeedArchiveHelper.ListEntriesAsync(temp, matched.Kind, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                File.Delete(temp);
            }
        }

        public Task<FeedArchiveKind> GetArchiveKindAsync(
            AdoOrgContext org,
            string? project,
            string feed,
            FeedPackageVersionInfo versionInfo,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Find(project, feed, versionInfo).Kind);

        public Task<AdoFileStreamResult> OpenPackageArchiveStreamAsync(
            AdoOrgContext org,
            string? project,
            string feed,
            FeedPackageVersionInfo versionInfo,
            CancellationToken cancellationToken = default)
        {
            var matched = Find(project, feed, versionInfo);
            return Task.FromResult(new AdoFileStreamResult(new MemoryStream(matched.Bytes), matched.Bytes.Length));
        }

        public async Task<AdoFileStreamResult> OpenArchiveEntryStreamAsync(
            AdoOrgContext org,
            string? project,
            string feed,
            FeedPackageVersionInfo versionInfo,
            string entryPath,
            CancellationToken cancellationToken = default)
        {
            var matched = Find(project, feed, versionInfo);
            string temp = WriteTemp(matched.Bytes);
            Stream stream = await FeedArchiveHelper.OpenEntryStreamAsync(temp, matched.Kind, entryPath, new TempDeleteDisposable(temp), cancellationToken)
                .ConfigureAwait(false);
            return new AdoFileStreamResult(stream, stream.CanSeek ? stream.Length : null);
        }

        private (string? Project, string Feed, string Name, FeedProtocol Protocol, FeedPackageVersionInfo Version, FeedArchiveKind Kind, byte[] Bytes, FeedPackageMetadata? Meta) Find(
            string? project,
            string feed,
            FeedPackageVersionInfo versionInfo)
            => _packages.First(p =>
                string.Equals(p.Project ?? "", project ?? "", StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Feed, feed, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Name, versionInfo.PackageName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Version.NormalizedVersion, versionInfo.NormalizedVersion, StringComparison.OrdinalIgnoreCase));

        private static string WriteTemp(byte[] bytes)
        {
            string path = Path.Combine(Path.GetTempPath(), $"fake-feed-{Guid.NewGuid():N}");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private sealed class TempDeleteDisposable(string path) : IDisposable
        {
            public void Dispose()
            {
                try { File.Delete(path); } catch { }
            }
        }
    }
}
