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
}
