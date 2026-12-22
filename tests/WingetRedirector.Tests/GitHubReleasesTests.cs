using System.IO.Compression;
using System.IO.Enumeration;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.GitHub;
using WingetRedirector.Core.Models;
using WingetRedirector.Server;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class GitHubReleasesTests
{
    [Fact]
    public async Task GitHubReleasesClient_Handles401Refresh_FiltersDraftPrerelease_AndStripsAuthOnCrossHostRedirect()
    {
        byte[] payload = Encoding.UTF8.GetBytes("fake-github-release-binary-bytes");
        var tokens = new RotatingGitHubTokenProvider();
        bool externalSawAuth = false;
        bool externalSawApiVersion = false;
        int apiCalls = 0;

        using var stub = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.StartsWith("https://api.github.com/repos/octo/private-app/releases?", StringComparison.OrdinalIgnoreCase))
            {
                apiCalls++;
                if (req.Headers.Authorization?.Parameter == "expired-token")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                Assert.Equal("fresh-token", req.Headers.Authorization?.Parameter);
                Assert.True(req.Headers.Contains("X-GitHub-Api-Version"));

                const string json = """
                    [
                      {
                        "id": 100,
                        "tag_name": "v2.0.0-draft",
                        "draft": true,
                        "prerelease": false,
                        "assets": []
                      },
                      {
                        "id": 101,
                        "tag_name": "v2.0.0-rc.1",
                        "draft": false,
                        "prerelease": true,
                        "assets": []
                      },
                      {
                        "id": 102,
                        "tag_name": "v1.5.0",
                        "name": "Release 1.5.0",
                        "target_commitish": "main",
                        "draft": false,
                        "prerelease": false,
                        "published_at": "2026-12-10T12:00:00Z",
                        "html_url": "https://github.com/octo/private-app/releases/tag/v1.5.0",
                        "assets": [
                          {
                            "id": 5001,
                            "name": "app-win-x64.zip",
                            "size": 32,
                            "url": "https://api.github.com/repos/octo/private-app/releases/assets/5001",
                            "browser_download_url": "https://github.com/octo/private-app/releases/download/v1.5.0/app-win-x64.zip",
                            "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                          }
                        ]
                      }
                    ]
                    """;

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.Equals("https://api.github.com/repos/octo/private-app/releases/assets/5001", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal("fresh-token", req.Headers.Authorization?.Parameter);
                Assert.Contains(req.Headers.Accept, h => h.MediaType == "application/octet-stream");
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://objects.githubusercontent.com/signed-blob/5001?sig=abc");
                return redirect;
            }

            if (url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
            {
                externalSawAuth = req.Headers.Authorization is not null;
                externalSawApiVersion = req.Headers.Contains("X-GitHub-Api-Version");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(stub);
        using var client = new GitHubReleasesClient(tokens, NullLogger<GitHubReleasesClient>.Instance, http);
        GitHubRepoContext repo = GitHubRepoContext.Parse("octo/private-app", null, null, useGhCliAuth: true);

        CancellationToken ct = TestContext.Current.CancellationToken;
        IReadOnlyList<GitHubReleaseInfo> releases = await client.GetReleasesAsync(
            repo, maxReleases: 5, includePrerelease: false, includeDraft: false, cancellationToken: ct);

        Assert.Equal(2, apiCalls);
        Assert.Single(releases);
        Assert.Equal("v1.5.0", releases[0].TagName);
        Assert.Equal("main", releases[0].TargetCommitish);
        Assert.Single(releases[0].Assets);
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", releases[0].Assets[0].Sha256Digest);

        (Stream stream, long? length) = await client.OpenAssetStreamAsync(repo, releases[0].Assets[0], ct);
        byte[] downloaded;
        await using (stream)
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            downloaded = ms.ToArray();
        }

        Assert.Equal(payload, downloaded);
        Assert.Equal(payload.Length, length);
        Assert.False(externalSawAuth);
        Assert.False(externalSawApiVersion);
    }

    [Fact]
    public async Task GitHubReleasesClient_PaginatesWhenClientSideFiltersDiscardEarlierPages()
    {
        int pageCalls = 0;
        var tokens = new RotatingGitHubTokenProvider();

        using var stub = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/repos/octo/paginate/releases", StringComparison.OrdinalIgnoreCase))
            {
                pageCalls++;
                bool isPage2 = Regex.IsMatch(url, @"[?&]page=2(?:&|$)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                if (!isPage2)
                {
                    string page1Json = "[" + string.Join(",", Enumerable.Range(1, 20).Select(i =>
                        $$"""{ "id": {{i}}, "tag_name": "nightly-2026-12-{{i.ToString("D2", CultureInfo.InvariantCulture)}}", "name": "Nightly {{i}}", "target_commitish": "develop", "draft": false, "prerelease": false, "assets": [] }""")) + "]";
                    var page1 = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(page1Json, Encoding.UTF8, "application/json"),
                    };
                    return page1;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        [
                          { "id": 3, "tag_name": "v1.2.0", "name": "Release 1.2.0", "target_commitish": "main", "draft": false, "prerelease": false, "assets": [] }
                        ]
                        """,
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(stub);
        using var client = new GitHubReleasesClient(tokens, NullLogger<GitHubReleasesClient>.Instance, http);
        GitHubRepoContext repo = GitHubRepoContext.Parse("octo/paginate", null, null, useGhCliAuth: true);

        IReadOnlyList<GitHubReleaseInfo> releases = await client.GetReleasesAsync(
            repo,
            maxReleases: 1,
            includePrerelease: false,
            includeDraft: false,
            filter: new GitHubReleaseFilter(
                TagPattern: "v*",
                ExcludeTagPattern: "*-beta*",
                TagRegex: "^v\\d+\\.\\d+\\.\\d+$",
                ReleaseNamePattern: "Release *",
                TargetBranch: "main"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, pageCalls);
        GitHubReleaseInfo matched = Assert.Single(releases);
        Assert.Equal("v1.2.0", matched.TagName);
        Assert.Equal("main", matched.TargetCommitish);
    }

    [Fact]
    public async Task Endpoints_ServeGitHubPackages_SignedDownloads_AndGitHubSourcesAutoDiscovery()
    {
        byte[] zipBytes = CreateZipWithSingleFile("mytool.exe", File.ReadAllBytes(typeof(GitHubReleasesTests).Assembly.Location));
        string expectedZipSha = Convert.ToHexString(SHA256.HashData(zipBytes));

        byte[] manifestAppBytes = Encoding.UTF8.GetBytes("signed-msix-asset-content");
        string trustedManifestSha = Convert.ToHexString(SHA256.HashData(manifestAppBytes));
        string yamlManifest = $$"""
            PackageIdentifier: Octo.ManifestApp
            PackageVersion: 3.1.0
            PackageLocale: en-US
            Publisher: Octo Corp
            PackageName: Octo Manifest App
            License: MIT
            ShortDescription: App with release-attached WinGet YAML manifest
            Installers:
              - Architecture: x64
                InstallerType: msix
                InstallerUrl: https://github.com/octo/manifest-repo/releases/download/v3.1.0/OctoApp-x64.msix
                InstallerSha256: {{trustedManifestSha}}
                PackageFamilyName: Octo.ManifestApp_8wekyb3d8bbwe
              - Architecture: arm64
                InstallerType: msix
                InstallerUrl: https://external.example.invalid/not-in-release.msix
                InstallerSha256: {{trustedManifestSha}}
            """;
        string blockedYamlManifest = """
            PackageIdentifier: Octo.BlockedApp
            PackageVersion: 3.1.0
            PackageLocale: en-US
            Publisher: Octo Corp
            PackageName: Octo Blocked App
            License: MIT
            ShortDescription: Blocked app
            Installers:
              - Architecture: x64
                InstallerType: msix
                InstallerUrl: https://github.com/octo/manifest-repo/releases/download/v3.1.0/OctoApp-x64.msix
                InstallerSha256: 0101010101010101010101010101010101010101010101010101010101010101
            """;

        var fakeClient = new FakeGitHubReleasesClient();
        fakeClient.AddRelease(
            "octo/cli-tool",
            new GitHubReleaseInfo(
                Id: 201,
                TagName: "v1.2.3",
                Name: "v1.2.3",
                Draft: false,
                Prerelease: false,
                PublishedAt: new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero),
                HtmlUrl: "https://github.com/octo/cli-tool/releases/tag/v1.2.3",
                TargetCommitish: "main",
                Assets:
                [
                    new GitHubReleaseAssetInfo(9001, "cli-tool-v1.2.3-win-x64.zip", zipBytes.Length, "https://api.github.com/assets/9001", null, null),
                    new GitHubReleaseAssetInfo(9002, "cli-tool-v1.2.3-symbols-win-x64.zip", 10, "https://api.github.com/assets/9002", null, null),
                    new GitHubReleaseAssetInfo(9003, "SHA256SUMS.txt", 10, "https://api.github.com/assets/9003", null, null),
                ]),
            new Dictionary<long, byte[]>
            {
                [9001] = zipBytes,
                [9002] = Encoding.UTF8.GetBytes("symbols"),
                [9003] = Encoding.UTF8.GetBytes("checksums"),
            });

        fakeClient.AddRelease(
            "octo/manifest-repo",
            new GitHubReleaseInfo(
                Id: 301,
                TagName: "v3.1.0",
                Name: "Release 3.1.0",
                Draft: false,
                Prerelease: false,
                PublishedAt: new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero),
                HtmlUrl: "https://github.com/octo/manifest-repo/releases/tag/v3.1.0",
                TargetCommitish: "main",
                Assets:
                [
                    new GitHubReleaseAssetInfo(9101, "OctoApp-x64.msix", manifestAppBytes.Length, "https://api.github.com/assets/9101", null, null),
                    new GitHubReleaseAssetInfo(9102, "Octo.ManifestApp.yaml", Encoding.UTF8.GetByteCount(yamlManifest), "https://api.github.com/assets/9102", null, null),
                    new GitHubReleaseAssetInfo(9103, "Octo.BlockedApp.yaml", Encoding.UTF8.GetByteCount(blockedYamlManifest), "https://api.github.com/assets/9103", null, null),
                ]),
            new Dictionary<long, byte[]>
            {
                [9101] = manifestAppBytes,
                [9102] = Encoding.UTF8.GetBytes(yamlManifest),
                [9103] = Encoding.UTF8.GetBytes(blockedYamlManifest),
            });

        string tempCacheDir = Path.Combine(Path.GetTempPath(), "wlr-gh-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempCacheDir);
        const string callerSecret = "test-gh-secret-value";

        try
        {
            await using WebApplication app = Program.BuildWebApplication(
                [],
                configureBuilder: b =>
                {
                    b.WebHost.UseTestServer();
                    b.Services.Replace(ServiceDescriptor.Singleton<IGitHubReleasesClient>(fakeClient));
                    b.Services.Configure<RedirectorOptions>(o =>
                    {
                        o.SourceIdentifier = "Local.GitHubTest";
                        o.DefaultOrganization = "https://dev.azure.com/contoso/";
                        o.CallerHeaderSecret = callerSecret;
                        o.MetadataCachePath = Path.Combine(tempCacheDir, "cache.json");
                        o.GitHubPackages =
                        [
                            new GitHubPackageConfig
                            {
                                PackageIdentifier = "Octo.CliTool",
                                PackageName = "Octo CLI Tool",
                                Publisher = "Octo",
                                License = "MIT",
                                ShortDescription = "CLI from GitHub Releases",
                                Repository = "octo/cli-tool",
                                TagPattern = "v*",
                                ExcludeTagPattern = "*-nightly*",
                                TagRegex = "^v\\d+\\.\\d+\\.\\d+$",
                                ReleaseNamePattern = "v*",
                                TargetBranch = "main",
                                Installers =
                                [
                                    new GitHubInstallerMappingConfig
                                    {
                                        AssetName = "cli-tool-v1.2.3-win-x64.zip",
                                        InstallerType = "zip",
                                        NestedInstallerType = "portable",
                                        NestedInstallerFiles =
                                        [
                                            new NestedInstallerFileConfig
                                            {
                                                RelativeFilePath = "mytool.exe",
                                                PortableCommandAlias = "mytool",
                                            },
                                        ],
                                        Architecture = "x64",
                                    },
                                ],
                            },
                        ];
                        o.GitHubSources =
                        [
                            new GitHubSourceConfig
                            {
                                Repository = "octo/manifest-repo",
                                AllowedPackageIdentifiers = ["Octo.*"],
                                ExcludedPackageIdentifiers = ["Octo.Blocked*"],
                                TagPattern = "v*",
                                ExcludeTagPattern = "*-preview*",
                                TagRegex = "^v\\d+\\.\\d+\\.\\d+$",
                                ReleaseNamePattern = "Release *",
                                TargetBranch = "main",
                                TrustManifestHashes = true,
                            },
                            new GitHubSourceConfig
                            {
                                Repository = "octo/cli-tool",
                                PackageIdentifier = "Octo.CliAuto",
                                TagPattern = "v*",
                                ExcludeTagPattern = "*-preview*",
                                TargetBranch = "main",
                            },
                        ];
                    });
                });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            using HttpClient http = app.GetTestClient();

            // 1. Search returns both explicit GitHubPackage and auto-discovered GitHubSource package.
            using var searchReq = new HttpRequestMessage(HttpMethod.Post, "/manifestSearch")
            {
                Content = JsonContent.Create(new ManifestSearchRequestDto
                {
                    Query = new SearchRequestMatchDto { KeyWord = "Octo", MatchType = "Substring" },
                }),
            };
            searchReq.Headers.Add("Windows-Package-Manager", callerSecret);
            HttpResponseMessage searchResp = await http.SendAsync(searchReq, ct);
            Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);

            ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.NotNull(searchResult);
            Assert.Equal(3, searchResult.Data.Count);
            Assert.Contains(searchResult.Data, p => p.PackageIdentifier == "Octo.CliTool" && p.Versions[0].PackageVersion == "1.2.3");
            Assert.Contains(searchResult.Data, p => p.PackageIdentifier == "Octo.ManifestApp" && p.Versions[0].PackageVersion == "3.1.0");
            Assert.Contains(searchResult.Data, p => p.PackageIdentifier == "Octo.CliAuto" && p.Versions[0].PackageVersion == "1.2.3");
            Assert.DoesNotContain(searchResult.Data, p => p.PackageIdentifier == "Octo.BlockedApp");

            // 2. Manifest for explicit GitHubPackage inspects ZIP and signs download URL.
            using var cliManifestReq = new HttpRequestMessage(HttpMethod.Get, "/packageManifests/Octo.CliTool");
            cliManifestReq.Headers.Add("Windows-Package-Manager", callerSecret);
            HttpResponseMessage cliManifestResp = await http.SendAsync(cliManifestReq, ct);
            Assert.Equal(HttpStatusCode.OK, cliManifestResp.StatusCode);

            ManifestSingleResponseDto? cliManifest = await cliManifestResp.Content.ReadFromJsonAsync<ManifestSingleResponseDto>(ct);
            Assert.NotNull(cliManifest?.Data);
            InstallerDto cliInstaller = Assert.Single(cliManifest.Data.Versions[0].Installers);
            Assert.Equal(expectedZipSha, cliInstaller.InstallerSha256);
            Assert.Contains("/github-artifacts/Octo.CliTool/v1.2.3/", cliInstaller.InstallerUrl);
            Assert.Contains("sig=", cliInstaller.InstallerUrl);

            // 3. Unsigned download without caller header returns 401; signed URL works for HEAD and GET without caller header.
            Uri signedUri = new(cliInstaller.InstallerUrl);
            HttpResponseMessage unsignedResp = await http.GetAsync(signedUri.AbsolutePath, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unsignedResp.StatusCode);

            using var headReq = new HttpRequestMessage(HttpMethod.Head, signedUri.PathAndQuery);
            HttpResponseMessage headResp = await http.SendAsync(headReq, ct);
            Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
            Assert.Equal(zipBytes.Length, headResp.Content.Headers.ContentLength);

            HttpResponseMessage getResp = await http.GetAsync(signedUri.PathAndQuery, ct);
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            Assert.Equal(zipBytes, await getResp.Content.ReadAsByteArrayAsync(ct));

            // 4. Manifest for GitHubSource trusts manifest SHA-256 (0 asset downloads for inspection) and drops external unmatched URL.
            int downloadsBefore = fakeClient.AssetOpenCount(9101);
            using var srcManifestReq = new HttpRequestMessage(HttpMethod.Get, "/packageManifests/Octo.ManifestApp");
            srcManifestReq.Headers.Add("Windows-Package-Manager", callerSecret);
            HttpResponseMessage srcManifestResp = await http.SendAsync(srcManifestReq, ct);
            Assert.Equal(HttpStatusCode.OK, srcManifestResp.StatusCode);

            ManifestSingleResponseDto? srcManifest = await srcManifestResp.Content.ReadFromJsonAsync<ManifestSingleResponseDto>(ct);
            Assert.NotNull(srcManifest?.Data);
            InstallerDto srcInstaller = Assert.Single(srcManifest.Data.Versions[0].Installers);
            Assert.Equal(trustedManifestSha, srcInstaller.InstallerSha256);
            Assert.Equal("Octo.ManifestApp_8wekyb3d8bbwe", srcInstaller.PackageFamilyName);
            Assert.Equal(downloadsBefore, fakeClient.AssetOpenCount(9101));

            // 5. Direct auto-discovered GitHubSource skips symbols zip and SHA256SUMS.txt.
            using var autoReq = new HttpRequestMessage(HttpMethod.Get, "/packageManifests/Octo.CliAuto");
            autoReq.Headers.Add("Windows-Package-Manager", callerSecret);
            HttpResponseMessage autoResp = await http.SendAsync(autoReq, ct);
            Assert.Equal(HttpStatusCode.OK, autoResp.StatusCode);
            ManifestSingleResponseDto? autoManifest = await autoResp.Content.ReadFromJsonAsync<ManifestSingleResponseDto>(ct);
            Assert.NotNull(autoManifest?.Data);
            InstallerDto autoInstaller = Assert.Single(autoManifest.Data.Versions[0].Installers);
            Assert.Equal(expectedZipSha, autoInstaller.InstallerSha256);

            await app.StopAsync(ct);
        }
        finally
        {
            if (Directory.Exists(tempCacheDir))
            {
                Directory.Delete(tempCacheDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Validator_RejectsInvalidGitHubPackagesAndSources()
    {
        var validator = new RedirectorOptionsValidator();
        var options = new RedirectorOptions
        {
            GitHubPackages =
            [
                new GitHubPackageConfig
                {
                    PackageIdentifier = "",
                    Repository = "not-owner-repo",
                    ApiBaseUrl = "http://insecure.example/",
                    ReleasesCount = 0,
                    TagRegex = "(invalid",
                    Installers = [],
                },
            ],
            GitHubSources =
            [
                new GitHubSourceConfig
                {
                    Repository = "a/b/c",
                    ApiBaseUrl = "ftp://bad.example/",
                    ReleasesCount = -1,
                    TagRegex = "(invalid",
                },
            ],
        };

        ValidateOptionsResult result = validator.Validate(null, options);
        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("GitHubPackages[0]:PackageIdentifier"));
        Assert.Contains(result.Failures!, f => f.Contains("GitHubPackages[0]:Repository"));
        Assert.Contains(result.Failures!, f => f.Contains("GitHubPackages[0]:ApiBaseUrl"));
        Assert.Contains(result.Failures!, f => f.Contains("GitHubPackages[0]:ReleasesCount"));
        Assert.Contains(result.Failures!, f => f.Contains("GitHubPackages[0]:TagRegex"));
        Assert.Contains(result.Failures!, f => f.Contains("GitHubSources[0]:Repository"));
        Assert.Contains(result.Failures!, f => f.Contains("GitHubSources[0]:ApiBaseUrl"));
        Assert.Contains(result.Failures!, f => f.Contains("GitHubSources[0]:TagRegex"));
    }

    private static byte[] CreateZipWithSingleFile(string entryName, byte[] content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName);
            using Stream s = entry.Open();
            s.Write(content, 0, content.Length);
        }

        return ms.ToArray();
    }

    private sealed class RotatingGitHubTokenProvider : IGitHubTokenProvider
    {
        private bool _refreshed;

        public Task<string?> GetTokenAsync(
            string apiBaseUrl,
            string? tokenEnvironmentVariable,
            bool useGhCliAuth,
            bool forceRefresh = false,
            CancellationToken cancellationToken = default)
        {
            if (forceRefresh)
            {
                _refreshed = true;
            }

            return Task.FromResult<string?>(_refreshed ? "fresh-token" : "expired-token");
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class FakeGitHubReleasesClient : IGitHubReleasesClient
    {
        private readonly Dictionary<string, List<GitHubReleaseInfo>> _releases = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<long, byte[]> _assetData = [];
        private readonly Dictionary<long, int> _openCounts = [];

        public void AddRelease(string repoFullName, GitHubReleaseInfo release, Dictionary<long, byte[]> assets)
        {
            if (!_releases.TryGetValue(repoFullName, out List<GitHubReleaseInfo>? list))
            {
                list = [];
                _releases[repoFullName] = list;
            }

            list.Add(release);
            foreach (KeyValuePair<long, byte[]> kvp in assets)
            {
                _assetData[kvp.Key] = kvp.Value;
            }
        }

        public int AssetOpenCount(long assetId) => _openCounts.GetValueOrDefault(assetId);

        public Task<IReadOnlyList<GitHubReleaseInfo>> GetReleasesAsync(
            GitHubRepoContext repo,
            int maxReleases,
            bool includePrerelease,
            bool includeDraft,
            GitHubReleaseFilter? filter = null,
            CancellationToken cancellationToken = default)
        {
            if (!_releases.TryGetValue(repo.FullName, out List<GitHubReleaseInfo>? list))
            {
                return Task.FromResult<IReadOnlyList<GitHubReleaseInfo>>([]);
            }

            IReadOnlyList<GitHubReleaseInfo> filtered = list
                .Where(r =>
                    (includeDraft || !r.Draft)
                    && (includePrerelease || !r.Prerelease)
                    && (string.IsNullOrWhiteSpace(filter?.TagPattern) || FileSystemName.MatchesSimpleExpression(filter.TagPattern, r.TagName, ignoreCase: true))
                    && (string.IsNullOrWhiteSpace(filter?.ExcludeTagPattern) || !FileSystemName.MatchesSimpleExpression(filter.ExcludeTagPattern, r.TagName, ignoreCase: true))
                    && (string.IsNullOrWhiteSpace(filter?.TagRegex) || Regex.IsMatch(r.TagName, filter.TagRegex, RegexOptions.None, TimeSpan.FromSeconds(1)))
                    && (string.IsNullOrWhiteSpace(filter?.ReleaseNamePattern) || FileSystemName.MatchesSimpleExpression(filter.ReleaseNamePattern, r.Name ?? string.Empty, ignoreCase: true))
                    && (string.IsNullOrWhiteSpace(filter?.TargetBranch) || FileSystemName.MatchesSimpleExpression(filter.TargetBranch, r.TargetCommitish ?? string.Empty, ignoreCase: true)))
                .Take(maxReleases)
                .ToList();
            return Task.FromResult(filtered);
        }

        public Task<string> DownloadAssetTextAsync(
            GitHubRepoContext repo,
            GitHubReleaseAssetInfo asset,
            CancellationToken cancellationToken = default)
        {
            byte[] bytes = _assetData[asset.Id];
            return Task.FromResult(Encoding.UTF8.GetString(bytes));
        }

        public Task<(Stream Content, long? ContentLength)> OpenAssetStreamAsync(
            GitHubRepoContext repo,
            GitHubReleaseAssetInfo asset,
            CancellationToken cancellationToken = default)
        {
            _openCounts[asset.Id] = _openCounts.GetValueOrDefault(asset.Id) + 1;
            byte[] bytes = _assetData[asset.Id];
            return Task.FromResult<(Stream, long?)>((new MemoryStream(bytes, writable: false), bytes.Length));
        }
    }
}
