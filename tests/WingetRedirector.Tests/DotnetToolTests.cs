using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Shmuelie.Dsc.Hosting;
using WingetRedirector.Core;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Catalog;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Dsc;
using WingetRedirector.Core.GitHub;
using WingetRedirector.Core.Models;
using WingetRedirector.Core.NuGet;
using WingetRedirector.Server;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class DotnetToolTests : IDisposable
{
    private readonly string _tempDir;

    public DotnetToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "wlr-dotnet-tool-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void DotnetToolInspector_ParsesV1V2SettingsTfmSelectionAndRuntimeConfig()
    {
        const string v1Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <DotNetCliTool Version="1">
              <Commands>
                <Command Name="complog" EntryPoint="Basic.CompilerLog.dll" Runner="dotnet" />
              </Commands>
            </DotNetCliTool>
            """;
        ParsedDotnetToolSettings? v1 = DotnetToolInspector.ParseDotnetToolSettings(v1Xml);
        Assert.NotNull(v1);
        Assert.Equal(1, v1.FormatVersion);
        Assert.Single(v1.Commands);
        Assert.Equal("complog", v1.Commands[0].Name);
        Assert.Equal("Basic.CompilerLog.dll", v1.Commands[0].EntryPoint);
        Assert.Equal("dotnet", v1.Commands[0].Runner);

        const string v2Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <DotNetCliTool Version="2">
              <Commands>
                <Command Name="csharprepl" />
              </Commands>
              <RuntimeIdentifierPackages>
                <RuntimeIdentifierPackage RuntimeIdentifier="win-x64" Id="CSharpRepl.win-x64" />
                <RuntimeIdentifierPackage RuntimeIdentifier="any" Id="CSharpRepl.any" />
                <RuntimeIdentifierPackage RuntimeIdentifier="linux-x64" Id="CSharpRepl.linux-x64" />
              </RuntimeIdentifierPackages>
            </DotNetCliTool>
            """;
        ParsedDotnetToolSettings? v2 = DotnetToolInspector.ParseDotnetToolSettings(v2Xml);
        Assert.NotNull(v2);
        Assert.Equal(2, v2.FormatVersion);
        Assert.Equal(3, v2.RuntimeIdentifierPackages.Count);

        DotnetToolTfmRidEntry[] entries =
        [
            new("net8.0", "any", "/tools/net8.0/any/", "/tools/net8.0/any/DotnetToolSettings.xml"),
            new("net10.0-macos", "any", "/tools/net10.0-macos/any/", "/tools/net10.0-macos/any/DotnetToolSettings.xml"),
            new("net10.0", "any", "/tools/net10.0/any/", "/tools/net10.0/any/DotnetToolSettings.xml"),
        ];
        Assert.Equal("net10.0", DotnetToolInspector.SelectBestEntryForRid(entries)?.TargetFramework);
        Assert.Equal("net8.0", DotnetToolInspector.SelectBestEntryForRid(entries, preferredTfm: "net8.0")?.TargetFramework);

        const string rcMulti = """
            {
              "runtimeOptions": {
                "tfm": "net8.0-windows",
                "frameworks": [
                  { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
                  { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.4" },
                  { "name": "Microsoft.AspNetCore.App", "version": "9.0.1" },
                  { "name": "Microsoft.NETCore.App", "version": "3.1.20" },
                  { "name": "Microsoft.NETCore.App", "version": "11.0.0-rc.1.26500.1" }
                ]
              }
            }
            """;
        IReadOnlyList<PackageDependencyDto> deps = DotnetToolInspector.ParseRuntimeConfigDependencies(rcMulti);
        Assert.Contains(deps, d => d.PackageIdentifier == "Microsoft.DotNet.Runtime.8" && d.MinimumVersion == "8.0.0");
        Assert.Contains(deps, d => d.PackageIdentifier == "Microsoft.DotNet.DesktopRuntime.8" && d.MinimumVersion == "8.0.4");
        Assert.Contains(deps, d => d.PackageIdentifier == "Microsoft.DotNet.AspNetCore.9" && d.MinimumVersion == "9.0.1");
        Assert.Contains(deps, d => d.PackageIdentifier == "Microsoft.DotNet.Runtime.3_1" && d.MinimumVersion == "3.1.20");
        Assert.Contains(deps, d => d.PackageIdentifier == "Microsoft.DotNet.Runtime.Preview" && d.MinimumVersion == "11.0.0-rc.1.26500.1");
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    [InlineData("x86")]
    public void DotnetAppHostBuilder_StampsDeterministicallyAndRejectsTraversal(string arch)
    {
        byte[] host1 = DotnetAppHostBuilder.BuildAppHost(arch, "MyTool.dll");
        byte[] host2 = DotnetAppHostBuilder.BuildAppHost(arch, "MyTool.dll");

        Assert.True(host1.Length > 4096);
        Assert.Equal((byte)'M', host1[0]);
        Assert.Equal((byte)'Z', host1[1]);
        Assert.Equal(host1, host2);

        byte[] needle = Encoding.UTF8.GetBytes("MyTool.dll\0");
        Assert.True(host1.AsSpan().IndexOf(needle) > 0);
        Assert.Equal(-1, host1.AsSpan().IndexOf("c3ab8ff13720e8ad9047dd39466b3c8974e592c2fa383d4a3960714caef0c4f2"u8));

        Assert.Throws<ArgumentException>(() => DotnetAppHostBuilder.BuildAppHost(arch, "../escape.dll"));
    }

    [Fact]
    public async Task NuGetV3Client_StripsAuthorizationHeaderOnCrossHostRedirect()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] sampleNupkg = BuildZipBytes(
        [
            ("sample.nuspec", """
                <?xml version="1.0" encoding="utf-8"?>
                <package><metadata><id>Sample.Tool</id><version>1.0.0</version><authors>Contoso</authors>
                <packageTypes><packageType name="DotnetTool" /></packageTypes></metadata></package>
                """),
            ("tools/net10.0/any/DotnetToolSettings.xml", """
                <DotNetCliTool Version="1"><Commands><Command Name="sample" EntryPoint="Sample.dll" Runner="dotnet" /></Commands></DotNetCliTool>
                """),
        ]);

        string? feedAuthHeader = null;
        string? cdnAuthHeader = null;
        var handler = new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://feed.example.invalid/v3/index.json")
            {
                feedAuthHeader = req.Headers.Authorization?.ToString();
                return JsonResponse("""
                    {
                      "version": "3.0.0",
                      "resources": [
                        { "@id": "https://feed.example.invalid/v3/flat/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "https://feed.example.invalid/v3/search", "@type": "SearchQueryService/3.5.0" }
                      ]
                    }
                    """);
            }

            if (url == "https://feed.example.invalid/v3/flat/sample.tool/1.0.0/sample.tool.1.0.0.nupkg")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://cdn.otherhost.invalid/blobs/sample.1.0.0.nupkg");
                return redirect;
            }

            if (url == "https://cdn.otherhost.invalid/blobs/sample.1.0.0.nupkg")
            {
                cdnAuthHeader = req.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sampleNupkg) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string envVar = "WLR_TEST_NUGET_TOKEN_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(envVar, "secret-token-value");
        try
        {
            using var client = new NuGetV3Client(new FakeGitHubTokenProvider(), NullLogger<NuGetV3Client>.Instance, handler);
            var feed = new NuGetFeedContext("https://feed.example.invalid/v3/index.json", TokenEnvironmentVariable: envVar, UseGhCliAuth: false);
            IReadOnlyList<FeedArchiveFileEntry> files = await client.ListArchiveFilesAsync(feed, "Sample.Tool", "1.0.0", ct);

            Assert.Equal("Bearer secret-token-value", feedAuthHeader);
            Assert.Null(cdnAuthHeader);
            Assert.Contains(files, f => f.Path.Equals("/tools/net10.0/any/DotnetToolSettings.xml", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
        }
    }

    [Fact]
    public async Task NuGetEndpoint_ClassicDotnetTool_ServesAppHostZipWithRuntimeDependencyAndExactSha256()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] toolNupkg = BuildZipBytes(
        [
            ("mytool.nuspec", """
                <?xml version="1.0" encoding="utf-8"?>
                <package><metadata>
                  <id>Contoso.MyTool</id>
                  <version>2.3.4</version>
                  <authors>Contoso</authors>
                  <description>Sample .NET tool</description>
                  <license>MIT</license>
                  <packageTypes><packageType name="DotnetTool" /></packageTypes>
                </metadata></package>
                """),
            ("tools/net10.0/any/DotnetToolSettings.xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <DotNetCliTool Version="1">
                  <Commands>
                    <Command Name="mytool" EntryPoint="MyTool.dll" Runner="dotnet" />
                  </Commands>
                </DotNetCliTool>
                """),
            ("tools/net10.0/any/MyTool.dll", "fake-managed-assembly-bytes"),
            ("tools/net10.0/any/MyTool.runtimeconfig.json", """
                {
                  "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.2" }
                  }
                }
                """),
            // Nested auxiliary runtimeconfig targeting net6.0 must be ignored.
            ("tools/net10.0/any/BuildHost/AuxHost.runtimeconfig.json", """
                {
                  "runtimeOptions": {
                    "framework": { "name": "Microsoft.NETCore.App", "version": "6.0.0" }
                  }
                }
                """),
        ]);

        var nugetHandler = CreateNuGetV3Handler(
            "https://nuget.example.invalid/v3",
            new Dictionary<string, (string Version, string Nuspec, byte[] Nupkg, string[] PackageTypes)>
            {
                ["Contoso.MyTool"] = ("2.3.4", ExtractEntryText(toolNupkg, "mytool.nuspec"), toolNupkg, ["DotnetTool"]),
            });

        var runtimeHandler = CreateWinGetPkgsRuntimeHandler("Microsoft.DotNet.Runtime.10", "10.0.16");

        await using var app = CreateTestApp(
            options =>
            {
                options.CallerHeaderSecret = "top-secret-header";
                options.NuGetPackages.Add(new NuGetPackageConfig
                {
                    PackageIdentifier = "Contoso.MyTool",
                    ServiceIndexUrl = "https://nuget.example.invalid/v3/index.json",
                    NuGetPackageId = "Contoso.MyTool",
                    UseGhCliAuth = false,
                });
            },
            nugetHandler: nugetHandler,
            runtimeHandler: runtimeHandler);
        await app.StartAsync(ct);

        using HttpClient http = app.GetTestClient();
        http.DefaultRequestHeaders.Add("Windows-Package-Manager", "top-secret-header");

        // 1. Command search finds the tool.
        HttpResponseMessage searchResp = await http.PostAsJsonAsync(
            "/manifestSearch",
            new ManifestSearchRequestDto
            {
                Filters =
                [
                    new SearchRequestPackageMatchFilterDto
                    {
                        PackageMatchField = "Command",
                        RequestMatch = new SearchRequestMatchDto { KeyWord = "mytool", MatchType = "CaseInsensitive" },
                    },
                ],
            },
            WinGetJsonContext.Default.ManifestSearchRequestDto,
            ct);
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
        ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync(WinGetJsonContext.Default.ManifestSearchResultDto, ct);
        Assert.Single(searchResult!.Data);
        Assert.Equal("Contoso.MyTool", searchResult.Data[0].PackageIdentifier);

        // 2. Manifest contains x64/arm64/x86 portable zip installers + Microsoft.DotNet.Runtime.10 dependency only.
        ManifestSingleResponseDto? manifest = await http.GetFromJsonAsync(
            "/packageManifests/Contoso.MyTool",
            WinGetJsonContext.Default.ManifestSingleResponseDto,
            ct);
        Assert.NotNull(manifest?.Data);
        PackageVersionDto verDto = Assert.Single(manifest.Data.Versions);
        Assert.Equal("2.3.4", verDto.PackageVersion);
        Assert.Equal(3, verDto.Installers.Count);

        InstallerDto x64 = Assert.Single(verDto.Installers, i => i.Architecture == "x64");
        Assert.Equal("zip", x64.InstallerType);
        Assert.Equal("portable", x64.NestedInstallerType);
        Assert.Equal(["mytool"], x64.Commands);
        NestedInstallerFileDto nested = Assert.Single(x64.NestedInstallerFiles!);
        Assert.Equal("mytool.exe", nested.RelativeFilePath);
        Assert.Equal("mytool", nested.PortableCommandAlias);

        PackageDependencyDto dep = Assert.Single(x64.Dependencies!.PackageDependencies!);
        Assert.Equal("Microsoft.DotNet.Runtime.10", dep.PackageIdentifier);
        Assert.Equal("10.0.2", dep.MinimumVersion);
        Assert.Contains("?sig=", x64.InstallerUrl);

        // 3. Downloading via signed URL (without header!) succeeds and SHA-256 matches InstallerSha256 byte-for-byte.
        using HttpClient anonymousHttp = app.GetTestClient();
        string downloadPathAndQuery = new Uri(x64.InstallerUrl).PathAndQuery;
        byte[] downloadedZip = await anonymousHttp.GetByteArrayAsync(downloadPathAndQuery, ct);
        string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(downloadedZip));
        Assert.Equal(x64.InstallerSha256, actualSha256);

        using var zipMs = new MemoryStream(downloadedZip);
        using var zip = new ZipArchive(zipMs, ZipArchiveMode.Read);
        ZipArchiveEntry? appHostEntry = zip.GetEntry("mytool.exe");
        Assert.NotNull(appHostEntry);
        Assert.NotNull(zip.GetEntry("MyTool.dll"));
        Assert.NotNull(zip.GetEntry("MyTool.runtimeconfig.json"));

        using var ahMs = new MemoryStream();
        await using (Stream s = appHostEntry.Open())
        {
            await s.CopyToAsync(ahMs, ct);
        }
        Assert.True(ahMs.ToArray().AsSpan().IndexOf("MyTool.dll\0"u8) > 0);

        // 4. Same-source dependency resolution: WinGet queries /manifestSearch + /packageManifests for Microsoft.DotNet.Runtime.10.
        HttpResponseMessage depSearch = await http.PostAsJsonAsync(
            "/manifestSearch",
            new ManifestSearchRequestDto
            {
                Filters =
                [
                    new SearchRequestPackageMatchFilterDto
                    {
                        PackageMatchField = "PackageIdentifier",
                        RequestMatch = new SearchRequestMatchDto { KeyWord = "Microsoft.DotNet.Runtime.10", MatchType = "CaseInsensitive" },
                    },
                ],
            },
            WinGetJsonContext.Default.ManifestSearchRequestDto,
            ct);
        Assert.Equal(HttpStatusCode.OK, depSearch.StatusCode);
        ManifestSearchResultDto? depSearchResult = await depSearch.Content.ReadFromJsonAsync(WinGetJsonContext.Default.ManifestSearchResultDto, ct);
        ManifestSearchResponseItemDto runtimeHit = Assert.Single(depSearchResult!.Data);
        Assert.Equal("Microsoft.DotNet.Runtime.10", runtimeHit.PackageIdentifier);
        Assert.Contains("{F4A1CD7C-3760-47CE-B2FD-E0AA2DC6522A}", runtimeHit.Versions[0].ProductCodes!);

        // Unfiltered FetchAllManifests should NOT be cluttered with synthetic Microsoft.DotNet.* packages.
        HttpResponseMessage allSearch = await http.PostAsJsonAsync(
            "/manifestSearch",
            new ManifestSearchRequestDto { FetchAllManifests = true },
            WinGetJsonContext.Default.ManifestSearchRequestDto,
            ct);
        ManifestSearchResultDto? allResult = await allSearch.Content.ReadFromJsonAsync(WinGetJsonContext.Default.ManifestSearchResultDto, ct);
        Assert.DoesNotContain(allResult!.Data, p => p.PackageIdentifier.StartsWith("Microsoft.DotNet.", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FeedSources_AutoDiscoversV2RidPointerTool_SkipsStandaloneRidPackages_AndOmitsDepsForExecutableRunner()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] libNupkg = BuildZipBytes([("lib/net10.0/PureLib.dll", "lib")]);
        byte[] pointerNupkg = BuildZipBytes(
        [
            ("contoso.repl.nuspec", """
                <package><metadata><id>Contoso.Repl</id><version>1.2.0</version><authors>Contoso</authors>
                <packageTypes><packageType name="DotnetTool" /></packageTypes></metadata></package>
                """),
            ("tools/any/any/DotnetToolSettings.xml", """
                <DotNetCliTool Version="2">
                  <Commands><Command Name="repl" /></Commands>
                  <RuntimeIdentifierPackages>
                    <RuntimeIdentifierPackage RuntimeIdentifier="win-x64" Id="Contoso.Repl.win-x64" />
                    <RuntimeIdentifierPackage RuntimeIdentifier="any" Id="Contoso.Repl.any" />
                  </RuntimeIdentifierPackages>
                </DotNetCliTool>
                """),
        ]);
        byte[] winX64Nupkg = BuildZipBytes(
        [
            ("contoso.repl.win-x64.nuspec", """
                <package><metadata><id>Contoso.Repl.win-x64</id><version>1.2.0</version><authors>Contoso</authors>
                <packageTypes><packageType name="DotnetToolRidPackage" /></packageTypes></metadata></package>
                """),
            ("tools/net10.0/win-x64/DotnetToolSettings.xml", """
                <DotNetCliTool Version="1">
                  <Commands><Command Name="repl" EntryPoint="repl.exe" Runner="executable" /></Commands>
                </DotNetCliTool>
                """),
            ("tools/net10.0/win-x64/repl.exe", "MZ-native-aot-binary"),
        ]);
        byte[] anyNupkg = BuildZipBytes(
        [
            ("contoso.repl.any.nuspec", """
                <package><metadata><id>Contoso.Repl.any</id><version>1.2.0</version><authors>Contoso</authors>
                <packageTypes><packageType name="DotnetToolRidPackage" /></packageTypes></metadata></package>
                """),
            ("tools/net10.0/any/DotnetToolSettings.xml", """
                <DotNetCliTool Version="1">
                  <Commands><Command Name="repl" EntryPoint="Repl.dll" Runner="dotnet" /></Commands>
                </DotNetCliTool>
                """),
            ("tools/net10.0/any/Repl.dll", "managed-il"),
            ("tools/net10.0/any/Repl.runtimeconfig.json", """
                {"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}
                """),
        ]);

        var fakeFeedClient = new InMemoryAdoFeedClient();
        fakeFeedClient.AddNuGetPackage("Contoso.PureLib", "1.0.0", libNupkg, null);
        fakeFeedClient.AddNuGetPackage("Contoso.Repl", "1.2.0", pointerNupkg, ["DotnetTool"]);
        fakeFeedClient.AddNuGetPackage("Contoso.Repl.win-x64", "1.2.0", winX64Nupkg, ["DotnetToolRidPackage"]);
        fakeFeedClient.AddNuGetPackage("Contoso.Repl.any", "1.2.0", anyNupkg, ["DotnetToolRidPackage"]);

        await using var app = CreateTestApp(
            options =>
            {
                options.FeedSources.Add(new FeedSourceConfig
                {
                    Feed = "Tools-feed",
                    Protocol = FeedProtocol.NuGet,
                });
            },
            adoFeedClient: fakeFeedClient);
        await app.StartAsync(ct);

        using HttpClient http = app.GetTestClient();
        HttpResponseMessage searchResp = await http.PostAsJsonAsync(
            "/manifestSearch",
            new ManifestSearchRequestDto { FetchAllManifests = true },
            WinGetJsonContext.Default.ManifestSearchRequestDto,
            ct);
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
        ManifestSearchResultDto? searchResult = await searchResp.Content.ReadFromJsonAsync(WinGetJsonContext.Default.ManifestSearchResultDto, ct);

        // Only Contoso.Repl is exposed (PureLib and standalone DotnetToolRidPackage siblings are skipped).
        ManifestSearchResponseItemDto item = Assert.Single(searchResult!.Data);
        Assert.Equal("Contoso.Repl", item.PackageIdentifier);

        ManifestSingleResponseDto? manifest = await http.GetFromJsonAsync(
            "/packageManifests/Contoso.Repl",
            WinGetJsonContext.Default.ManifestSingleResponseDto,
            ct);
        PackageVersionDto ver = Assert.Single(manifest!.Data!.Versions);
        Assert.Equal(3, ver.Installers.Count);

        // win-x64 came from self-contained Runner="executable" -> no .NET runtime dependency!
        InstallerDto x64 = Assert.Single(ver.Installers, i => i.Architecture == "x64");
        Assert.Null(x64.Dependencies);
        Assert.Equal("repl.exe", x64.NestedInstallerFiles![0].RelativeFilePath);

        // arm64 and x86 fell back to Contoso.Repl.any (Runner="dotnet") -> have Microsoft.DotNet.Runtime.10 dependency!
        InstallerDto arm64 = Assert.Single(ver.Installers, i => i.Architecture == "arm64");
        PackageDependencyDto arm64Dep = Assert.Single(arm64.Dependencies!.PackageDependencies!);
        Assert.Equal("Microsoft.DotNet.Runtime.10", arm64Dep.PackageIdentifier);
        Assert.Equal("10.0.0", arm64Dep.MinimumVersion);
    }

    [Fact]
    public async Task DotNetRuntimeCatalogService_FallsBackToDotNetReleasesWhenWinGetPkgsUnavailable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] fakeBurnExe = Encoding.UTF8.GetBytes("fake-dotnet-runtime-burn-installer-x64");
        string expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(fakeBurnExe));

        var handler = new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (url == DotNetRuntimeCatalogService.DotNetReleasesIndexUrl)
            {
                return JsonResponse("""
                    {
                      "releases-index": [
                        {
                          "channel-version": "8.0",
                          "support-phase": "active",
                          "releases.json": "https://builds.dotnet.microsoft.com/dotnet/release-metadata/8.0/releases.json"
                        }
                      ]
                    }
                    """);
            }

            if (url == "https://builds.dotnet.microsoft.com/dotnet/release-metadata/8.0/releases.json")
            {
                return JsonResponse("""
                    {
                      "releases": [
                        {
                          "release-date": "2026-10-13",
                          "runtime": {
                            "version": "8.0.34",
                            "files": [
                              {
                                "name": "dotnet-runtime-win-x64.exe",
                                "rid": "win-x64",
                                "url": "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.34/dotnet-runtime-8.0.34-win-x64.exe"
                              }
                            ]
                          }
                        }
                      ]
                    }
                    """);
            }

            if (url == "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.34/dotnet-runtime-8.0.34-win-x64.exe")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeBurnExe) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var app = CreateTestApp(_ => { }, runtimeHandler: handler);
        await app.StartAsync(ct);

        using HttpClient http = app.GetTestClient();
        ManifestSingleResponseDto? manifest = await http.GetFromJsonAsync(
            "/packageManifests/Microsoft.DotNet.Runtime.8",
            WinGetJsonContext.Default.ManifestSingleResponseDto,
            ct);

        Assert.NotNull(manifest?.Data);
        PackageVersionDto ver = Assert.Single(manifest.Data.Versions);
        Assert.Equal("8.0.34", ver.PackageVersion);
        InstallerDto x64 = Assert.Single(ver.Installers);
        Assert.Equal("x64", x64.Architecture);
        Assert.Equal("burn", x64.InstallerType);
        Assert.Equal(expectedSha256, x64.InstallerSha256);
        Assert.Equal("/quiet", x64.InstallerSwitches?.Silent);
        Assert.NotEmpty(x64.AppsAndFeaturesEntries!);
    }

    [Fact]
    public void DscNuGetResources_AndValidator_SupportCrudAndRejectInsecureUrl()
    {
        string cfgPath = Path.Combine(_tempDir, "dsc-nuget.json");
        using var stdinAdd = new StringReader("""
            {
              "PackageIdentifier": "Contoso.Tool",
              "ServiceIndexUrl": "https://api.nuget.org/v3/index.json",
              "NuGetPackageId": "Contoso.Tool"
            }
            """);
        using var stdoutAdd = new StringWriter();
        using var stderrAdd = new StringWriter();
        int exit = DscCommandRunner.Run(["nuget-package", "set", "--config", cfgPath], cfgPath, stdinAdd, stdoutAdd, stderrAdd, isStdinRedirected: true);
        Assert.Equal(DscHostExitCodes.Success, exit);
        Assert.Equal(string.Empty, stderrAdd.ToString());

        using var stdinSrc = new StringReader("""
            {
              "ServiceIndexUrl": "https://nuget.pkg.github.com/contoso/index.json",
              "PackageNamePattern": "Contoso.*"
            }
            """);
        using var stdoutSrc = new StringWriter();
        using var stderrSrc = new StringWriter();
        int srcExit = DscCommandRunner.Run(["nuget-source", "set", "--config", cfgPath], cfgPath, stdinSrc, stdoutSrc, stderrSrc, isStdinRedirected: true);
        Assert.Equal(DscHostExitCodes.Success, srcExit);

        var validator = new RedirectorOptionsValidator();
        var badOptions = new RedirectorOptions
        {
            NuGetPackages =
            [
                new NuGetPackageConfig
                {
                    PackageIdentifier = "Bad.Tool",
                    ServiceIndexUrl = "http://insecure.example/v3/index.json",
                    NuGetPackageId = "Bad.Tool",
                },
            ],
        };
        Assert.True(validator.Validate(null, badOptions).Failed);
    }

    private Microsoft.AspNetCore.Builder.WebApplication CreateTestApp(
        Action<RedirectorOptions> configureOptions,
        HttpMessageHandler? nugetHandler = null,
        HttpMessageHandler? runtimeHandler = null,
        IAdoFeedClient? adoFeedClient = null)
    {
        string cachePath = Path.Combine(_tempDir, $"cache-{Guid.NewGuid():N}.json");
        return Program.BuildWebApplication(
            [],
            configureBuilder: builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.Configure<RedirectorOptions>(opts =>
                {
                    opts.DefaultOrganization = "https://dev.azure.com/contoso/";
                    opts.MetadataCachePath = cachePath;
                    configureOptions(opts);
                });
                builder.Services.Replace(ServiceDescriptor.Singleton<IGitHubTokenProvider>(new FakeGitHubTokenProvider()));
                if (nugetHandler is not null)
                {
                    builder.Services.Replace(ServiceDescriptor.Singleton<INuGetV3Client>(sp =>
                        new NuGetV3Client(
                            sp.GetRequiredService<IGitHubTokenProvider>(),
                            NullLogger<NuGetV3Client>.Instance,
                            nugetHandler)));
                }

                if (runtimeHandler is not null)
                {
                    builder.Services.Replace(ServiceDescriptor.Singleton(sp =>
                        new DotNetRuntimeCatalogService(
                            sp.GetRequiredService<IMetadataCache>(),
                            sp.GetRequiredService<IGitHubTokenProvider>(),
                            NullLogger<DotNetRuntimeCatalogService>.Instance,
                            runtimeHandler)));
                }

                if (adoFeedClient is not null)
                {
                    builder.Services.Replace(ServiceDescriptor.Singleton(adoFeedClient));
                }
            });
    }

    private static HttpMessageHandler CreateNuGetV3Handler(
        string baseUrl,
        Dictionary<string, (string Version, string Nuspec, byte[] Nupkg, string[] PackageTypes)> packages)
    {
        return new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == $"{baseUrl}/index.json")
            {
                return JsonResponse($$"""
                    {
                      "version": "3.0.0",
                      "resources": [
                        { "@id": "{{baseUrl}}/flat/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "{{baseUrl}}/search", "@type": "SearchQueryService/3.5.0" }
                      ]
                    }
                    """);
            }

            foreach (KeyValuePair<string, (string Version, string Nuspec, byte[] Nupkg, string[] PackageTypes)> kvp in packages)
            {
                string idLower = kvp.Key.ToLowerInvariant();
                string verLower = kvp.Value.Version.ToLowerInvariant();
                if (url == $"{baseUrl}/flat/{idLower}/index.json")
                {
                    return JsonResponse($$"""{"versions":["{{kvp.Value.Version}}"]}""");
                }

                if (url == $"{baseUrl}/flat/{idLower}/{verLower}/{idLower}.nuspec")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(kvp.Value.Nuspec, Encoding.UTF8, "application/xml"),
                    };
                }

                if (url == $"{baseUrl}/flat/{idLower}/{verLower}/{idLower}.{verLower}.nupkg")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(kvp.Value.Nupkg),
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    private static HttpMessageHandler CreateWinGetPkgsRuntimeHandler(string packageId, string version)
    {
        string[] parts = packageId.Split('.');
        string kind = parts[2];
        string channel = parts[3];
        string dirUrl = $"{DotNetRuntimeCatalogService.WinGetPkgsApiBase}/{kind}/{channel}";
        string rawBase = $"{DotNetRuntimeCatalogService.WinGetPkgsRawBase}/{kind}/{channel}/{version}";

        return new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == dirUrl)
            {
                return JsonResponse($$"""[{"name":"{{version}}","type":"dir"}]""");
            }

            if (url == $"{rawBase}/{packageId}.installer.yaml")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""
                        PackageIdentifier: {{packageId}}
                        PackageVersion: {{version}}
                        Scope: machine
                        InstallerSwitches:
                          Silent: /quiet
                        Installers:
                        - Architecture: x64
                          InstallerType: burn
                          InstallerUrl: https://download.microsoft.com/dotnet-runtime-{{version}}-win-x64.exe
                          InstallerSha256: 259DA996C3C0A53E785602978964F4DED48EDA3E108CEF27B3B0C0D8D74BEFA1
                          ProductCode: '{F4A1CD7C-3760-47CE-B2FD-E0AA2DC6522A}'
                          AppsAndFeaturesEntries:
                          - DisplayName: Microsoft .NET Runtime - {{version}} (x64)
                            DisplayVersion: {{version}}.36719
                            ProductCode: '{F4A1CD7C-3760-47CE-B2FD-E0AA2DC6522A}'
                            Publisher: Microsoft Corporation
                        ManifestType: installer
                        ManifestVersion: 1.12.0
                        """, Encoding.UTF8, "text/yaml"),
                };
            }

            if (url == $"{rawBase}/{packageId}.locale.en-US.yaml")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""
                        PackageIdentifier: {{packageId}}
                        PackageVersion: {{version}}
                        PackageLocale: en-US
                        Publisher: Microsoft Corporation
                        PackageName: Microsoft .NET Runtime {{channel}}.0
                        License: MIT
                        ShortDescription: .NET Runtime
                        ManifestType: defaultLocale
                        ManifestVersion: 1.12.0
                        """, Encoding.UTF8, "text/yaml"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static byte[] BuildZipBytes((string Path, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, string content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }

        return ms.ToArray();
    }

    private static string ExtractEntryText(byte[] zipBytes, string entryPath)
    {
        using var ms = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry(entryPath)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class FakeGitHubTokenProvider : IGitHubTokenProvider
    {
        public Task<string?> GetTokenAsync(string apiBaseUrl, string? tokenEnvironmentVariable, bool useGhCliAuth, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
    }

    private sealed class InMemoryAdoFeedClient : IAdoFeedClient
    {
        private readonly Dictionary<string, (FeedPackageVersionInfo Version, byte[] Nupkg, FeedPackageMetadata Meta)> _packages = new(StringComparer.OrdinalIgnoreCase);

        public void AddNuGetPackage(string name, string version, byte[] nupkg, string[]? packageTypes)
        {
            var ver = new FeedPackageVersionInfo(name, FeedProtocol.NuGet, version, version, DateTimeOffset.UtcNow, true, []);
            var meta = new FeedPackageMetadata(name, "Contoso", "MIT", null, null, $"Desc for {name}", null, null, packageTypes);
            _packages[name] = (ver, nupkg, meta);
        }

        public Task<IReadOnlyList<FeedPackageSummary>> ListFeedPackagesAsync(AdoOrgContext org, string? project, string feed, FeedProtocol protocol, string? packageNameQuery, int top, CancellationToken cancellationToken = default)
        {
            List<FeedPackageSummary> list = _packages.Values
                .Select(p => new FeedPackageSummary(p.Version.PackageName, p.Version.PackageName.ToLowerInvariant(), FeedProtocol.NuGet, [p.Version]))
                .ToList();
            return Task.FromResult<IReadOnlyList<FeedPackageSummary>>(list);
        }

        public Task<IReadOnlyList<FeedPackageVersionInfo>> GetPackageVersionsAsync(AdoOrgContext org, string? project, string feed, string feedPackageName, FeedProtocol protocol, bool includePrerelease, bool includeUnlisted, int top, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FeedPackageVersionInfo>>(
                _packages.TryGetValue(feedPackageName, out var item) ? [item.Version] : []);

        public Task<FeedPackageMetadata?> GetPackageMetadataAsync(AdoOrgContext org, string? project, string feed, FeedPackageVersionInfo versionInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(_packages.TryGetValue(versionInfo.PackageName, out var item) ? item.Meta : null);

        public Task<IReadOnlyList<FeedArchiveFileEntry>> ListArchiveFilesAsync(AdoOrgContext org, string? project, string feed, FeedPackageVersionInfo versionInfo, CancellationToken cancellationToken = default)
        {
            byte[] bytes = _packages[versionInfo.PackageName].Nupkg;
            using var ms = new MemoryStream(bytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            List<FeedArchiveFileEntry> entries = zip.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .Select(e => new FeedArchiveFileEntry("/" + e.FullName.Replace('\\', '/').TrimStart('/'), e.Length))
                .ToList();
            return Task.FromResult<IReadOnlyList<FeedArchiveFileEntry>>(entries);
        }

        public Task<FeedArchiveKind> GetArchiveKindAsync(AdoOrgContext org, string? project, string feed, FeedPackageVersionInfo versionInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(FeedArchiveKind.Zip);

        public Task<AdoFileStreamResult> OpenPackageArchiveStreamAsync(AdoOrgContext org, string? project, string feed, FeedPackageVersionInfo versionInfo, CancellationToken cancellationToken = default)
        {
            byte[] bytes = _packages[versionInfo.PackageName].Nupkg;
            return Task.FromResult(new AdoFileStreamResult(new MemoryStream(bytes, writable: false), bytes.Length));
        }

        public Task<AdoFileStreamResult> OpenArchiveEntryStreamAsync(AdoOrgContext org, string? project, string feed, FeedPackageVersionInfo versionInfo, string entryPath, CancellationToken cancellationToken = default)
        {
            byte[] bytes = _packages[versionInfo.PackageName].Nupkg;
            string bare = entryPath.Replace('\\', '/').TrimStart('/');
            using var ms = new MemoryStream(bytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            ZipArchiveEntry entry = zip.Entries.First(e => string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), bare, StringComparison.OrdinalIgnoreCase));
            var outMs = new MemoryStream();
            using (Stream s = entry.Open()) s.CopyTo(outMs);
            outMs.Position = 0;
            return Task.FromResult(new AdoFileStreamResult(outMs, outMs.Length));
        }
    }
}
