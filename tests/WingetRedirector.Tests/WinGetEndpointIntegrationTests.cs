using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Models;
using WingetRedirector.Server;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class WinGetEndpointIntegrationTests
{
    [Fact]
    public async Task InformationSearchManifestAndDownload_EndToEndWorksWithPascalCaseJson()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(WinGetEndpointIntegrationTests).Assembly.Location);
        string expectedExeSha = Convert.ToHexStringLower(SHA256.HashData(exeBytes));

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuild(101, "2026.12.9.1",
            ("drop_inno", "/setup/MyAppSetup-x64.exe", exeBytes),
            ("drop_portable", "/portable/tool.exe", exeBytes),
            ("drop_portable", "/portable/readme.txt", Encoding.UTF8.GetBytes("docs")));
        fakeAdo.AddBuild(102, "2026.12.9.2",
            ("drop_inno", "/setup/MyAppSetup-x64.exe", Encoding.UTF8.GetBytes("newer-unrequested-build")),
            ("drop_portable", "/portable/tool.exe", exeBytes),
            ("drop_portable", "/portable/readme.txt", Encoding.UTF8.GetBytes("docs")));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-test-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.Redirector";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.InnoApp",
                            PackageName = "Contoso Inno App",
                            Publisher = "Contoso",
                            License = "MIT",
                            ShortDescription = "Inno setup artifact",
                            Project = "SampleProject",
                            DefinitionId = 555,
                            Channel = "Daily",
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop_inno",
                                    FilePattern = "**/MyAppSetup-*.exe",
                                    InstallerType = "inno",
                                    Architecture = "x64",
                                    InstallerSwitches = new InstallerSwitchesDto { Silent = "/VERYSILENT" },
                                    Commands = ["myapp"],
                                },
                            ],
                        },
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.PortableBundle",
                            PackageName = "Contoso Portable",
                            Publisher = "Contoso",
                            License = "MIT",
                            ShortDescription = "Loose folder portable zip",
                            Project = "SampleProject",
                            DefinitionId = 555,
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop_portable",
                                    FolderPath = "/portable",
                                    InstallerType = "zip",
                                    NestedInstallerType = "portable",
                                    NestedInstallerFiles =
                                    [
                                        new NestedInstallerFileConfig
                                        {
                                            RelativeFilePath = "tool.exe",
                                            PortableCommandAlias = "ctool",
                                        },
                                    ],
                                    Architecture = "x64",
                                },
                            ],
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            // 1. /information
            string infoRaw = await client.GetStringAsync("/information", ct);
            using (JsonDocument doc = JsonDocument.Parse(infoRaw))
            {
                JsonElement data = doc.RootElement.GetProperty("Data");
                Assert.Equal("Test.Redirector", data.GetProperty("SourceIdentifier").GetString());
                Assert.Equal("none", data.GetProperty("Authentication").GetProperty("AuthenticationType").GetString());
            }

            // 2. /manifestSearch
            var searchReq = new ManifestSearchRequestDto
            {
                Query = new SearchRequestMatchDto { KeyWord = "inno", MatchType = "Substring" },
            };
            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", searchReq, ct);
            Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);

            ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.NotNull(searchResult);
            Assert.Single(searchResult!.Data);
            Assert.Equal("Contoso.InnoApp", searchResult.Data[0].PackageIdentifier);
            Assert.Equal("2026.12.9.1", searchResult.Data[0].Versions[0].PackageVersion);

            // 3. /packageManifests/{id}?Version=... only inspects the requested build (not 102)
            ManifestSingleResponseDto? innoManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.InnoApp?Version=2026.12.9.1", ct);
            Assert.NotNull(innoManifest?.Data);
            Assert.Equal(1, fakeAdo.OpenStreamCount);
            InstallerDto innoInstaller = Assert.Single(innoManifest!.Data!.Versions[0].Installers);
            Assert.Equal(expectedExeSha, innoInstaller.InstallerSha256);
            Assert.Equal("inno", innoInstaller.InstallerType);
            Assert.Equal("/VERYSILENT", innoInstaller.InstallerSwitches?.Silent);

            // 4. HEAD /artifacts sets Content-Length without streaming from ADO; GET matches InstallerSha256
            int opensBeforeHead = fakeAdo.OpenStreamCount;
            using var headRequest = new HttpRequestMessage(HttpMethod.Head, innoInstaller.InstallerUrl);
            HttpResponseMessage headResp = await client.SendAsync(headRequest, ct);
            Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
            Assert.Equal(exeBytes.Length, headResp.Content.Headers.ContentLength);
            Assert.Equal(opensBeforeHead, fakeAdo.OpenStreamCount);

            byte[] downloadedExe = await client.GetByteArrayAsync(innoInstaller.InstallerUrl, ct);
            Assert.Equal(expectedExeSha, Convert.ToHexStringLower(SHA256.HashData(downloadedExe)));

            // 5. /packageManifests/{id} + /artifacts for loose-folder deterministic zip
            ManifestSingleResponseDto? zipManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.PortableBundle", ct);
            Assert.NotNull(zipManifest?.Data);
            InstallerDto zipInstaller = Assert.Single(zipManifest!.Data!.Versions[0].Installers);
            Assert.Equal("zip", zipInstaller.InstallerType);
            Assert.Equal("portable", zipInstaller.NestedInstallerType);

            byte[] downloadedZip = await client.GetByteArrayAsync(zipInstaller.InstallerUrl, ct);
            Assert.Equal(zipInstaller.InstallerSha256, Convert.ToHexStringLower(SHA256.HashData(downloadedZip)));

            // 6. Unknown package returns 404
            HttpResponseMessage notFound = await client.GetAsync("/packageManifests/Does.Not.Exist", ct);
            Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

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
    public async Task ArtifactYamlAndMetadataCache_ReusesComputedHashAcrossManifestRequests()
    {
        byte[] msiBytes = Encoding.ASCII.GetBytes("synthetic-binary-payload");
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(msiBytes));
        byte[] yamlBytes = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Contoso.YamlApp
            PackageVersion: 4.5.6
            PackageLocale: en-US
            Publisher: Contoso YAML
            PackageName: Contoso YAML App
            License: MIT
            ShortDescription: Loaded from artifact YAML
            InstallerType: exe
            Installers:
              - Architecture: x64
                InstallerSwitches:
                  Silent: /S
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuild(202, "2026.12.9.2",
            ("drop", "/pkg/app.exe", msiBytes),
            ("drop", "/pkg/manifest.yaml", yamlBytes));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-yaml-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.YamlCache";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.YamlApp",
                            Project = "SampleProject",
                            DefinitionId = 777,
                            VersionSource = VersionSourceMode.PackageMetadata,
                            ArtifactYamlPath = "**/manifest.yaml",
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePattern = "*.exe",
                                },
                            ],
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            ManifestSingleResponseDto? first = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.YamlApp", ct);
            Assert.NotNull(first?.Data);
            Assert.Equal("4.5.6", first!.Data!.Versions[0].PackageVersion);
            Assert.Equal("Contoso YAML App", first.Data.Versions[0].DefaultLocale.PackageName);
            Assert.Equal(expectedSha, first.Data.Versions[0].Installers[0].InstallerSha256);
            Assert.Equal("/S", first.Data.Versions[0].Installers[0].InstallerSwitches?.Silent);

            int opensAfterFirst = fakeAdo.OpenStreamCount;

            // Second manifest lookup must hit metadata cache without re-streaming the binary.
            ManifestSingleResponseDto? second = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.YamlApp", ct);
            Assert.NotNull(second?.Data);
            Assert.Equal(opensAfterFirst, fakeAdo.OpenStreamCount);

            // InvalidateDiscoveryCache clears build list cache while retaining inspected SHA-256 entries.
            IMetadataCache cache = app.Services.GetRequiredService<IMetadataCache>();
            Assert.Equal(1, cache.InspectedEntryCount);
            cache.InvalidateDiscoveryCache();
            Assert.Equal(1, cache.InspectedEntryCount);

            // Search by HasInstallerType from cached metadata matches without repeating YAML/config fields.
            HttpResponseMessage typeSearchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto
            {
                Filters =
                [
                    new SearchRequestPackageMatchFilterDto
                    {
                        PackageMatchField = "HasInstallerType",
                        RequestMatch = new SearchRequestMatchDto { KeyWord = "exe", MatchType = "Exact" },
                    },
                ],
            }, ct);
            Assert.Equal(HttpStatusCode.OK, typeSearchResp.StatusCode);
            ManifestSearchResultDto? typeSearch = await typeSearchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.NotNull(typeSearch);
            Assert.Single(typeSearch!.Data);
            Assert.Equal("Contoso.YamlApp", typeSearch.Data[0].PackageIdentifier);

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
    public async Task MultiFileArtifactManifest_DrivesInstallersTrustsHashAndFiltersExternalUrls()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(WinGetEndpointIntegrationTests).Assembly.Location);
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(exeBytes));

        byte[] versionYaml = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Contoso.Multi
            PackageVersion: 9.8.7
            DefaultLocale: en-US
            ManifestType: version
            ManifestVersion: 1.9.0
            """);
        byte[] localeYaml = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Contoso.Multi
            PackageVersion: 9.8.7
            PackageLocale: en-US
            Publisher: Contoso MultiPub
            PackageName: Contoso Multi App
            License: MIT
            ShortDescription: Multi-file manifest from build artifact
            Tags:
              - multi-yaml
            ManifestType: defaultLocale
            ManifestVersion: 1.9.0
            """);
        byte[] installerYaml = Encoding.UTF8.GetBytes($$"""
            PackageIdentifier: Contoso.Multi
            PackageVersion: 9.8.7
            InstallerType: exe
            Installers:
              - Architecture: x64
                InstallerUrl: https://ci.example.invalid/MySetup_x64.exe
                InstallerSha256: {{expectedSha}}
                InstallerSwitches:
                  Silent: /quiet
              - Architecture: arm64
                InstallerUrl: https://external.example.invalid/not-in-build.exe
                InstallerSha256: {{expectedSha}}
            ManifestType: installer
            ManifestVersion: 1.9.0
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuild(301, "2026.12.9.3",
            ("manifests", "/winget/Contoso.Multi.yaml", versionYaml),
            ("manifests", "/winget/Contoso.Multi.locale.en-US.yaml", localeYaml),
            ("manifests", "/winget/Contoso.Multi.installer.yaml", installerYaml),
            ("drop", "/bin/MySetup_x64.exe", exeBytes));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-multi-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.MultiManifest";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.Multi",
                            Project = "SampleProject",
                            DefinitionId = 888,
                            VersionSource = VersionSourceMode.PackageMetadata,
                            ManifestArtifactName = "manifests",
                            ArtifactYamlPath = "/winget",
                            TrustManifestHashes = true,
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            // Search picks up PackageName, Publisher, Tag, and Version from the artifact YAML.
            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto
            {
                Query = new SearchRequestMatchDto { KeyWord = "multi-yaml", MatchType = "Substring" },
            }, ct);
            Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
            ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.NotNull(searchResult);
            ManifestSearchResponseItemDto item = Assert.Single(searchResult!.Data);
            Assert.Equal("Contoso Multi App", item.PackageName);
            Assert.Equal("Contoso MultiPub", item.Publisher);
            Assert.Equal("9.8.7", item.Versions[0].PackageVersion);

            int streamsAfterSearch = fakeAdo.OpenStreamCount;

            // Manifest lookup trusts InstallerSha256 (0 installer binary downloads) and skips external unmatched URL (ado_only).
            ManifestSingleResponseDto? manifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.Multi?Version=9.8.7", ct);
            Assert.NotNull(manifest?.Data);
            Assert.Equal(streamsAfterSearch, fakeAdo.OpenStreamCount);

            InstallerDto installer = Assert.Single(manifest!.Data!.Versions[0].Installers);
            Assert.Equal("x64", installer.Architecture);
            Assert.Equal(expectedSha, installer.InstallerSha256);
            Assert.Equal("/quiet", installer.InstallerSwitches?.Silent);

            // Actual artifact download streams the real exe from ADO.
            byte[] downloaded = await client.GetByteArrayAsync(installer.InstallerUrl, ct);
            Assert.Equal(expectedSha, Convert.ToHexStringLower(SHA256.HashData(downloaded)));
            Assert.Equal(streamsAfterSearch + 1, fakeAdo.OpenStreamCount);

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
    public async Task PipelineSources_AutoDiscoversYamlAndJsonPackagesAndRehashesWhenUntrusted()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(WinGetEndpointIntegrationTests).Assembly.Location);
        string realSha = Convert.ToHexStringLower(SHA256.HashData(exeBytes));
        string wrongSha = new('0', 64);

        byte[] yamlManifest = Encoding.UTF8.GetBytes($$"""
            PackageIdentifier: Contoso.AutoYaml
            PackageVersion: 1.0.1
            PackageLocale: en-US
            Publisher: Contoso Auto
            PackageName: Auto YAML App
            License: MIT
            ShortDescription: Discovered from pipeline manifests
            ManifestType: singleton
            ManifestVersion: 1.9.0
            Installers:
              - Architecture: x64
                InstallerType: portable
                InstallerUrl: bin/AutoTool.exe
                InstallerSha256: {{wrongSha}}
            """);

        byte[] jsonManifest = Encoding.UTF8.GetBytes($$"""
            {
              "PackageIdentifier": "Contoso.AutoJson",
              "Versions": [
                {
                  "PackageVersion": "2.0.0",
                  "DefaultLocale": {
                    "PackageLocale": "en-US",
                    "Publisher": "Contoso Auto",
                    "PackageName": "Auto JSON App",
                    "License": "MIT",
                    "ShortDescription": "Discovered REST JSON manifest"
                  },
                  "Installers": [
                    {
                      "InstallerSha256": "{{realSha}}",
                      "InstallerUrl": "https://ignored.local/AutoJson.exe",
                      "Architecture": "x64",
                      "InstallerType": "exe"
                    }
                  ]
                }
              ]
            }
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuild(401, "2026.12.9.4",
            ("manifests", "/winget/Contoso.AutoYaml/manifest.yaml", yamlManifest),
            ("manifests", "/winget/Contoso.AutoJson/manifest.json", jsonManifest),
            ("drop", "/bin/AutoTool.exe", exeBytes),
            ("drop", "/bin/AutoJson.exe", exeBytes));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-autodiscover-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.PipelineDiscovery";
                    opts.MetadataCachePath = tempCachePath;
                    opts.Packages = [];
                    opts.PipelineSources =
                    [
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 999,
                            ManifestArtifactName = "manifests",
                            ManifestRootPath = "/winget",
                            InstallerArtifactName = "drop",
                            TrustManifestHashes = false,
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto
            {
                FetchAllManifests = true,
            }, ct);
            Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
            ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.NotNull(searchResult);
            Assert.Equal(2, searchResult!.Data.Count);

            // TrustManifestHashes = false forces real binary hashing instead of trusting wrongSha.
            ManifestSingleResponseDto? yamlPkgManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.AutoYaml", ct);
            Assert.NotNull(yamlPkgManifest?.Data);
            Assert.Equal(realSha, yamlPkgManifest!.Data!.Versions[0].Installers[0].InstallerSha256);

            ManifestSingleResponseDto? jsonPkgManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.AutoJson", ct);
            Assert.NotNull(jsonPkgManifest?.Data);
            Assert.Equal("Auto JSON App", jsonPkgManifest!.Data!.Versions[0].DefaultLocale.PackageName);
            Assert.Equal(realSha, jsonPkgManifest.Data.Versions[0].Installers[0].InstallerSha256);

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

    private sealed class FakeAdoArtifactClient : IAdoArtifactClient
    {
        private readonly List<(AdoBuildInfo Build, List<(string ArtifactName, string Path, byte[] Content)> Files)> _builds = [];
        public int OpenStreamCount { get; private set; }

        public void AddBuild(int buildId, string buildNumber, params (string ArtifactName, string Path, byte[] Content)[] files)
        {
            _builds.Add((new AdoBuildInfo(buildId, buildNumber, DateTime.UtcNow, "refs/heads/main"), [.. files]));
        }

        public Task<IReadOnlyList<AdoBuildInfo>> GetSucceededBuildsAsync(
            AdoOrgContext org,
            string project,
            int definitionId,
            string? branchName,
            int top,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AdoBuildInfo>>(_builds.Select(b => b.Build).Take(top).ToList());

        public Task<AdoArtifactDescriptor?> GetArtifactAsync(
            AdoOrgContext org,
            string project,
            int buildId,
            string artifactName,
            CancellationToken cancellationToken = default)
        {
            var entry = _builds.FirstOrDefault(b => b.Build.Id == buildId);
            if (entry.Build is null || !entry.Files.Any(f => string.Equals(f.ArtifactName, artifactName, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult<AdoArtifactDescriptor?>(null);
            }

            return Task.FromResult<AdoArtifactDescriptor?>(new AdoArtifactDescriptor(artifactName, "PipelineArtifact", "fake-file-id", null));
        }

        public Task<IReadOnlyList<AdoArtifactDescriptor>> ListArtifactsAsync(
            AdoOrgContext org,
            string project,
            int buildId,
            CancellationToken cancellationToken = default)
        {
            var entry = _builds.FirstOrDefault(b => b.Build.Id == buildId);
            if (entry.Build is null)
            {
                return Task.FromResult<IReadOnlyList<AdoArtifactDescriptor>>([]);
            }

            IReadOnlyList<AdoArtifactDescriptor> artifacts = entry.Files
                .Select(f => f.ArtifactName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new AdoArtifactDescriptor(name, "PipelineArtifact", "fake-file-id", null))
                .ToList();
            return Task.FromResult(artifacts);
        }

        public Task<IReadOnlyList<AdoArtifactFileEntry>> ListArtifactFilesAsync(
            AdoOrgContext org,
            string project,
            int buildId,
            AdoArtifactDescriptor artifact,
            CancellationToken cancellationToken = default)
        {
            var entry = _builds.FirstOrDefault(b => b.Build.Id == buildId);
            IReadOnlyList<AdoArtifactFileEntry> files = entry.Files
                .Where(f => string.Equals(f.ArtifactName, artifact.Name, StringComparison.OrdinalIgnoreCase))
                .Select(f => new AdoArtifactFileEntry(f.Path, "blob", f.Content.Length))
                .ToList();
            return Task.FromResult(files);
        }

        public Task<AdoFileStreamResult> OpenArtifactFileStreamAsync(
            AdoOrgContext org,
            string project,
            int buildId,
            AdoArtifactDescriptor artifact,
            AdoArtifactFileEntry file,
            CancellationToken cancellationToken = default)
        {
            OpenStreamCount++;
            var entry = _builds.First(b => b.Build.Id == buildId);
            var matched = entry.Files.First(f =>
                string.Equals(f.ArtifactName, artifact.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.Path, file.Path, StringComparison.OrdinalIgnoreCase));

            return Task.FromResult(new AdoFileStreamResult(new MemoryStream(matched.Content), matched.Content.Length));
        }
    }
}
