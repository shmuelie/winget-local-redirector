using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.ApplicationInstallationAndServicing;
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
        byte[] nestedExe = File.ReadAllBytes(typeof(CompositeInstallerInspector).Assembly.Location);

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

    [Fact]
    public async Task DeterministicZipBuilder_ProducesIdenticalBytesAcrossDifferentReadChunkSizes()
    {
        byte[] payload = File.ReadAllBytes(typeof(InspectorTests).Assembly.Location);
        CancellationToken ct = TestContext.Current.CancellationToken;

        await using var zipSmallChunks = new MemoryStream();
        await DeterministicZipBuilder.WriteDeterministicZipAsync(
            zipSmallChunks,
            [new("app/tool.dll", _ => Task.FromResult<Stream>(new MaxReadChunkStream(payload, maxChunkSize: 137)))],
            ct);

        await using var zipLargeChunks = new MemoryStream();
        await DeterministicZipBuilder.WriteDeterministicZipAsync(
            zipLargeChunks,
            [new("app/tool.dll", _ => Task.FromResult<Stream>(new MaxReadChunkStream(payload, maxChunkSize: 81920)))],
            ct);

        Assert.Equal(zipLargeChunks.ToArray(), zipSmallChunks.ToArray());
    }

    [Fact]
    public async Task DeterministicZipBuilder_CancelsProducerWhenDestinationThrowsWithoutHanging()
    {
        byte[] largeChunk = new byte[256 * 1024];
        new Random(42).NextBytes(largeChunk);
        List<DeterministicZipInput> inputs =
        [
            new("big1.bin", _ => Task.FromResult<Stream>(new MemoryStream(largeChunk))),
            new("big2.bin", _ => Task.FromResult<Stream>(new MemoryStream(largeChunk))),
            new("big3.bin", _ => Task.FromResult<Stream>(new MemoryStream(largeChunk))),
        ];

        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var failingDest = new ThrowingWriteStream();
        await Assert.ThrowsAsync<IOException>(async () =>
            await DeterministicZipBuilder.WriteDeterministicZipAsync(failingDest, inputs, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Fact]
    public async Task MsiInspector_ExtractsRealMsiPropertiesAndArpEntry()
    {
        string tempMsi = Path.Combine(Path.GetTempPath(), $"real-test-{Guid.NewGuid():N}.msi");
        try
        {
            CreateSampleMsi(tempMsi);

            await using FileStream fs = File.OpenRead(tempMsi);
            var inspector = new CompositeInstallerInspector();
            InspectedArtifactMetadata meta = await inspector.InspectStreamAsync(
                fs,
                "contoso.msi",
                mapping: null,
                TestContext.Current.CancellationToken);

            Assert.Equal("msi", meta.InstallerType);
            Assert.Equal("{11111111-2222-3333-4444-555555555555}", meta.ProductCode);
            Assert.Equal("{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}", meta.UpgradeCode);
            Assert.Equal("3.4.5", meta.PackageVersion);
            Assert.Equal("Contoso MSI Product", meta.PackageName);
            Assert.Equal("Contoso Inc", meta.Publisher);
            Assert.NotNull(meta.AppsAndFeaturesEntries);
            Assert.Single(meta.AppsAndFeaturesEntries!);
        }
        finally
        {
            if (File.Exists(tempMsi))
            {
                File.Delete(tempMsi);
            }
        }
    }

    [Fact]
    public async Task FontInspectorAndZipInspector_DetectStandaloneAndNestedFonts()
    {
        byte[] fakeFontBytes = Encoding.UTF8.GetBytes("synthetic-opentype-font");
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(fakeFontBytes));
        CancellationToken ct = TestContext.Current.CancellationToken;
        var inspector = new CompositeInstallerInspector();

        await using (var fontStream = new MemoryStream(fakeFontBytes))
        {
            InspectedArtifactMetadata meta = await inspector.InspectStreamAsync(fontStream, "ContosoSans-Regular.ttf", mapping: null, ct);
            Assert.Equal("font", meta.InstallerType);
            Assert.Equal("neutral", meta.Architecture);
            Assert.Equal(expectedSha, meta.InstallerSha256);
        }

        await using (var zipStream = new MemoryStream())
        {
            await DeterministicZipBuilder.WriteDeterministicZipAsync(
                zipStream,
                [new("fonts/ContosoSans-Bold.otf", _ => Task.FromResult<Stream>(new MemoryStream(fakeFontBytes)))],
                ct);
            zipStream.Position = 0;

            InspectedArtifactMetadata zipMeta = await inspector.InspectStreamAsync(zipStream, "ContosoSans.zip", mapping: null, ct);
            Assert.Equal("zip", zipMeta.InstallerType);
            Assert.Equal("font", zipMeta.NestedInstallerType);
            Assert.Equal("neutral", zipMeta.Architecture);
            Assert.NotNull(zipMeta.NestedInstallerFiles);
            Assert.Equal("fonts/ContosoSans-Bold.otf", zipMeta.NestedInstallerFiles![0].RelativeFilePath);
        }
    }

    [Fact]
    public async Task ZipInspector_ThrowsWhenConfiguredNestedInstallerFileIsMissing()
    {
        await using var zipStream = new MemoryStream();
        await DeterministicZipBuilder.WriteDeterministicZipAsync(
            zipStream,
            [new("other.txt", _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("hi"))))],
            TestContext.Current.CancellationToken);
        zipStream.Position = 0;

        var inspector = new CompositeInstallerInspector();
        await Assert.ThrowsAsync<FileNotFoundException>(() => inspector.InspectStreamAsync(
            zipStream,
            "missing-nested.zip",
            new()
            {
                ArtifactName = "drop",
                InstallerType = "zip",
                NestedInstallerType = "portable",
                NestedInstallerFiles = [new() { RelativeFilePath = "missing/tool.exe" }],
            },
            TestContext.Current.CancellationToken));
    }

    private static unsafe void CreateSampleMsi(string tempMsi)
    {
        MSIHANDLE db = default;
        fixed (char* pathPtr = tempMsi)
        {
            uint status = PInvoke.MsiOpenDatabase(new PCWSTR(pathPtr), new PCWSTR((char*)PInvoke.MSIDBOPEN_CREATE), &db);
            Assert.Equal(0u, status);
        }

        try
        {
            ExecSql(db, "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` LONGCHAR NOT NULL PRIMARY KEY `Property`)");
            ExecSql(db, "INSERT INTO `Property` (`Property`, `Value`) VALUES ('ProductCode', '{11111111-2222-3333-4444-555555555555}')");
            ExecSql(db, "INSERT INTO `Property` (`Property`, `Value`) VALUES ('UpgradeCode', '{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}')");
            ExecSql(db, "INSERT INTO `Property` (`Property`, `Value`) VALUES ('ProductVersion', '3.4.5')");
            ExecSql(db, "INSERT INTO `Property` (`Property`, `Value`) VALUES ('ProductName', 'Contoso MSI Product')");
            ExecSql(db, "INSERT INTO `Property` (`Property`, `Value`) VALUES ('Manufacturer', 'Contoso Inc')");
            Assert.Equal(0u, PInvoke.MsiDatabaseCommit(db));
        }
        finally
        {
            _ = PInvoke.MsiCloseHandle(db);
        }
    }

    private static unsafe void ExecSql(MSIHANDLE db, string sql)
    {
        MSIHANDLE view = default;
        fixed (char* sqlPtr = sql)
        {
            Assert.Equal(0u, PInvoke.MsiDatabaseOpenView(db, new PCWSTR(sqlPtr), &view));
        }

        try
        {
            Assert.Equal(0u, PInvoke.MsiViewExecute(view, default(MSIHANDLE)));
        }
        finally
        {
            _ = PInvoke.MsiCloseHandle(view);
        }
    }

    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Simulated disk full.");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromException(new IOException("Simulated disk full."));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("Simulated disk full."));
    }

    private sealed class MaxReadChunkStream(byte[] data, int maxChunkSize) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = data.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            int take = Math.Min(remaining, Math.Min(count, maxChunkSize));
            data.AsSpan(_offset, take).CopyTo(buffer.AsSpan(offset, take));
            _offset += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int remaining = data.Length - _offset;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            int take = Math.Min(remaining, Math.Min(buffer.Length, maxChunkSize));
            data.AsSpan(_offset, take).CopyTo(buffer.Span[..take]);
            _offset += take;
            return ValueTask.FromResult(take);
        }
    }
}
