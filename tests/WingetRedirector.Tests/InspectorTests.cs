using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using WingetRedirector.Core.Inspection;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class InspectorTests
{
    [Fact]
    public void ComputePackageFamilyName_MatchesWindowsPublisherHash()
    {
        string pfn = MsixMetadataInspector.ComputePackageFamilyName(
            "Contoso.SampleApp",
            "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US");

        Assert.Equal("Contoso.SampleApp_8wekyb3d8bbwe", pfn);
    }

    [Fact]
    public async Task MsixInspector_ExtractsManifestAndSignatureMetadata()
    {
        string publisher = "CN=Contoso, O=Contoso, C=US";
        string manifestXml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                     xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities">
              <Identity Name="Contoso.TestApp" Publisher="{publisher}" Version="2.3.4.0" ProcessorArchitecture="x64" />
              <Properties>
                <DisplayName>Contoso Test App</DisplayName>
                <PublisherDisplayName>Contoso Corp</PublisherDisplayName>
              </Properties>
              <Dependencies>
                <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.22621.0" />
              </Dependencies>
              <Capabilities>
                <Capability Name="internetClient" />
                <rescap:Capability Name="runFullTrust" />
              </Capabilities>
            </Package>
            """;
        byte[] sigBytes = Encoding.UTF8.GetBytes("synthetic-signature-blob");
        string expectedSigSha = Convert.ToHexStringLower(SHA256.HashData(sigBytes));

        await using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry m = zip.CreateEntry("AppxManifest.xml");
            await using (var s = m.Open())
            await using (var w = new StreamWriter(s, Encoding.UTF8))
            {
                await w.WriteAsync(manifestXml);
            }

            ZipArchiveEntry sig = zip.CreateEntry("AppxSignature.p7x");
            await using (var s = sig.Open())
            {
                await s.WriteAsync(sigBytes, TestContext.Current.CancellationToken);
            }
        }

        ms.Position = 0;
        var inspector = new CompositeInstallerInspector();
        InspectedArtifactMetadata meta = await inspector.InspectStreamAsync(
            ms,
            "Contoso.TestApp_2.3.4.0_x64.msix",
            mapping: null,
            TestContext.Current.CancellationToken);

        Assert.Equal("msix", meta.InstallerType);
        Assert.Equal("x64", meta.Architecture);
        Assert.Equal("2.3.4.0", meta.PackageVersion);
        Assert.Equal("Contoso Test App", meta.PackageName);
        Assert.Equal("Contoso Corp", meta.Publisher);
        Assert.Equal("10.0.19041.0", meta.MinimumOSVersion);
        Assert.Equal(MsixMetadataInspector.ComputePackageFamilyName("Contoso.TestApp", publisher), meta.PackageFamilyName);
        Assert.Equal(expectedSigSha, meta.SignatureSha256);
        Assert.Contains("internetClient", meta.Capabilities!);
        Assert.Contains("runFullTrust", meta.RestrictedCapabilities!);
    }

    [Fact]
    public async Task DeterministicZipAndZipInspector_ProducesIdenticalHashesAndNestedMetadata()
    {
        byte[] nestedExe = File.ReadAllBytes(typeof(InspectorTests).Assembly.Location);

        List<DeterministicZipInput> inputsA =
        [
            new("sub/readme.txt", _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("hello")))),
            new("app/tool.exe", _ => Task.FromResult<Stream>(new MemoryStream(nestedExe))),
        ];

        List<DeterministicZipInput> inputsB =
        [
            new("app\\tool.exe", _ => Task.FromResult<Stream>(new MemoryStream(nestedExe))),
            new("sub\\readme.txt", _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("hello")))),
        ];

        CancellationToken ct = TestContext.Current.CancellationToken;
        (string hashA, long sizeA) = await DeterministicZipBuilder.ComputeHashAndSizeAsync(inputsA, ct);
        (string hashB, long sizeB) = await DeterministicZipBuilder.ComputeHashAndSizeAsync(inputsB, ct);

        Assert.Equal(hashA, hashB);
        Assert.Equal(sizeA, sizeB);

        await using var zipStream = new MemoryStream();
        await DeterministicZipBuilder.WriteDeterministicZipAsync(zipStream, inputsA, ct);
        zipStream.Position = 0;

        var inspector = new CompositeInstallerInspector();
        InspectedArtifactMetadata meta = await inspector.InspectStreamAsync(zipStream, "tool.zip", new()
        {
            ArtifactName = "drop",
            InstallerType = "zip",
            NestedInstallerType = "portable",
        }, ct);

        Assert.Equal(hashA, meta.InstallerSha256);
        Assert.Equal("zip", meta.InstallerType);
        Assert.Equal("portable", meta.NestedInstallerType);
        Assert.NotNull(meta.NestedInstallerFiles);
        Assert.Equal("app/tool.exe", meta.NestedInstallerFiles![0].RelativeFilePath);
        Assert.Equal("neutral", meta.Architecture);
    }

    [Fact]
    public async Task MsiInspector_HandlesNonMsiGracefullyWithoutThrowing()
    {
        var msiInspector = new MsiMetadataInspector();
        Assert.True(msiInspector.CanInspect("installer.msi", null));
        Assert.True(msiInspector.CanInspect("setup.wix", "wix"));

        string tempPath = Path.Combine(Path.GetTempPath(), $"invalid-{Guid.NewGuid():N}.msi");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            await File.WriteAllBytesAsync(tempPath, Encoding.ASCII.GetBytes("not-a-valid-msi"), ct);
            InspectedArtifactMetadata meta = await msiInspector.InspectAsync(tempPath, "installer.msi", new string('a', 64), 15, null, ct);
            Assert.Equal("msi", meta.InstallerType);
            Assert.Equal(new string('a', 64), meta.InstallerSha256);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }
}
