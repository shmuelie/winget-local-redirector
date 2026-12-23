using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Inspection;

public sealed class CompositeInstallerInspector
{
    private readonly IReadOnlyList<IInstallerMetadataInspector> _inspectors;

    public CompositeInstallerInspector()
        : this(NullLogger<CompositeInstallerInspector>.Instance)
    {
    }

    public CompositeInstallerInspector(ILogger<CompositeInstallerInspector> logger)
    {
        List<IInstallerMetadataInspector> baseInspectors =
        [
            new MsixMetadataInspector(),
            new MsiMetadataInspector(logger),
            new PeMetadataInspector(logger),
            new FontMetadataInspector(),
        ];

        _inspectors =
        [
            .. baseInspectors,
            new ZipMetadataInspector(baseInspectors, logger),
        ];
    }

    public async Task<InspectedArtifactMetadata> InspectStreamAsync(
        Stream sourceStream,
        string originalFileName,
        InstallerMappingConfig? mapping,
        CancellationToken cancellationToken = default)
    {
        string ext = Path.GetExtension(originalFileName);
        string tempPath = Path.Combine(Path.GetTempPath(), $"winget-inspect-{Guid.NewGuid():N}{ext}");
        try
        {
            long totalBytes = 0;
            byte[] sha256;
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    totalBytes += read;
                }

                sha256 = hasher.GetHashAndReset();
            }

            string sha256Hex = Convert.ToHexStringLower(sha256);
            IInstallerMetadataInspector? inspector = _inspectors
                .FirstOrDefault(i => i.CanInspect(originalFileName, mapping?.InstallerType));

            if (inspector is null)
            {
                return new InspectedArtifactMetadata
                {
                    InstallerSha256 = sha256Hex,
                    SizeBytes = totalBytes,
                    InstallerType = mapping?.InstallerType,
                };
            }

            return await inspector.InspectAsync(
                tempPath,
                originalFileName,
                sha256Hex,
                totalBytes,
                mapping,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
