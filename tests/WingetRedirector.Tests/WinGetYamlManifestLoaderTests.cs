using WingetRedirector.Core.Catalog;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class WinGetYamlManifestLoaderTests
{
    [Fact]
    public void ParseDocuments_MergesMultiFileYamlManifests()
    {
        string versionYaml = """
            PackageIdentifier: Contoso.CliTool
            PackageVersion: 1.2.3
            DefaultLocale: en-US
            ManifestType: version
            ManifestVersion: 1.9.0
            """;

        string localeYaml = """
            PackageIdentifier: Contoso.CliTool
            PackageVersion: 1.2.3
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Contoso CLI Tool
            License: MIT
            ShortDescription: A portable CLI tool from Contoso
            Tags:
              - cli
              - tools
            ManifestType: defaultLocale
            ManifestVersion: 1.9.0
            """;

        string installerYaml = """
            PackageIdentifier: Contoso.CliTool
            PackageVersion: 1.2.3
            InstallerType: zip
            NestedInstallerType: portable
            Installers:
              - Architecture: x64
                NestedInstallerFiles:
                  - RelativeFilePath: bin/contoso.exe
                    PortableCommandAlias: contoso
            ManifestType: installer
            ManifestVersion: 1.9.0
            """;

        ParsedWinGetYamlManifest parsed = WinGetYamlManifestLoader.ParseDocuments([versionYaml, localeYaml, installerYaml]);

        Assert.Equal("Contoso.CliTool", parsed.PackageIdentifier);
        Assert.Equal("1.2.3", parsed.PackageVersion);
        Assert.Equal("Contoso", parsed.Publisher);
        Assert.Equal("Contoso CLI Tool", parsed.PackageName);
        Assert.Equal("MIT", parsed.License);
        Assert.NotNull(parsed.Tags);
        Assert.Equal(["cli", "tools"], parsed.Tags!);
        Assert.Single(parsed.Installers);
        Assert.Equal("zip", parsed.Installers[0].InstallerType);
        Assert.Equal("portable", parsed.Installers[0].NestedInstallerType);
        Assert.Equal("x64", parsed.Installers[0].Architecture);
        Assert.Equal("contoso", parsed.Installers[0].NestedInstallerFiles![0].PortableCommandAlias);
    }

    [Fact]
    public void ParseManifestFilesGroupedByPackage_SupportsMixedYamlAndRestJson()
    {
        string yaml = """
            PackageIdentifier: Contoso.YamlPkg
            PackageVersion: 1.0.0
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: YAML Package
            License: MIT
            ShortDescription: YAML package
            ManifestType: singleton
            ManifestVersion: 1.9.0
            Installers:
              - Architecture: x64
                InstallerType: msi
                InstallerUrl: https://ci.example/App_x64.msi
                InstallerSha256: 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef
            """;

        string json = """
            {
              "Data": {
                "PackageIdentifier": "Contoso.JsonPkg",
                "Versions": [
                  {
                    "PackageVersion": "2.1.0",
                    "DefaultLocale": {
                      "PackageLocale": "en-US",
                      "Publisher": "Contoso",
                      "PackageName": "JSON Package",
                      "License": "MIT",
                      "ShortDescription": "REST JSON package"
                    },
                    "Installers": [
                      {
                        "InstallerSha256": "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
                        "InstallerUrl": "drop/App_arm64.exe",
                        "Architecture": "arm64",
                        "InstallerType": "exe"
                      }
                    ]
                  }
                ]
              }
            }
            """;

        IReadOnlyList<ParsedWinGetYamlManifest> grouped = WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage(
        [
            ("Contoso.YamlPkg.yaml", yaml),
            ("Contoso.JsonPkg.json", json),
        ]);

        Assert.Equal(2, grouped.Count);
        ParsedWinGetYamlManifest yamlPkg = Assert.Single(grouped, m => m.PackageIdentifier == "Contoso.YamlPkg");
        Assert.Equal("1.0.0", yamlPkg.PackageVersion);
        Assert.Equal("https://ci.example/App_x64.msi", yamlPkg.Installers[0].InstallerUrl);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", yamlPkg.Installers[0].InstallerSha256);

        ParsedWinGetYamlManifest jsonPkg = Assert.Single(grouped, m => m.PackageIdentifier == "Contoso.JsonPkg");
        Assert.Equal("2.1.0", jsonPkg.PackageVersion);
        Assert.Equal("JSON Package", jsonPkg.PackageName);
        Assert.Equal("drop/App_arm64.exe", jsonPkg.Installers[0].InstallerUrl);
    }

    [Fact]
    public void ParseManifestFilesGroupedByPackage_SkipsNonManifestJsonAndSeparatesMultipleVersions()
    {
        string runtimeConfig = """
            {
              "runtimeOptions": {
                "tfm": "net10.0"
              }
            }
            """;

        string v1Yaml = """
            PackageIdentifier: Contoso.Dual
            PackageVersion: 1.0.0
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Dual App
            License: MIT
            ShortDescription: v1
            ManifestType: singleton
            ManifestVersion: 1.9.0
            Installers:
              - Architecture: x64
                InstallerType: exe
                InstallerUrl: v1/app.exe
            """;

        string v2Yaml = """
            PackageIdentifier: Contoso.Dual
            PackageVersion: 2.0.0
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Dual App
            License: MIT
            ShortDescription: v2
            ManifestType: singleton
            ManifestVersion: 1.9.0
            Installers:
              - Architecture: x64
                InstallerType: exe
                InstallerUrl: v2/app.exe
            """;

        string jsonUnsignedCodes = """
            {
              "PackageIdentifier": "Contoso.UnsignedCodes",
              "Versions": [
                {
                  "PackageVersion": "1.0.0",
                  "DefaultLocale": {
                    "PackageLocale": "en-US",
                    "Publisher": "Contoso",
                    "PackageName": "Unsigned Codes",
                    "License": "MIT",
                    "ShortDescription": "Tests unsigned 32-bit return codes"
                  },
                  "Installers": [
                    {
                      "InstallerSha256": "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
                      "InstallerUrl": "app.exe",
                      "Architecture": "x64",
                      "InstallerType": "exe",
                      "InstallerSuccessCodes": [4294967295, -2147483648],
                      "ExpectedReturnCodes": [
                        { "InstallerReturnCode": 4294967295, "ReturnResponse": "custom" }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        IReadOnlyList<ParsedWinGetYamlManifest> grouped = WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage(
        [
            ("app.runtimeconfig.json", runtimeConfig),
            ("Contoso.Dual.v1.yaml", v1Yaml),
            ("Contoso.Dual.v2.yaml", v2Yaml),
            ("Contoso.UnsignedCodes.json", jsonUnsignedCodes),
        ]);

        Assert.Equal(3, grouped.Count);
        ParsedWinGetYamlManifest v1 = Assert.Single(grouped, m => m.PackageIdentifier == "Contoso.Dual" && m.PackageVersion == "1.0.0");
        Assert.Single(v1.Installers);
        Assert.Equal("v1/app.exe", v1.Installers[0].InstallerUrl);

        ParsedWinGetYamlManifest v2 = Assert.Single(grouped, m => m.PackageIdentifier == "Contoso.Dual" && m.PackageVersion == "2.0.0");
        Assert.Single(v2.Installers);
        Assert.Equal("v2/app.exe", v2.Installers[0].InstallerUrl);

        ParsedWinGetYamlManifest codes = Assert.Single(grouped, m => m.PackageIdentifier == "Contoso.UnsignedCodes");
        Assert.Equal([4294967295L, -2147483648L], codes.Installers[0].InstallerSuccessCodes!);
        Assert.Equal(4294967295L, codes.Installers[0].ExpectedReturnCodes![0].InstallerReturnCode);
    }

    [Fact]
    public void ParseDocuments_SupportsWinGet112FontAnd128DesiredStateConfiguration()
    {
        string yaml128 = """
            PackageIdentifier: Contoso.DscApp
            PackageVersion: 2.0.0
            PackageLocale: en-US
            Publisher: Contoso
            PackageName: Contoso DSC App
            License: MIT
            ShortDescription: App with DSC v3 and PowerShell DSC resources
            ManifestType: singleton
            ManifestVersion: 1.28.0
            DesiredStateConfiguration:
              DSCv3:
                Resources:
                  - Type: Contoso.DscApp/Settings
              PowerShell:
                - RepositoryUrl: https://www.powershellgallery.com/api/v2
                  ModuleName: Contoso.Dsc
                  Resources:
                    - Name: ContosoSetting
            Installers:
              - Architecture: x64
                InstallerType: msix
                InstallerUrl: https://ci.example/Contoso.DscApp_x64.msix
              - Architecture: neutral
                InstallerType: font
                InstallerUrl: https://ci.example/ContosoSans.ttf
                DesiredStateConfiguration:
                  DSCv3:
                    Resources:
                      - Type: Contoso.DscApp/FontConfig
            """;

        ParsedWinGetYamlManifest parsed = WinGetYamlManifestLoader.ParseYaml(yaml128);
        Assert.Equal("Contoso.DscApp", parsed.PackageIdentifier);
        Assert.Equal(2, parsed.Installers.Count);

        // First installer inherits root DesiredStateConfiguration.
        Assert.Equal("msix", parsed.Installers[0].InstallerType);
        Assert.NotNull(parsed.Installers[0].DesiredStateConfiguration);
        Assert.Equal("Contoso.DscApp/Settings", parsed.Installers[0].DesiredStateConfiguration!.DSCv3!.Resources[0].Type);
        Assert.Equal("Contoso.Dsc", parsed.Installers[0].DesiredStateConfiguration!.PowerShell![0].ModuleName);
        Assert.Equal("ContosoSetting", parsed.Installers[0].DesiredStateConfiguration!.PowerShell![0].Resources[0].Name);

        // Second installer uses font type and overrides DesiredStateConfiguration.
        Assert.Equal("font", parsed.Installers[1].InstallerType);
        Assert.Equal("Contoso.DscApp/FontConfig", parsed.Installers[1].DesiredStateConfiguration!.DSCv3!.Resources[0].Type);
        Assert.Null(parsed.Installers[1].DesiredStateConfiguration!.PowerShell);

        // Verify REST JSON manifest pass-through preserves DesiredStateConfiguration and font NestedInstallerType.
        string restJson128 = """
            {
              "PackageIdentifier": "Contoso.FontPack",
              "Versions": [
                {
                  "PackageVersion": "1.0.0",
                  "DefaultLocale": {
                    "PackageLocale": "en-US",
                    "Publisher": "Contoso",
                    "PackageName": "Contoso Font Pack",
                    "License": "OFL-1.1",
                    "ShortDescription": "Zipped font family"
                  },
                  "Installers": [
                    {
                      "InstallerSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                      "InstallerUrl": "fonts.zip",
                      "Architecture": "neutral",
                      "InstallerType": "zip",
                      "NestedInstallerType": "font",
                      "NestedInstallerFiles": [{ "RelativeFilePath": "ContosoSans.otf" }],
                      "DesiredStateConfiguration": {
                        "DSCv3": {
                          "Resources": [{ "Type": "Contoso.Fonts/Family" }]
                        }
                      }
                    }
                  ]
                }
              ]
            }
            """;

        IReadOnlyList<ParsedWinGetYamlManifest> jsonParsed = WinGetYamlManifestLoader.ParseManifestFilesGroupedByPackage([("Contoso.FontPack.json", restJson128)]);
        ParsedWinGetYamlManifest fontPack = Assert.Single(jsonParsed);
        Assert.Equal("font", fontPack.Installers[0].NestedInstallerType);
        Assert.Equal("Contoso.Fonts/Family", fontPack.Installers[0].DesiredStateConfiguration!.DSCv3!.Resources[0].Type);
    }
}
