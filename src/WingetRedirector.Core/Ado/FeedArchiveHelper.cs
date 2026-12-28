using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace WingetRedirector.Core.Ado;

internal static class FeedArchiveHelper
{
    public static FeedArchiveKind DetectArchiveKind(string archivePath, string? hintFileName = null)
    {
        if (!string.IsNullOrWhiteSpace(hintFileName))
        {
            string lower = hintFileName.ToLowerInvariant();
            if (lower.EndsWith(".tgz", StringComparison.Ordinal)
                || lower.EndsWith(".tar.gz", StringComparison.Ordinal)
                || lower.EndsWith(".crate", StringComparison.Ordinal))
            {
                return FeedArchiveKind.TarGz;
            }

            if (lower.EndsWith(".zip", StringComparison.Ordinal)
                || lower.EndsWith(".nupkg", StringComparison.Ordinal)
                || lower.EndsWith(".whl", StringComparison.Ordinal))
            {
                return FeedArchiveKind.Zip;
            }
        }

        Span<byte> magic = stackalloc byte[4];
        using FileStream fs = File.OpenRead(archivePath);
        int read = fs.Read(magic);
        if (read >= 2 && magic[0] == 0x1F && magic[1] == 0x8B)
        {
            return FeedArchiveKind.TarGz;
        }

        return FeedArchiveKind.Zip;
    }

    public static async Task<IReadOnlyList<FeedArchiveFileEntry>> ListEntriesAsync(
        string archivePath,
        FeedArchiveKind kind,
        CancellationToken cancellationToken = default)
    {
        if (kind == FeedArchiveKind.Zip)
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            return archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .Select(e => (Raw: e.FullName, Size: (long?)e.Length))
                .Where(x => TryNormalizeEntryPath(x.Raw, out _))
                .Select(x =>
                {
                    TryNormalizeEntryPath(x.Raw, out string norm);
                    return new FeedArchiveFileEntry(norm, x.Size);
                })
                .ToList();
        }

        List<FeedArchiveFileEntry> tarEntries = [];
        await using FileStream fs = File.OpenRead(archivePath);
        await using GZipStream gz = new(fs, CompressionMode.Decompress);
        await using TarReader tar = new(gz);
        while (await tar.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is TarEntry entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                continue;
            }

