using System.Security.Cryptography;
using System.Text;

namespace WingetRedirector.Core.Catalog;

public static class ArtifactUrlSignature
{
    public static string Sign(
        string secret,
        string packageIdentifier,
        int buildId,
        string installerKey,
        long expiresUnixSeconds)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secret);
        byte[] payload = Encoding.UTF8.GetBytes($"{packageIdentifier}|{buildId}|{installerKey}|{expiresUnixSeconds}");
        byte[] hmac = HMACSHA256.HashData(keyBytes, payload);
        return Convert.ToHexStringLower(hmac);
    }

    public static bool Verify(
        string secret,
        string packageIdentifier,
        int buildId,
        string installerKey,
        string? sig,
        string? exp)
    {
        if (string.IsNullOrEmpty(sig) || !long.TryParse(exp, out long expiresUnixSeconds))
        {
            return false;
        }

        if (expiresUnixSeconds < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            return false;
        }

        string expected = Sign(secret, packageIdentifier, buildId, installerKey, expiresUnixSeconds);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] providedBytes = Encoding.UTF8.GetBytes(sig);
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public static string SignFeed(
        string secret,
        string packageIdentifier,
        string version,
        string installerKey,
        long expiresUnixSeconds)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secret);
        byte[] payload = Encoding.UTF8.GetBytes($"feed|{packageIdentifier}|{version}|{installerKey}|{expiresUnixSeconds}");
        byte[] hmac = HMACSHA256.HashData(keyBytes, payload);
        return Convert.ToHexStringLower(hmac);
    }

    public static bool VerifyFeed(
        string secret,
        string packageIdentifier,
        string version,
        string installerKey,
        string? sig,
        string? exp)
    {
        if (string.IsNullOrEmpty(sig) || !long.TryParse(exp, out long expiresUnixSeconds))
        {
            return false;
        }

        if (expiresUnixSeconds < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            return false;
        }

        string expected = SignFeed(secret, packageIdentifier, version, installerKey, expiresUnixSeconds);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] providedBytes = Encoding.UTF8.GetBytes(sig);
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public static string SignGitHub(
        string secret,
        string packageIdentifier,
        string releaseTag,
        string installerKey,
        long expiresUnixSeconds)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secret);
        byte[] payload = Encoding.UTF8.GetBytes($"github|{packageIdentifier}|{releaseTag}|{installerKey}|{expiresUnixSeconds}");
        byte[] hmac = HMACSHA256.HashData(keyBytes, payload);
        return Convert.ToHexStringLower(hmac);
    }

    public static bool VerifyGitHub(
        string secret,
        string packageIdentifier,
        string releaseTag,
        string installerKey,
        string? sig,
        string? exp)
    {
        if (string.IsNullOrEmpty(sig) || !long.TryParse(exp, out long expiresUnixSeconds))
        {
            return false;
        }

        if (expiresUnixSeconds < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            return false;
        }

        string expected = SignGitHub(secret, packageIdentifier, releaseTag, installerKey, expiresUnixSeconds);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] providedBytes = Encoding.UTF8.GetBytes(sig);
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public static string SignNuGet(
        string secret,
        string packageIdentifier,
        string version,
        string installerKey,
        long expiresUnixSeconds)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(secret);
        byte[] payload = Encoding.UTF8.GetBytes($"nuget|{packageIdentifier}|{version}|{installerKey}|{expiresUnixSeconds}");
        byte[] hmac = HMACSHA256.HashData(keyBytes, payload);
        return Convert.ToHexStringLower(hmac);
    }

    public static bool VerifyNuGet(
        string secret,
        string packageIdentifier,
        string version,
        string installerKey,
        string? sig,
        string? exp)
    {
        if (string.IsNullOrEmpty(sig) || !long.TryParse(exp, out long expiresUnixSeconds))
        {
            return false;
        }

        if (expiresUnixSeconds < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            return false;
        }

        string expected = SignNuGet(secret, packageIdentifier, version, installerKey, expiresUnixSeconds);
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] providedBytes = Encoding.UTF8.GetBytes(sig);
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }
}
