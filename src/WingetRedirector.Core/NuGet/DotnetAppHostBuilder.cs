using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;

namespace WingetRedirector.Core.NuGet;

internal static class DotnetAppHostBuilder
{
    // Standard 1024-byte UTF-8 app binary path placeholder in Microsoft.NETCore.App.Host apphost.exe (SHA-256 of "foobar").
    private static readonly byte[] PlaceholderBytes =
        "c3ab8ff13720e8ad9047dd39466b3c8974e592c2fa383d4a3960714caef0c4f2"u8.ToArray();

    private const int MaxPlaceholderBytes = 1024;

    private static readonly ConcurrentDictionary<string, (byte[] Template, int PlaceholderOffset)> TemplateCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedArchitecture(string? architecture)
        => NormalizeArchitecture(architecture) is not null;

    public static byte[] BuildAppHost(string architecture, string entryPointRelativePath)
    {
        string? normalizedArch = NormalizeArchitecture(architecture)
            ?? throw new ArgumentException($"Unsupported AppHost architecture '{architecture}'. Expected x64, arm64, or x86.", nameof(architecture));

        if (string.IsNullOrWhiteSpace(entryPointRelativePath))
        {
            throw new ArgumentException("Entry point relative path is required.", nameof(entryPointRelativePath));
        }

        string cleanedPath = entryPointRelativePath.Replace('/', '\\').Trim();
        if (Path.IsPathRooted(cleanedPath)
            || cleanedPath.Contains(':')
            || cleanedPath.Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(s => s is "." or ".."))
        {
            throw new ArgumentException($"Invalid relative entry point path '{entryPointRelativePath}'.", nameof(entryPointRelativePath));
        }

        byte[] pathBytes = Encoding.UTF8.GetBytes(cleanedPath);
        if (pathBytes.Length >= MaxPlaceholderBytes)
        {
            throw new ArgumentException(
                $"Entry point path '{entryPointRelativePath}' exceeds maximum AppHost placeholder length ({MaxPlaceholderBytes - 1} UTF-8 bytes).",
                nameof(entryPointRelativePath));
        }

        (byte[] template, int offset) = TemplateCache.GetOrAdd(normalizedArch, LoadTemplate);
        byte[] result = new byte[template.Length];
        Buffer.BlockCopy(template, 0, result, 0, template.Length);

        // Zero the existing placeholder marker, then stamp the null-terminated UTF-8 entry point path.
        Array.Clear(result, offset, PlaceholderBytes.Length);
        Buffer.BlockCopy(pathBytes, 0, result, offset, pathBytes.Length);
        result[offset + pathBytes.Length] = 0;

        return result;
    }

    private static (byte[] Template, int PlaceholderOffset) LoadTemplate(string normalizedArch)
    {
        string resourceName = $"WingetRedirector.Core.NuGet.AppHosts.apphost-win-{normalizedArch}.exe.gz";
        using Stream? stream = typeof(DotnetAppHostBuilder).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded .NET AppHost template '{resourceName}' was not found.");

        using var gz = new GZipStream(stream, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        byte[] template = ms.ToArray();

        int offset = template.AsSpan().IndexOf(PlaceholderBytes);
        if (offset < 0 || offset + MaxPlaceholderBytes > template.Length)
        {
            throw new InvalidOperationException($"Embedded .NET AppHost template '{resourceName}' does not contain a valid entry-point placeholder.");
        }

        return (template, offset);
    }

    private static string? NormalizeArchitecture(string? arch) => arch?.Trim().ToLowerInvariant() switch
    {
        "x64" or "win-x64" => "x64",
        "arm64" or "win-arm64" => "arm64",
        "x86" or "win-x86" => "x86",
        _ => null,
    };
}