            if (TryNormalizeEntryPath(entry.Name, out string norm))
            {
                tarEntries.Add(new FeedArchiveFileEntry(norm, entry.Length));
            }
        }

        return tarEntries;
    }

    public static async Task<Stream> OpenEntryStreamAsync(
        string archivePath,
        FeedArchiveKind kind,
        string entryPath,
        IDisposable? leaseToAttach = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeEntryPath(entryPath, out string normalizedTarget))
        {
            leaseToAttach?.Dispose();
            throw new InvalidDataException($"Invalid archive entry path '{entryPath}'.");
        }

        string bareTarget = normalizedTarget.TrimStart('/');

        if (kind == FeedArchiveKind.Zip)
        {
            ZipArchive? archive = null;
            try
            {
                archive = ZipFile.OpenRead(archivePath);
                ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                    !string.IsNullOrEmpty(e.Name)
                    && TryNormalizeEntryPath(e.FullName, out string candidate)
                    && string.Equals(candidate, normalizedTarget, StringComparison.OrdinalIgnoreCase));

                if (entry is null)
                {
                    throw new FileNotFoundException($"Entry '{entryPath}' was not found in archive.", entryPath);
                }

                Stream entryStream = entry.Open();
                return new ArchiveOwnedStream(entryStream, archive, leaseToAttach);
            }
            catch
            {
                archive?.Dispose();
                leaseToAttach?.Dispose();
                throw;
            }
        }

        // For .tar.gz archives, copy the matched entry into a seekable temp-backed or memory stream and release the tar reader.
        try
        {
            await using FileStream fs = File.OpenRead(archivePath);
            await using GZipStream gz = new(fs, CompressionMode.Decompress);
            await using TarReader tar = new(gz);
            while (await tar.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is TarEntry entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                {
                    continue;
                }

                if (!TryNormalizeEntryPath(entry.Name, out string candidate)
                    || !string.Equals(candidate.TrimStart('/'), bareTarget, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry.DataStream is null)
                {
                    return new MemoryStream([], writable: false);
                }

                if (entry.Length <= 8 * 1024 * 1024)
                {
                    var ms = new MemoryStream((int)Math.Max(0, entry.Length));
                    await entry.DataStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
                    ms.Position = 0;
                    return ms;
                }

                string tempFile = Path.Combine(Path.GetTempPath(), $"winget-tar-entry-{Guid.NewGuid():N}");
                try
                {
                    await using (FileStream outFs = new(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await entry.DataStream.CopyToAsync(outFs, cancellationToken).ConfigureAwait(false);
                    }

                    return new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.DeleteOnClose);
                }
                catch
                {
                    try { File.Delete(tempFile); } catch { }
                    throw;
                }
            }

            throw new FileNotFoundException($"Entry '{entryPath}' was not found in archive.", entryPath);
        }
        finally
        {
            leaseToAttach?.Dispose();
        }
    }

    public static bool TryNormalizeEntryPath(string rawPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        string cleaned = rawPath.Replace('\\', '/').Trim();
        while (cleaned.StartsWith("./", StringComparison.Ordinal))
        {
            cleaned = cleaned[2..];
        }

        cleaned = cleaned.TrimStart('/');
        if (string.IsNullOrWhiteSpace(cleaned) || Path.IsPathRooted(cleaned) || cleaned.Contains(':'))
        {
            return false;
        }

        string[] segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return false;
        }

        normalized = "/" + string.Join('/', segments);
        return true;
    }

    public static FeedPackageMetadata? ParseNuspec(string xmlContent)
    {
        try
        {
            XDocument doc = XDocument.Parse(xmlContent);
            XElement? metadata = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");
            if (metadata is null)
            {
                return null;
            }

            string? Get(string name)
            {
                string? value = metadata.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }

            string? title = Get("title") ?? Get("id");
            string? authors = Get("authors") ?? Get("owners");
            string? description = Get("description");
            string? summary = Get("summary") ?? FirstSentenceOrTruncate(description, 200);
            string? projectUrl = Get("projectUrl");
            string? licenseUrl = Get("licenseUrl");
            string? license = Get("license");
            string? tagsRaw = Get("tags");
            List<string>? tags = string.IsNullOrWhiteSpace(tagsRaw)
                ? null
                : tagsRaw.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            List<string>? packageTypes = metadata
                .Elements().FirstOrDefault(e => e.Name.LocalName == "packageTypes")
                ?.Elements().Where(e => e.Name.LocalName == "packageType")
                .Select(e => e.Attribute("name")?.Value?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new FeedPackageMetadata(
                PackageName: title,
                Publisher: authors,
                License: license,
                LicenseUrl: licenseUrl,
                PackageUrl: projectUrl,
                ShortDescription: summary,
                Description: description,
                Tags: tags is { Count: > 0 } ? tags : null,
                PackageTypes: packageTypes is { Count: > 0 } ? packageTypes : null);
        }
        catch
        {
            return null;
        }
    }

    public static FeedPackageMetadata? ParsePackageJson(string jsonContent)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonContent);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? name = TryGetString(root, "name");
            string? description = TryGetString(root, "description");
            string? homepage = TryGetString(root, "homepage");
            string? license = ParseNpmLicense(root);
            string? author = ParseNpmAuthor(root);

            List<string>? keywords = null;
            if (root.TryGetProperty("keywords", out JsonElement kwEl) && kwEl.ValueKind == JsonValueKind.Array)
            {
                keywords = kwEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()?.Trim())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            return new FeedPackageMetadata(
                PackageName: name,
                Publisher: author,
                License: license,
                LicenseUrl: null,
                PackageUrl: homepage,
                ShortDescription: FirstSentenceOrTruncate(description, 200),
                Description: description,
                Tags: keywords is { Count: > 0 } ? keywords : null);
        }
        catch
        {
            return null;
        }
    }

    private static string? ParseNpmLicense(JsonElement root)
    {
        if (!root.TryGetProperty("license", out JsonElement lic))
        {
            return null;
        }

        if (lic.ValueKind == JsonValueKind.String)
        {
            string? s = lic.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        if (lic.ValueKind == JsonValueKind.Object)
        {
            return TryGetString(lic, "type");
        }

        return null;
    }

    private static string? ParseNpmAuthor(JsonElement root)
    {
        if (!root.TryGetProperty("author", out JsonElement author))
        {
            return null;
        }

        if (author.ValueKind == JsonValueKind.String)
        {
            string? s = author.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        if (author.ValueKind == JsonValueKind.Object)
        {
            return TryGetString(author, "name");
        }

        return null;
    }

    private static string? TryGetString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;

    private static string? FirstSentenceOrTruncate(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string singleLine = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (singleLine.Length <= maxLen)
        {
            return singleLine;
        }

        return singleLine[..(maxLen - 3)] + "...";
    }

    private sealed class ArchiveOwnedStream(Stream inner, IDisposable archive, IDisposable? lease) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                archive.Dispose();
                lease?.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            archive.Dispose();
            lease?.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
