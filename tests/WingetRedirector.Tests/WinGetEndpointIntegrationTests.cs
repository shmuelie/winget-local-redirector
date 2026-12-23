using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
    public void ProgramFlagsAndFilterHostArgs_BehaveAsExpected()
    {
        Assert.False(string.IsNullOrWhiteSpace(Program.AppVersion));
        Assert.Equal(0, Program.Main(["--version"]));
        Assert.Equal(0, Program.Main(["--help"]));

        string[] filtered = Program.FilterHostArgs([
            "--console",
            "--tray",
            "--no-detach",
            "--startup",
            "/Startup",
            "-Embedding",
            "-ServerName:App",
            "--startup-event",
            "Local\\Evt1",
            "--startup-event=Local\\Evt2",
            "--urls",
            "https://localhost:50443",
        ]);
        Assert.Equal(["--urls", "https://localhost:50443"], filtered);

        IReadOnlyList<string> serverTrayArgs = Program.BuildDetachedTrayArguments(
            @"Local\ReadyEvt",
            ["--urls", "https://localhost:50443"]);
        Assert.Equal(["--tray", "--startup-event", @"Local\ReadyEvt", "--urls", "https://localhost:50443"], serverTrayArgs);

        string cmdLine = WingetRedirector.Core.DetachedProcessLauncher.BuildCommandLine(
            @"C:\Program Files\My App\WingetRedirector.Server.exe",
            ["--tray", @"a b\"]);
        Assert.Equal(@"""C:\Program Files\My App\WingetRedirector.Server.exe"" --tray ""a b\\""", cmdLine);

        IReadOnlyList<string> launcherArgs = WingetRedirector.Tray.Program.BuildTrayArguments(
            ["--tray", "--urls", "https://localhost:50443"]);
        Assert.Equal(["--tray", "--urls", "https://localhost:50443"], launcherArgs);

        string tempDir = Path.Combine(Path.GetTempPath(), $"wlr-tray-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Null(WingetRedirector.Tray.Program.ResolveServerExecutablePath(tempDir));
            string dummyServer = Path.Combine(tempDir, "WingetRedirector.Server.exe");
            File.WriteAllText(dummyServer, string.Empty);
            Assert.Equal(dummyServer, WingetRedirector.Tray.Program.ResolveServerExecutablePath(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ShutdownTrayHost_DoesNotDeadlockUnderWinFormsSyncContext()
    {
        WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Services.Configure<RedirectorOptions>(opts => opts.Packages = []);
        });
        await app.StartAsync(TestContext.Current.CancellationToken);

        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new ThrowingSynchronizationContext());
            Program.ShutdownTrayHost(app);
            Assert.Null(SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class ThrowingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => throw new InvalidOperationException("Teardown should not post back to the exited UI SynchronizationContext.");
    }

    [Fact]
    public async Task InformationSearchManifestAndDownload_EndToEndWorksWithPascalCaseJson()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(WinGetEndpointIntegrationTests).Assembly.Location);
        string expectedExeSha = Convert.ToHexStringLower(SHA256.HashData(exeBytes));

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuildForDefinition(555, 101, "2026.12.9.1",
            ("drop_inno", "/setup/MyAppSetup-x64.exe", exeBytes),
            ("drop_portable", "/portable/tool.exe", exeBytes),
            ("drop_portable", "/portable/readme.txt", Encoding.UTF8.GetBytes("docs")));
        fakeAdo.AddBuildForDefinition(555, 102, "2026.12.9.2",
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
                                    FolderPath = "/",
                                    FolderFilePattern = "*.exe",
                                    InstallerType = "zip",
                                    NestedInstallerType = "portable",
                                    NestedInstallerFiles =
                                    [
                                        new NestedInstallerFileConfig
                                        {
                                            RelativeFilePath = "portable/tool.exe",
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
                Assert.Contains("Market", data.GetProperty("UnsupportedPackageMatchFields").EnumerateArray().Select(e => e.GetString()));
                string?[] supportedVersions = data.GetProperty("ServerSupportedVersions").EnumerateArray().Select(e => e.GetString()).ToArray();
                Assert.Contains("1.10.0", supportedVersions);
                Assert.Contains("1.12.0", supportedVersions);
                Assert.Contains("1.28.0", supportedVersions);
            }

            // Empty search returns 204 No Content per WinGet 1.10 OpenAPI spec
            HttpResponseMessage emptySearch = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto
            {
                Query = new SearchRequestMatchDto { KeyWord = "no-such-package", MatchType = "Substring" },
            }, ct);
            Assert.Equal(HttpStatusCode.NoContent, emptySearch.StatusCode);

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

            // 6. Unknown package returns 204 No Content (so winget treats it as missing package rather than broken endpoint)
            HttpResponseMessage notFound = await client.GetAsync("/packageManifests/Does.Not.Exist", ct);
            Assert.Equal(HttpStatusCode.NoContent, notFound.StatusCode);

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
        fakeAdo.AddBuildForDefinition(777, 202, "2026.12.9.2",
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
        fakeAdo.AddBuildForDefinition(888, 301, "2026.12.9.3",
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
        fakeAdo.AddBuildForDefinition(999, 401, "2026.12.9.4",
            ("manifests", "/winget/Contoso.AutoYaml/manifest.yaml", yamlManifest),
            ("manifests", "/winget/Contoso.AutoJson/manifest.json", jsonManifest),
            ("drop", "/bin/AutoTool.exe", exeBytes),
            ("drop", "/bin/AutoJson.exe", exeBytes));
        fakeAdo.SetBuildTimeline(401, new AdoTimelineRecord("401", "Stage", "Deploy", "Deploy", "completed", "succeededWithIssues"));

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
                            BuildResults = [AdoBuildResult.Succeeded],
                            RequiredStages = ["Deploy"],
                            AllowStageWarnings = true,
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

    [Fact]
    public async Task TrustManifestHashes_DoesNotInheritMismatchedYamlInstallerHash()
    {
        byte[] arm64Bytes = Encoding.UTF8.GetBytes("real-arm64-binary-bytes");
        string realArm64Sha = Convert.ToHexStringLower(SHA256.HashData(arm64Bytes));
        string wrongX64Sha = new('f', 64);

        byte[] yaml = Encoding.UTF8.GetBytes($$"""
            PackageIdentifier: Contoso.Mismatch
            PackageVersion: 1.0.0
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Mismatch Test
            License: MIT
            ShortDescription: Tests strict YAML installer binding
            Installers:
              - Architecture: x64
                InstallerType: exe
                InstallerUrl: https://ci.example/tool-x64.exe
                InstallerSha256: {{wrongX64Sha}}
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuild(501, "1.0.0",
            ("drop", "/tool-arm64.exe", arm64Bytes),
            ("drop", "/manifest.yaml", yaml));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-mismatch-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.Mismatch";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.Mismatch",
                            Project = "SampleProject",
                            DefinitionId = 501,
                            ArtifactYamlPath = "/manifest.yaml",
                            TrustManifestHashes = true,
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePath = "/tool-arm64.exe",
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

            ManifestSingleResponseDto? manifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.Mismatch", ct);
            Assert.NotNull(manifest?.Data);
            InstallerDto installer = Assert.Single(manifest!.Data!.Versions[0].Installers);
            Assert.Equal(realArm64Sha, installer.InstallerSha256);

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
    public async Task PackageMetadataVersion_ConsistentAcrossSearchAndManifestLookup()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(WinGetEndpointIntegrationTests).Assembly.Location);
        byte[] yaml = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Contoso.VersionSync
            PackageVersion: 2.0.0-beta
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Version Sync App
            License: MIT
            ShortDescription: Declared version takes precedence
            Installers:
              - Architecture: x64
                InstallerType: exe
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuild(601, "2026.12.9.6",
            ("drop", "/app.exe", exeBytes),
            ("drop", "/manifest.yaml", yaml));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-ver-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.VersionSync";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.VersionSync",
                            Project = "SampleProject",
                            DefinitionId = 601,
                            VersionSource = VersionSourceMode.PackageMetadata,
                            ArtifactYamlPath = "/manifest.yaml",
                            TrustManifestHashes = false,
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePath = "/app.exe",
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

            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto
            {
                FetchAllManifests = true,
            }, ct);
            ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            string advertisedVersion = searchResult!.Data[0].Versions[0].PackageVersion;
            Assert.Equal("2.0.0-beta", advertisedVersion);

            ManifestSingleResponseDto? manifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>(
                $"/packageManifests/Contoso.VersionSync?Version={Uri.EscapeDataString(advertisedVersion)}", ct);
            Assert.NotNull(manifest?.Data);
            Assert.Equal(advertisedVersion, manifest!.Data!.Versions[0].PackageVersion);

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
    public async Task ExplicitPackageAndSecurityPolicies_IsolateBadDiscoveryEnforceAuthAndValidateUrls()
    {
        Assert.Throws<InvalidOperationException>(() => Program.ValidateLoopbackHttpsUrls("http://localhost:50443"));
        Assert.Throws<InvalidOperationException>(() => Program.ValidateLoopbackHttpsUrls("https://0.0.0.0:50443"));
        Program.ValidateLoopbackHttpsUrls("https://localhost:50443;https://127.0.0.1:50444");

        byte[] payload = Encoding.UTF8.GetBytes("healthy-package-bytes");
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        byte[] allowedYaml = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Contoso.Allowed
            PackageVersion: 1.0.0
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Allowed App
            License: MIT
            ShortDescription: Allowed package
            ManifestType: singleton
            ManifestVersion: 1.9.0
            Installers:
              - Architecture: x64
                InstallerType: portable
                InstallerUrl: allowed.exe
            """);
        byte[] deniedYaml = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Evil.Shadow
            PackageVersion: 1.0.0
            PackageLocale: en-US
            Publisher: Evil
            PackageName: Shadow App
            License: MIT
            ShortDescription: Blocked by allowlist
            ManifestType: singleton
            ManifestVersion: 1.9.0
            Installers:
              - Architecture: x64
                InstallerType: portable
                InstallerUrl: evil.exe
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuild(701, "1.0.0",
            ("drop", "/healthy.exe", payload));
        fakeAdo.AddBuild(702, "1.0.0",
            ("manifests", "/a.yaml", allowedYaml),
            ("manifests", "/b.yaml", deniedYaml),
            ("drop", "/allowed.exe", payload),
            ("drop", "/evil.exe", payload));

        fakeAdo.FailingDefinitionId = 799;

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-sec-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.Security";
                    opts.MetadataCachePath = tempCachePath;
                    opts.CallerHeaderSecret = "super-secret-header";
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.Healthy",
                            PackageName = "Healthy",
                            Publisher = "Contoso",
                            License = "MIT",
                            ShortDescription = "Healthy explicit pkg",
                            Project = "SampleProject",
                            DefinitionId = 701,
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePath = "/healthy.exe",
                                    InstallerType = "portable",
                                    Architecture = "x64",
                                },
                            ],
                        },
                    ];
                    opts.PipelineSources =
                    [
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 799,
                            ManifestArtifactName = "manifests",
                        },
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 702,
                            ManifestArtifactName = "manifests",
                            InstallerArtifactName = "drop",
                            AllowedPackageIdentifiers = ["Contoso.*"],
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            // /information remains open; protected routes require CallerHeaderSecret
            HttpResponseMessage infoResp = await client.GetAsync("/information", ct);
            Assert.Equal(HttpStatusCode.OK, infoResp.StatusCode);

            HttpResponseMessage unauthSearch = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto { FetchAllManifests = true }, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthSearch.StatusCode);

            client.DefaultRequestHeaders.Add("Windows-Package-Manager", "super-secret-header");

            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto { FetchAllManifests = true }, ct);
            Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
            ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.NotNull(searchResult);
            Assert.Equal(2, searchResult!.Data.Count);
            Assert.Contains(searchResult.Data, d => d.PackageIdentifier == "Contoso.Healthy");
            Assert.Contains(searchResult.Data, d => d.PackageIdentifier == "Contoso.Allowed");
            Assert.DoesNotContain(searchResult.Data, d => d.PackageIdentifier == "Evil.Shadow");

            // Explicit package lookup succeeds even though pipeline 799 fails.
            ManifestSingleResponseDto? healthy = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.Healthy", ct);
            Assert.NotNull(healthy?.Data);
            InstallerDto healthyInstaller = Assert.Single(healthy!.Data!.Versions[0].Installers);
            Assert.Equal(expectedSha, healthyInstaller.InstallerSha256);

            // Stock winget downloads InstallerUrl WITHOUT Windows-Package-Manager header; signed query token authorizes it.
            using HttpClient anonymousClient = app.GetTestClient();
            anonymousClient.BaseAddress = new Uri("https://localhost:50443/");
            byte[] signedDownload = await anonymousClient.GetByteArrayAsync(healthyInstaller.InstallerUrl, ct);
            Assert.Equal(expectedSha, Convert.ToHexStringLower(SHA256.HashData(signedDownload)));

            string unsignedUrl = healthyInstaller.InstallerUrl.Split('?')[0];
            HttpResponseMessage unauthDownload = await anonymousClient.GetAsync(unsignedUrl, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthDownload.StatusCode);

            // ValidateKestrelEndpointsConfig rejects non-loopback/HTTP Kestrel endpoints.
            var badKestrelConfig = new Microsoft.Extensions.Configuration.ConfigurationManager();
            badKestrelConfig["Kestrel:Endpoints:Http:Url"] = "http://0.0.0.0:5000";
            Assert.Throws<InvalidOperationException>(() => Program.ValidateKestrelEndpointsConfig(badKestrelConfig));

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
    public async Task SharedManifestArtifact_AndFailedHigherPriorityPipelineIsolation()
    {
        byte[] binA = Encoding.UTF8.GetBytes("binary-alpha");
        byte[] binB = Encoding.UTF8.GetBytes("binary-beta");
        string shaA = Convert.ToHexStringLower(SHA256.HashData(binA));
        string shaB = Convert.ToHexStringLower(SHA256.HashData(binB));

        byte[] yamlA = Encoding.UTF8.GetBytes($$"""
            PackageIdentifier: Contoso.Alpha
            PackageVersion: 1.0.0
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Alpha App
            License: MIT
            ShortDescription: Alpha
            Installers:
              - Architecture: x64
                InstallerType: portable
                InstallerUrl: alpha.exe
                InstallerSha256: {{shaA}}
            """);

        byte[] yamlB = Encoding.UTF8.GetBytes($$"""
            PackageIdentifier: Contoso.Beta
            PackageVersion: 2.0.0
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Beta App
            License: MIT
            ShortDescription: Beta
            Installers:
              - Architecture: x64
                InstallerType: portable
                InstallerUrl: beta.exe
                InstallerSha256: {{shaB}}
            """);

        byte[] reservedYaml = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Reserved.Hijack
            PackageVersion: 1.0.0
            PackageLocale: en-US
            Publisher: Hijack
            PackageName: Hijack App
            License: MIT
            ShortDescription: Should stay blocked while higher-priority owner fails
            Installers:
              - Architecture: x64
                InstallerType: portable
                InstallerUrl: alpha.exe
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuild(801, "1.0.0",
            ("manifests", "/all/alpha.yaml", yamlA),
            ("manifests", "/all/beta.yaml", yamlB),
            ("drop", "/alpha.exe", binA),
            ("drop", "/beta.exe", binB));
        fakeAdo.AddBuild(802, "1.0.0",
            ("manifests", "/reserved/r.yaml", reservedYaml),
            ("drop", "/alpha.exe", binA));
        fakeAdo.FailingDefinitionId = 899;

        var validator = new RedirectorOptionsValidator();
        var invalidOptions = new RedirectorOptions
        {
            PipelineSources =
            [
                new PipelineSourceConfig
                {
                    Project = "Proj",
                    DefinitionId = 1,
                    ManifestArtifactName = "manifests",
                    VersionSource = VersionSourceMode.BuildNumberRegex,
                },
            ],
        };
        Assert.True(validator.Validate(null, invalidOptions).Failed);

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-shared-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.SharedManifest";
                    opts.MetadataCachePath = tempCachePath;
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.Alpha",
                            Project = "SampleProject",
                            DefinitionId = 801,
                            VersionSource = VersionSourceMode.PackageMetadata,
                            ManifestArtifactName = "manifests",
                            ArtifactYamlPath = "/all",
                        },
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.Beta",
                            Project = "SampleProject",
                            DefinitionId = 801,
                            VersionSource = VersionSourceMode.PackageMetadata,
                            ManifestArtifactName = "manifests",
                            ArtifactYamlPath = "/all",
                        },
                    ];
                    opts.PipelineSources =
                    [
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 899,
                            ManifestArtifactName = "manifests",
                            AllowedPackageIdentifiers = ["Reserved.*"],
                        },
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 802,
                            ManifestArtifactName = "manifests",
                            InstallerArtifactName = "drop",
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            // Both explicit packages share ManifestArtifactName+ArtifactYamlPath without cross-contamination.
            ManifestSingleResponseDto? alpha = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.Alpha", ct);
            ManifestSingleResponseDto? beta = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.Beta", ct);
            Assert.Equal("Alpha App", alpha!.Data!.Versions[0].DefaultLocale.PackageName);
            Assert.Equal(shaA, alpha.Data.Versions[0].Installers[0].InstallerSha256);
            Assert.Equal("Beta App", beta!.Data!.Versions[0].DefaultLocale.PackageName);
            Assert.Equal(shaB, beta.Data.Versions[0].Installers[0].InstallerSha256);

            // Failing pipeline 899 reserves Reserved.* so pipeline 802 cannot hijack Reserved.Hijack.
            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto { FetchAllManifests = true }, ct);
            ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync<ManifestSearchResultDto>(ct);
            Assert.DoesNotContain(searchResult!.Data, d => d.PackageIdentifier == "Reserved.Hijack");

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
    public void RedirectorOptionsValidator_ValidatesBuildFiltersAndWildcardBranches()
    {
        var validator = new RedirectorOptionsValidator();
        var invalid = new RedirectorOptions
        {
            RequireBranchFilter = true,
            Packages =
            [
                new PackageMappingConfig
                {
                    PackageIdentifier = "Contoso.Invalid",
                    Project = "Proj",
                    DefinitionId = 1,
                    Branch = "release/*",
                    BuildTags = ["release", "   "],
                    RequiredStages = ["deploy", " "],
                    BuildNumberRegex = "(",
                    Installers = [new InstallerMappingConfig { ArtifactName = "drop", FilePattern = "*.exe" }],
                },
            ],
            PipelineSources =
            [
                new PipelineSourceConfig
                {
                    Project = "Proj",
                    DefinitionId = 2,
                    ManifestArtifactName = "manifests",
                    Branch = "refs/heads/release/*",
                    BuildTags = ["prod", ""],
                    RequiredStages = ["deploy", ""],
                    BuildNumberRegex = "[",
                },
            ],
        };

        ValidateOptionsResult invalidResult = validator.Validate(null, invalid);
        Assert.True(invalidResult.Failed);
        Assert.Contains(invalidResult.Failures, f => f.Contains("BuildTags", StringComparison.Ordinal));
        Assert.Contains(invalidResult.Failures, f => f.Contains("RequiredStages", StringComparison.Ordinal));
        Assert.Contains(invalidResult.Failures, f => f.Contains("BuildNumberRegex", StringComparison.Ordinal));

        var valid = new RedirectorOptions
        {
            RequireBranchFilter = true,
            Packages =
            [
                new PackageMappingConfig
                {
                    PackageIdentifier = "Contoso.Valid",
                    Project = "Proj",
                    DefinitionId = 1,
                    Branch = "release/*",
                    BuildTags = ["release", "signed"],
                    RequiredStages = ["Deploy"],
                    BuildNumberRegex = "^rel-\\d+$",
                    Installers = [new InstallerMappingConfig { ArtifactName = "drop", FilePattern = "*.exe" }],
                },
            ],
            PipelineSources =
            [
                new PipelineSourceConfig
                {
                    Project = "Proj",
                    DefinitionId = 2,
                    ManifestArtifactName = "manifests",
                    Branch = "refs/heads/release/*",
                    BuildTags = ["prod"],
                    RequiredStages = ["Deploy"],
                    BuildNumberRegex = "^rel-\\d+$",
                },
            ],
        };

        Assert.False(validator.Validate(null, valid).Failed);
    }

    [Fact]
    public async Task BuildFiltering_WildcardBranchAndBuildNumberRegex_SelectExpectedBuild()
    {
        byte[] exeBytes = Encoding.UTF8.GetBytes("wildcard-build-filter");
        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-wildcard-filter-{Guid.NewGuid():N}.json");
        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuildForDefinitionWithBranch(920, 2001, "main-2026", "refs/heads/main", ("drop", "/main.exe", exeBytes));
        fakeAdo.AddBuildForDefinitionWithBranch(920, 2002, "rel-2026", "refs/heads/release/1.0", ("drop", "/rel.exe", exeBytes));

        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.WildcardFilter";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.ReleaseFilter",
                            Project = "SampleProject",
                            DefinitionId = 920,
                            Branch = "release/*",
                            BuildsCount = 1,
                            BuildNumberRegex = "^rel-\\d+$",
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePattern = "*.exe",
                                    InstallerType = "portable",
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

            ManifestSingleResponseDto? manifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.ReleaseFilter", ct);
            Assert.NotNull(manifest?.Data);
            Assert.Equal("rel-2026", manifest!.Data!.Versions[0].PackageVersion);

            Assert.NotNull(fakeAdo.LastBuildQuery);
            Assert.Null(fakeAdo.LastBuildQuery!.BranchName);
            Assert.Equal(11, fakeAdo.LastBuildQuery.Top);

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
    public async Task BuildFiltering_CacheKeyIsolation_RespectsDistinctBuildNumberPatterns()
    {
        byte[] exeBytes = Encoding.UTF8.GetBytes("cache-key-filter");
        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-pattern-filter-{Guid.NewGuid():N}.json");
        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuildForDefinitionWithBranch(921, 3001, "main-2026", "refs/heads/main", ("drop", "/main.exe", exeBytes));
        fakeAdo.AddBuildForDefinitionWithBranch(921, 3002, "preview-2026", "refs/heads/main", ("drop", "/preview.exe", exeBytes));

        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.PatternIsolation";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.MainPattern",
                            Project = "SampleProject",
                            DefinitionId = 921,
                            Branch = "refs/heads/main",
                            BuildsCount = 1,
                            BuildNumberPattern = "main-*",
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePattern = "*.exe",
                                    InstallerType = "portable",
                                },
                            ],
                        },
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.PreviewPattern",
                            Project = "SampleProject",
                            DefinitionId = 921,
                            Branch = "refs/heads/main",
                            BuildsCount = 1,
                            BuildNumberPattern = "preview-*",
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePattern = "*.exe",
                                    InstallerType = "portable",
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

            ManifestSingleResponseDto? mainManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.MainPattern", ct);
            ManifestSingleResponseDto? previewManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.PreviewPattern", ct);

            Assert.NotNull(mainManifest?.Data);
            Assert.NotNull(previewManifest?.Data);
            Assert.Equal("main-2026", mainManifest!.Data!.Versions[0].PackageVersion);
            Assert.Equal("preview-2026", previewManifest!.Data!.Versions[0].PackageVersion);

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
    public async Task BuildFiltering_RequiredStagesAndArtifacts_UseOverfetchAndAllowWarningsSetting()
    {
        byte[] exeBytes = Encoding.UTF8.GetBytes("stage-and-artifact-filters");
        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-stage-filter-{Guid.NewGuid():N}.json");
        var fakeAdo = new FakeAdoArtifactClient();

        fakeAdo.AddBuildForDefinitionWithResult(930, 4001, "r1", AdoBuildResult.Succeeded, ("manifests", "/manifest.yaml", Encoding.UTF8.GetBytes("manifest")));
        fakeAdo.SetBuildTimeline(4001, new AdoTimelineRecord("1", "Stage", "Deploy", "Deploy", "completed", "succeeded"));

        fakeAdo.AddBuildForDefinitionWithResult(930, 4002, "r2", AdoBuildResult.Failed, ("manifests", "/manifest.yaml", Encoding.UTF8.GetBytes("manifest")), ("drop", "/app-r2.exe", exeBytes));
        fakeAdo.SetBuildTimeline(4002, new AdoTimelineRecord("2", "Stage", "Deploy", "Deploy", "completed", "succeeded"));

        fakeAdo.AddBuildForDefinitionWithResult(930, 4003, "r3", AdoBuildResult.PartiallySucceeded, ("manifests", "/manifest.yaml", Encoding.UTF8.GetBytes("manifest")), ("drop", "/app-r3.exe", exeBytes));
        fakeAdo.SetBuildTimeline(4003, new AdoTimelineRecord("3", "Stage", "Deploy", "Deploy", "completed", "succeededWithIssues"));

        fakeAdo.AddBuildForDefinitionWithResult(930, 4004, "r4", AdoBuildResult.Succeeded, ("manifests", "/manifest.yaml", Encoding.UTF8.GetBytes("manifest")), ("drop", "/app-r4.exe", exeBytes));
        fakeAdo.SetBuildTimeline(4004, new AdoTimelineRecord("4", "Stage", "Deploy", "Deploy", "completed", "failed"));

        fakeAdo.AddBuildForDefinitionWithResult(930, 4005, "r5", AdoBuildResult.Succeeded, ("manifests", "/manifest.yaml", Encoding.UTF8.GetBytes("manifest")), ("drop", "/app-r5.exe", exeBytes));
        fakeAdo.SetBuildTimeline(4005, new AdoTimelineRecord("5", "Stage", "Build", "Build", "completed", "succeeded"));

        fakeAdo.AddBuildForDefinitionWithResult(930, 4006, "r6", AdoBuildResult.Succeeded, ("manifests", "/manifest.yaml", Encoding.UTF8.GetBytes("manifest")), ("drop", "/app-r6.exe", exeBytes));
        fakeAdo.SetBuildTimeline(4006, new AdoTimelineRecord("6", "Stage", "Deploy", "Deploy", "completed", "succeeded"));

        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.StageFiltering";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.StrictStages",
                            Project = "SampleProject",
                            DefinitionId = 930,
                            BuildsCount = 1,
                            BuildResults = [AdoBuildResult.Succeeded, AdoBuildResult.PartiallySucceeded],
                            RequiredStages = ["Deploy"],
                            AllowStageWarnings = false,
                            ManifestArtifactName = "manifests",
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePattern = "*.exe",
                                    InstallerType = "portable",
                                },
                            ],
                        },
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.AllowWarnings",
                            Project = "SampleProject",
                            DefinitionId = 930,
                            BuildsCount = 1,
                            BuildResults = [AdoBuildResult.Succeeded, AdoBuildResult.PartiallySucceeded],
                            RequiredStages = ["Deploy"],
                            AllowStageWarnings = true,
                            ManifestArtifactName = "manifests",
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePattern = "*.exe",
                                    InstallerType = "portable",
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

            ManifestSingleResponseDto? strict = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.StrictStages", ct);
            ManifestSingleResponseDto? permissive = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.AllowWarnings", ct);

            Assert.NotNull(strict?.Data);
            Assert.NotNull(permissive?.Data);
            Assert.Equal("r6", strict!.Data!.Versions[0].PackageVersion);
            Assert.Equal("r3", permissive!.Data!.Versions[0].PackageVersion);
            Assert.NotNull(fakeAdo.LastBuildQuery);
            Assert.Equal(11, fakeAdo.LastBuildQuery!.Top);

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
    public async Task AdoArtifactClient_GetSucceededBuilds_UsesConfiguredQueryFilters()
    {
        Uri? capturedUri = null;
        using var handler = new StubHttpMessageHandler(request =>
        {
            capturedUri = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":[]}""", Encoding.UTF8, "application/json"),
            };
        });

        using var client = new AdoArtifactClient(
            new StubTokenProvider(),
            NullLogger<AdoArtifactClient>.Instance,
            handler);

        var query = new AdoBuildQuery(
            "Proj",
            77,
            5,
            "release/main",
            ["signed", "release"],
            [AdoBuildReason.Manual, AdoBuildReason.PullRequest, AdoBuildReason.BuildCompletion],
            [AdoBuildResult.Succeeded, AdoBuildResult.PartiallySucceeded],
            "2026.*");

        IReadOnlyList<AdoBuildInfo> builds = await client.GetSucceededBuildsAsync(
            new AdoOrgContext("https://dev.azure.com/example/", "organizations"),
            query,
            TestContext.Current.CancellationToken);

        Assert.Empty(builds);
        Assert.NotNull(capturedUri);
        string queryString = capturedUri!.Query;
        Assert.Contains("definitions=77", queryString, StringComparison.Ordinal);
        Assert.Contains("branchName=refs%2Fheads%2Frelease%2Fmain", queryString, StringComparison.Ordinal);
        Assert.Contains("tagFilters=signed%2Crelease", queryString, StringComparison.Ordinal);
        Assert.Contains("reasonFilter=manual%2CpullRequest%2CbuildCompletion", queryString, StringComparison.Ordinal);
        Assert.Contains("statusFilter=completed", queryString, StringComparison.Ordinal);
        Assert.Contains("resultFilter=succeeded%2CpartiallySucceeded", queryString, StringComparison.Ordinal);
        Assert.Contains("buildNumber=2026.%2A", queryString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdoArtifactClient_ReusesContainerArchiveOnceAcrossListingAndReads()
    {
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry e1 = zip.CreateEntry("manifest/a.yaml");
                await using (var s = e1.Open())
                await using (var w = new StreamWriter(s))
                {
                    await w.WriteAsync("PackageIdentifier: Contoso.ZipReuse");
                }

                ZipArchiveEntry e2 = zip.CreateEntry("manifest/b.yaml");
                await using (var s = e2.Open())
                await using (var w = new StreamWriter(s))
                {
                    await w.WriteAsync("PackageVersion: 1.0.0");
                }
            }
            zipBytes = ms.ToArray();
        }

        int requestCount = 0;
        using var handler = new StubHttpMessageHandler(_ =>
        {
            requestCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes),
            };
        });

        int revalidationCount = 0;
        using var client = new AdoArtifactClient(
            new StubTokenProvider(),
            NullLogger<AdoArtifactClient>.Instance,
            handler,
            (_, _, _, _, _) =>
            {
                revalidationCount++;
                return Task.FromResult(true);
            });
        var org = new AdoOrgContext("https://dev.azure.com/example/", "organizations");
        var artifact = new AdoArtifactDescriptor("drop", "Container", "#/123/drop", "https://dev.azure.com/example/_apis/resources/Containers/123?itemPath=drop&$format=zip");

        CancellationToken ct = TestContext.Current.CancellationToken;
        IReadOnlyList<AdoArtifactFileEntry> files = await client.ListArtifactFilesAsync(org, "Proj", 1, artifact, ct);
        Assert.Equal(2, files.Count);

        await using (AdoFileStreamResult s1 = await client.OpenArtifactFileStreamAsync(org, "Proj", 1, artifact, files[0], ct))
        using (var r1 = new StreamReader(s1.Stream))
        {
            Assert.Contains("Contoso.ZipReuse", await r1.ReadToEndAsync(ct));
        }

        await using (AdoFileStreamResult s2 = await client.OpenArtifactFileStreamAsync(org, "Proj", 1, artifact, files[1], ct))
        using (var r2 = new StreamReader(s2.Stream))
        {
            Assert.Contains("1.0.0", await r2.ReadToEndAsync(ct));
        }

        Assert.Equal(1, requestCount);
        Assert.Equal(2, revalidationCount);
    }

    [Fact]
    public async Task AmbiguousBasenamePerBuildFailureAndNonEnglishLocale_HandledCorrectly()
    {
        byte[] exeBytes = Encoding.UTF8.GetBytes("installer-bytes");
        byte[] frYaml = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Contoso.FrenchApp
            PackageVersion: 1.0.0
            PackageLocale: fr-FR
            Publisher: Contoso FR
            PackageName: Appli Francaise
            License: MIT
            ShortDescription: Application francaise
            Installers:
              - Architecture: x64
                InstallerType: exe
                InstallerUrl: setup.exe
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        // Two artifacts both contain setup.exe (ambiguous basename across artifacts)
        fakeAdo.AddBuildForDefinition(901, 901, "1.0.0",
            ("dropA", "/a/setup.exe", exeBytes),
            ("dropB", "/b/setup.exe", exeBytes),
            ("manifests", "/fr.yaml", frYaml));

        // Unique setup.exe in 902 preserves fr-FR locale
        fakeAdo.AddBuildForDefinition(902, 902, "1.0.0",
            ("drop", "/setup.exe", exeBytes),
            ("manifests", "/fr.yaml", frYaml));

        // Build 903 succeeds build listing, then throws on artifact discovery (per-build failure reserves AllowedPackageIdentifiers)
        fakeAdo.AddBuildForDefinition(903, 903, "1.0.0",
            ("manifests", "/a.yaml", frYaml));
        fakeAdo.FailingArtifactBuildId = 903;

        fakeAdo.AddBuildForDefinition(904, 904, "1.0.0",
            ("manifests", "/hijack.yaml", Encoding.UTF8.GetBytes("""
                PackageIdentifier: Contoso.FrenchApp
                PackageVersion: 9.9.9
                PackageLocale: en-US
                Publisher: Lower
                PackageName: Hijack
                License: MIT
                ShortDescription: Should be blocked by 903
                Installers:
                  - Architecture: x64
                    InstallerType: exe
                    InstallerUrl: setup.exe
                """)),
            ("drop", "/setup.exe", exeBytes));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-ambig-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.Ambiguous";
                    opts.MetadataCachePath = tempCachePath;
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.Ambiguous",
                            Project = "SampleProject",
                            DefinitionId = 901,
                            ManifestArtifactName = "manifests",
                            ArtifactYamlPath = "/fr.yaml",
                        },
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.FrenchApp",
                            Project = "SampleProject",
                            DefinitionId = 902,
                            VersionSource = VersionSourceMode.PackageMetadata,
                            ManifestArtifactName = "manifests",
                            ArtifactYamlPath = "/fr.yaml",
                        },
                    ];
                    opts.PipelineSources =
                    [
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 903,
                            ManifestArtifactName = "manifests",
                            AllowedPackageIdentifiers = ["Reserved.*"],
                        },
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 904,
                            ManifestArtifactName = "manifests",
                            InstallerArtifactName = "drop",
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            // Ambiguous setup.exe across dropA and dropB is rejected (204 No Content), not arbitrarily selected.
            HttpResponseMessage ambigResp = await client.GetAsync("/packageManifests/Contoso.Ambiguous", ct);
            Assert.Equal(HttpStatusCode.NoContent, ambigResp.StatusCode);

            // Unique setup.exe preserves fr-FR PackageLocale from YAML.
            ManifestSingleResponseDto? frManifest = await client.GetFromJsonAsync<ManifestSingleResponseDto>("/packageManifests/Contoso.FrenchApp", ct);
            Assert.NotNull(frManifest?.Data);
            Assert.Equal("fr-FR", frManifest!.Data!.Versions[0].DefaultLocale.PackageLocale);

            // Nested cache lookups (even colliding keys) never deadlock.
            IMetadataCache cache = app.Services.GetRequiredService<IMetadataCache>();
            string nestedResult = await cache.GetOrCreateArtifactMetadataAsync("outer-key", async token =>
            {
                string inner = await cache.GetOrCreateArtifactMetadataAsync("inner-key", _ => Task.FromResult("ok"), token);
                return inner + "-outer";
            }, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("ok-outer", nestedResult);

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
    public async Task PerBuildDiscoveryFailure_ReservesAllowedPackageIdentifiers()
    {
        byte[] exeBytes = Encoding.UTF8.GetBytes("exe");
        byte[] hijackYaml = Encoding.UTF8.GetBytes("""
            PackageIdentifier: Reserved.Pkg
            PackageVersion: 1.0.0
            PackageLocale: en-US
            Publisher: Lower
            PackageName: Lower Pkg
            License: MIT
            ShortDescription: Should be blocked when 910 build discovery fails
            Installers:
              - Architecture: x64
                InstallerType: portable
                InstallerUrl: tool.exe
            """);

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuildForDefinition(910, 910, "1.0.0", ("manifests", "/r.yaml", hijackYaml));
        fakeAdo.FailingArtifactBuildId = 910;
        fakeAdo.AddBuildForDefinition(911, 911, "1.0.0",
            ("manifests", "/r.yaml", hijackYaml),
            ("drop", "/tool.exe", exeBytes));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-perbuild-cache-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.PerBuild";
                    opts.MetadataCachePath = tempCachePath;
                    opts.Packages = [];
                    opts.PipelineSources =
                    [
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 910,
                            ManifestArtifactName = "manifests",
                            AllowedPackageIdentifiers = ["Reserved.*"],
                        },
                        new PipelineSourceConfig
                        {
                            Project = "SampleProject",
                            DefinitionId = 911,
                            ManifestArtifactName = "manifests",
                            InstallerArtifactName = "drop",
                        },
                    ];
                });
            });

            CancellationToken ct = TestContext.Current.CancellationToken;
            await app.StartAsync(ct);
            HttpClient client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:50443/");

            HttpResponseMessage searchResp = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/manifestSearch", new ManifestSearchRequestDto { FetchAllManifests = true }, ct);
            Assert.Equal(HttpStatusCode.NoContent, searchResp.StatusCode);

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
    public void TrayApplicationContext_LoadAppIcon_LoadsEmbeddedIcon()
    {
        bool loaded = TrayApplicationContext.TryLoadAppIconHandle(out nint handle, out int width, out int height);
        try
        {
            Assert.True(loaded);
            Assert.NotEqual(nint.Zero, handle);
            Assert.True(width > 0);
            Assert.True(height > 0);
        }
        finally
        {
            WingetRedirector.Core.Win32IconLoader.Destroy(handle);
        }
    }

    [Fact]
    public async Task ContractVersionNegotiation_FiltersFontAndDesiredStateConfigurationForOlderClients()
    {
        byte[] exeBytes = File.ReadAllBytes(typeof(WinGetEndpointIntegrationTests).Assembly.Location);
        byte[] fontBytes = Encoding.UTF8.GetBytes("synthetic-font-payload");

        var fakeAdo = new FakeAdoArtifactClient();
        fakeAdo.AddBuildForDefinition(990, 1201, "1.0.0",
            ("drop", "/app/tool-x64.exe", exeBytes),
            ("fonts", "/fonts/ContosoSans.ttf", fontBytes));

        string tempCachePath = Path.Combine(Path.GetTempPath(), $"winget-test-ver-{Guid.NewGuid():N}.json");
        try
        {
            WebApplication app = Program.BuildWebApplication([], useTrayParentWindow: false, builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.RemoveAll<IAdoArtifactClient>();
                builder.Services.AddSingleton<IAdoArtifactClient>(fakeAdo);
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.SourceIdentifier = "Test.Versions";
                    opts.MetadataCachePath = tempCachePath;
                    opts.PipelineSources = [];
                    opts.Packages =
                    [
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.DscTool",
                            PackageName = "Contoso DSC Tool",
                            Publisher = "Contoso",
                            License = "MIT",
                            ShortDescription = "Tool with DSCv3 metadata",
                            Project = "SampleProject",
                            DefinitionId = 990,
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "drop",
                                    FilePattern = "*.exe",
                                    InstallerType = "portable",
                                    Architecture = "x64",
                                    DesiredStateConfiguration = new DesiredStateConfigurationDto
                                    {
                                        DSCv3 = new DscV3ConfigurationDto
                                        {
                                            Resources = [new DscV3ResourceDto { Type = "Contoso.DscTool/Config" }],
                                        },
                                    },
                                },
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "fonts",
                                    FilePattern = "*.ttf",
                                },
                            ],
                        },
                        new PackageMappingConfig
                        {
                            PackageIdentifier = "Contoso.FontOnly",
                            PackageName = "Contoso Sans",
                            Publisher = "Contoso",
                            License = "OFL-1.1",
                            ShortDescription = "Font-only package",
                            Project = "SampleProject",
                            DefinitionId = 990,
                            Installers =
                            [
                                new InstallerMappingConfig
                                {
                                    ArtifactName = "fonts",
                                    FilePattern = "*.ttf",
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

            // 1.28.0 returns both portable + font installers and DesiredStateConfiguration.
            using (var req128 = new HttpRequestMessage(HttpMethod.Get, "/packageManifests/Contoso.DscTool"))
            {
                req128.Headers.Add("Version", "1.28.0");
                HttpResponseMessage resp = await client.SendAsync(req128, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                ManifestSingleResponseDto? manifest = await resp.Content.ReadFromJsonAsync<ManifestSingleResponseDto>(ct);
                IReadOnlyList<InstallerDto> installers = manifest!.Data!.Versions[0].Installers;
                Assert.Equal(2, installers.Count);
                InstallerDto portable = Assert.Single(installers, i => i.InstallerType == "portable");
                Assert.Equal("Contoso.DscTool/Config", portable.DesiredStateConfiguration!.DSCv3!.Resources[0].Type);
                InstallerDto font = Assert.Single(installers, i => i.InstallerType == "font");
                Assert.Equal("neutral", font.Architecture);
            }

            // 1.12.0 keeps font installer but omits 1.28.0 DesiredStateConfiguration.
            using (var req112 = new HttpRequestMessage(HttpMethod.Get, "/packageManifests/Contoso.DscTool"))
            {
                req112.Headers.Add("Version", "1.12.0");
                HttpResponseMessage resp = await client.SendAsync(req112, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                ManifestSingleResponseDto? manifest = await resp.Content.ReadFromJsonAsync<ManifestSingleResponseDto>(ct);
                IReadOnlyList<InstallerDto> installers = manifest!.Data!.Versions[0].Installers;
                Assert.Equal(2, installers.Count);
                Assert.All(installers, i => Assert.Null(i.DesiredStateConfiguration));
                Assert.Contains(installers, i => i.InstallerType == "font");
            }

            // 1.10.0 omits both DesiredStateConfiguration and font installers.
            using (var req110 = new HttpRequestMessage(HttpMethod.Get, "/packageManifests/Contoso.DscTool"))
            {
                req110.Headers.Add("Version", "1.10.0");
                HttpResponseMessage resp = await client.SendAsync(req110, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                ManifestSingleResponseDto? manifest = await resp.Content.ReadFromJsonAsync<ManifestSingleResponseDto>(ct);
                InstallerDto onlyInstaller = Assert.Single(manifest!.Data!.Versions[0].Installers);
                Assert.Equal("portable", onlyInstaller.InstallerType);
                Assert.Null(onlyInstaller.DesiredStateConfiguration);
            }

            // Font-only package returns 200 for 1.12.0 and 204 No Content for 1.10.0.
            using (var fontReq112 = new HttpRequestMessage(HttpMethod.Get, "/packageManifests/Contoso.FontOnly"))
            {
                fontReq112.Headers.Add("Version", "1.12.0");
                HttpResponseMessage resp = await client.SendAsync(fontReq112, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }

            using (var fontReq110 = new HttpRequestMessage(HttpMethod.Get, "/packageManifests/Contoso.FontOnly"))
            {
                fontReq110.Headers.Add("Version", "1.10.0");
                HttpResponseMessage resp = await client.SendAsync(fontReq110, ct);
                Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
            }

            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
        finally
        {
            if (File.Exists(tempCachePath))
            {
                File.Delete(tempCachePath);
            }
        }
    }

    private sealed class StubTokenProvider : IAdoTokenProvider
    {
        public Task<string> GetAccessTokenAsync(string tenantId, CancellationToken cancellationToken = default) => Task.FromResult("fake-token");
        public Task<string> InteractiveSignInAsync(string tenantId, CancellationToken cancellationToken = default) => Task.FromResult("fake-token");
        public void Invalidate(string tenantId) { }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class FakeAdoArtifactClient : IAdoArtifactClient
    {
        private readonly List<(int DefinitionId, AdoBuildInfo Build, AdoBuildResult Result, List<(string ArtifactName, string Path, byte[] Content)> Files)> _builds = [];
        private readonly Dictionary<int, IReadOnlyList<AdoTimelineRecord>> _timelines = [];
        public int OpenStreamCount { get; private set; }
        public int? FailingDefinitionId { get; set; }
        public int? FailingArtifactBuildId { get; set; }

        public AdoBuildQuery? LastBuildQuery { get; private set; }

        public void AddBuild(int buildId, string buildNumber, params (string ArtifactName, string Path, byte[] Content)[] files)
            => AddBuildWithResult(buildId, buildNumber, AdoBuildResult.Succeeded, files);

        public void AddBuildWithResult(
            int buildId,
            string buildNumber,
            AdoBuildResult result,
            params (string ArtifactName, string Path, byte[] Content)[] files)
        {
            _builds.Add((buildId, new AdoBuildInfo(buildId, buildNumber, DateTime.UtcNow, "refs/heads/main"), result, [.. files]));
        }

        public void AddBuildForDefinition(
            int definitionId,
            int buildId,
            string buildNumber,
            params (string ArtifactName, string Path, byte[] Content)[] files)
            => AddBuildForDefinitionWithResult(definitionId, buildId, buildNumber, AdoBuildResult.Succeeded, files);

        public void AddBuildForDefinitionWithResult(
            int definitionId,
            int buildId,
            string buildNumber,
            AdoBuildResult result,
            params (string ArtifactName, string Path, byte[] Content)[] files)
            => AddBuildForDefinitionWithBranchResult(definitionId, buildId, buildNumber, "refs/heads/main", result, files);

        public void AddBuildForDefinitionWithBranch(
            int definitionId,
            int buildId,
            string buildNumber,
            string sourceBranch = "refs/heads/main",
            params (string ArtifactName, string Path, byte[] Content)[] files)
            => AddBuildForDefinitionWithBranchResult(definitionId, buildId, buildNumber, sourceBranch, AdoBuildResult.Succeeded, files);

        public void AddBuildForDefinitionWithBranchResult(
            int definitionId,
            int buildId,
            string buildNumber,
            string sourceBranch,
            AdoBuildResult result,
            params (string ArtifactName, string Path, byte[] Content)[] files)
        {
            _builds.Add((definitionId, new AdoBuildInfo(buildId, buildNumber, DateTime.UtcNow, sourceBranch), result, [.. files]));
        }

        public void SetBuildTimeline(int buildId, params AdoTimelineRecord[] records)
        {
            _timelines[buildId] = records;
        }

        public Task<IReadOnlyList<AdoBuildInfo>> GetSucceededBuildsAsync(
            AdoOrgContext org,
            AdoBuildQuery query,
            CancellationToken cancellationToken = default)
        {
            LastBuildQuery = query;

            if (FailingDefinitionId == query.DefinitionId)
            {
                throw new InvalidOperationException($"Simulated pipeline failure for {query.DefinitionId}.");
            }

            List<AdoBuildResult> requestedResults = query.BuildResults?.Distinct().ToList() ?? [];
            if (requestedResults.Count == 0)
            {
                requestedResults.Add(AdoBuildResult.Succeeded);
            }

            List<AdoBuildInfo> matched = _builds
                .Where(b => b.DefinitionId == query.DefinitionId)
                .Where(b => requestedResults.Contains(b.Result))
                .Select(b => b.Build)
                .Where(b =>
                    string.IsNullOrWhiteSpace(query.BranchName)
                    || string.Equals(NormalizeBranch(query.BranchName), NormalizeBranch(b.SourceBranch), StringComparison.OrdinalIgnoreCase))
                .Where(b =>
                    string.IsNullOrWhiteSpace(query.BuildNumberPattern)
                    || System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(query.BuildNumberPattern, b.BuildNumber))
                .Take(query.Top)
                .ToList();

            return Task.FromResult<IReadOnlyList<AdoBuildInfo>>(matched);
        }

        public Task<IReadOnlyList<AdoTimelineRecord>> GetBuildTimelineAsync(
            AdoOrgContext org,
            string project,
            int buildId,
            CancellationToken cancellationToken = default)
        {
            if (_timelines.TryGetValue(buildId, out IReadOnlyList<AdoTimelineRecord>? timeline))
            {
                return Task.FromResult(timeline);
            }

            return Task.FromResult<IReadOnlyList<AdoTimelineRecord>>([]);
        }

        public Task<AdoArtifactDescriptor?> GetArtifactAsync(
            AdoOrgContext org,
            string project,
            int buildId,
            string artifactName,
            CancellationToken cancellationToken = default)
        {
            if (FailingArtifactBuildId == buildId)
            {
                throw new InvalidOperationException($"Simulated artifact lookup failure for build {buildId}.");
            }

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

        private static string NormalizeBranch(string? branch)
        {
            if (string.IsNullOrWhiteSpace(branch))
            {
                return string.Empty;
            }

            string trimmed = branch.Trim();
            if (trimmed.StartsWith("refs/", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            return $"refs/heads/{trimmed}";
        }
    }
}
