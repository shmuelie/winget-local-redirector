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
}
