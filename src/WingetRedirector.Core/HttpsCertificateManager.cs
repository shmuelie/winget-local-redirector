using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;

namespace WingetRedirector.Core;

public enum HttpsCertificateStatus
{
    Missing = 0,
    PresentButUntrusted = 1,
    Trusted = 2,
    CustomConfigured = 3,
}

public sealed record HttpsCertificateCheckResult(
    HttpsCertificateStatus Status,
    string? Thumbprint = null,
    DateTimeOffset? NotAfter = null);

public enum HttpsCertificateInstallStatus
{
    Succeeded = 0,
    AlreadyTrusted = 1,
    Cancelled = 2,
    Failed = 3,
}

public sealed record HttpsCertificateInstallResult(
    HttpsCertificateInstallStatus Status,
    string Message);

public interface IHttpsCertificateStore
{
    IReadOnlyList<X509Certificate2> GetPersonalCertificates();

    IReadOnlySet<string> GetTrustedRootThumbprints();

    void AddPersonalCertificate(X509Certificate2 certificate);

    void AddTrustedRootCertificate(X509Certificate2 publicCertificate);
}

public sealed class WindowsHttpsCertificateStore : IHttpsCertificateStore
{
    public IReadOnlyList<X509Certificate2> GetPersonalCertificates()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        List<X509Certificate2> certs = new(store.Certificates.Count);
        foreach (X509Certificate2 cert in store.Certificates)
        {
            certs.Add(cert);
        }
        return certs;
    }

    public IReadOnlySet<string> GetTrustedRootThumbprints()
    {
        HashSet<string> thumbprints = new(StringComparer.OrdinalIgnoreCase);
        foreach (StoreLocation location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            try
            {
                using var rootStore = new X509Store(StoreName.Root, location);
                rootStore.Open(OpenFlags.ReadOnly);
                foreach (X509Certificate2 cert in rootStore.Certificates)
                {
                    thumbprints.Add(cert.Thumbprint);
                    cert.Dispose();
                }
            }
            catch (CryptographicException)
            {
            }
        }

        return thumbprints;
    }

    public void AddPersonalCertificate(X509Certificate2 certificate)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(certificate);
    }

    public void AddTrustedRootCertificate(X509Certificate2 publicCertificate)
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(publicCertificate);
    }
}

public sealed class HttpsCertificateManager
{
    public const string AspNetDevCertOid = "1.3.6.1.4.1.311.84.1.1";
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private const string FriendlyNameValue = "ASP.NET Core HTTPS development certificate";
    private const int HResultErrorCancelled = unchecked((int)0x800704C7);
    private const int DotNetDevCertsUserDeclinedExitCode = 5;

    private readonly IHttpsCertificateStore _store;
    private readonly IExternalProcessRunner _processRunner;
    private readonly Func<DateTimeOffset> _utcNow;

    public HttpsCertificateManager(
        IHttpsCertificateStore? store = null,
        IExternalProcessRunner? processRunner = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _store = store ?? new WindowsHttpsCertificateStore();
        _processRunner = processRunner ?? new WindowsExternalProcessRunner();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public static bool HasCustomKestrelCertificate(IConfiguration? configuration)
    {
        if (configuration is null)
        {
            return false;
        }

        if (HasCertificateSpec(configuration.GetSection("Kestrel:Certificates:Default")))
        {
            return true;
        }

        foreach (IConfigurationSection endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            if (HasCertificateSpec(endpoint.GetSection("Certificate")))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsUsableAspNetDevCertificate(X509Certificate2 certificate, DateTimeOffset now)
        => certificate.HasPrivateKey
            && certificate.NotBefore.ToUniversalTime() <= now
            && certificate.NotAfter.ToUniversalTime() >= now
            && certificate.Extensions.OfType<X509Extension>().Any(e => e.Oid?.Value == AspNetDevCertOid);

    public HttpsCertificateCheckResult Inspect(IConfiguration? configuration = null)
    {
        if (HasCustomKestrelCertificate(configuration))
        {
            return new HttpsCertificateCheckResult(HttpsCertificateStatus.CustomConfigured);
        }

        using X509Certificate2? cert = FindAspNetDevCertificate(out bool isTrusted);
        if (cert is null)
        {
            return new HttpsCertificateCheckResult(HttpsCertificateStatus.Missing);
        }

        return new HttpsCertificateCheckResult(
            isTrusted ? HttpsCertificateStatus.Trusted : HttpsCertificateStatus.PresentButUntrusted,
            cert.Thumbprint,
            cert.NotAfter.ToUniversalTime());
    }

    public X509Certificate2? FindAspNetDevCertificate(out bool isTrusted)
    {
        IReadOnlySet<string> trustedThumbprints = _store.GetTrustedRootThumbprints();
        IReadOnlyList<X509Certificate2> personalCerts = _store.GetPersonalCertificates();
        DateTimeOffset now = _utcNow();

        X509Certificate2? best = null;
        bool bestTrusted = false;

        foreach (X509Certificate2 cert in personalCerts)
        {
            if (!IsUsableAspNetDevCertificate(cert, now))
            {
                cert.Dispose();
                continue;
            }

            bool certTrusted = trustedThumbprints.Contains(cert.Thumbprint);
            if (best is null
                || (certTrusted && !bestTrusted)
                || (certTrusted == bestTrusted && cert.NotAfter > best.NotAfter))
            {
                best?.Dispose();
                best = cert;
                bestTrusted = certTrusted;
            }
            else
            {
                cert.Dispose();
            }
        }

        isTrusted = bestTrusted;
        return best;
    }

    public async Task<HttpsCertificateInstallResult> InstallAndTrustAsync(CancellationToken cancellationToken = default)
    {
        HttpsCertificateCheckResult initial = Inspect();
        if (initial.Status == HttpsCertificateStatus.Trusted)
        {
            return new HttpsCertificateInstallResult(
                HttpsCertificateInstallStatus.AlreadyTrusted,
                "A trusted localhost HTTPS certificate is already installed.");
        }

        // Prefer `dotnet dev-certs https --trust` when the .NET SDK is available.
        ProcessRunResult dotnetResult = await _processRunner
            .RunAsync("dotnet", ["dev-certs", "https", "--trust"], elevate: false, cancellationToken)
            .ConfigureAwait(false);

        if (dotnetResult.Cancelled)
        {
            return new HttpsCertificateInstallResult(
                HttpsCertificateInstallStatus.Cancelled,
                "HTTPS certificate trust prompt was cancelled.");
        }

        HttpsCertificateCheckResult afterDotNet = Inspect();
        if (afterDotNet.Status == HttpsCertificateStatus.Trusted)
        {
            return new HttpsCertificateInstallResult(
                HttpsCertificateInstallStatus.Succeeded,
                "Localhost HTTPS certificate installed and trusted.");
        }

        if (!dotnetResult.NotFound && IsDotNetTrustDeclined(dotnetResult, afterDotNet.Status))
        {
            return new HttpsCertificateInstallResult(
                HttpsCertificateInstallStatus.Cancelled,
                "HTTPS certificate trust was declined. The server remains stopped until the certificate is trusted.");
        }

        // Self-contained fallback for standalone / MSIX users without the .NET SDK (or when dotnet dev-certs is unavailable).
        return InstallAndTrustSelfContained();
    }

    public static X509Certificate2 CreateSelfSignedLocalhostDevCertificate(DateTimeOffset now)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=localhost",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));

        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DigitalSignature,
            critical: true));

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ServerAuthenticationOid) },
            critical: false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(sanBuilder.Build());

        // ASP.NET Core dev-cert marker extension (version 6).
        request.CertificateExtensions.Add(new X509Extension(new Oid(AspNetDevCertOid), [0x06], critical: false));

        DateTimeOffset notBefore = now.AddMinutes(-5);
        DateTimeOffset notAfter = now.AddYears(1);
        using X509Certificate2 ephemeral = request.CreateSelfSigned(notBefore, notAfter);

        byte[] pfxBytes = ephemeral.Export(X509ContentType.Pfx);
        X509Certificate2 persisted = X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            password: null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);

        if (OperatingSystem.IsWindows())
        {
            persisted.FriendlyName = FriendlyNameValue;
        }

        return persisted;
    }

    public static string FormatActionableGuidance(HttpsCertificateStatus status) => status switch
    {
        HttpsCertificateStatus.Missing =>
            "No valid localhost HTTPS development certificate was found in CurrentUser\\My. " +
            "Run 'dotnet dev-certs https --trust' or launch the tray app and click 'Install & Trust HTTPS Certificate'.",
        HttpsCertificateStatus.PresentButUntrusted =>
            "A localhost HTTPS development certificate exists in CurrentUser\\My but is not trusted in CurrentUser\\Root or LocalMachine\\Root. " +
            "WinGet requires a trusted HTTPS certificate. Run 'dotnet dev-certs https --trust' or click 'Install & Trust HTTPS Certificate' from the tray menu.",
        _ => string.Empty,
    };

    private HttpsCertificateInstallResult InstallAndTrustSelfContained()
    {
        X509Certificate2? certToTrust = null;
        try
        {
            certToTrust = FindAspNetDevCertificate(out bool alreadyTrusted);
            if (certToTrust is not null && alreadyTrusted)
            {
                return new HttpsCertificateInstallResult(
                    HttpsCertificateInstallStatus.AlreadyTrusted,
                    "A trusted localhost HTTPS certificate is already installed.");
            }

            if (certToTrust is null)
            {
                certToTrust = CreateSelfSignedLocalhostDevCertificate(_utcNow());
                _store.AddPersonalCertificate(certToTrust);
            }

            byte[] publicBytes = certToTrust.Export(X509ContentType.Cert);
            using X509Certificate2 publicCert = X509CertificateLoader.LoadCertificate(publicBytes);
            if (OperatingSystem.IsWindows())
            {
                publicCert.FriendlyName = FriendlyNameValue;
            }

            _store.AddTrustedRootCertificate(publicCert);

            HttpsCertificateCheckResult verified = Inspect();
            if (verified.Status == HttpsCertificateStatus.Trusted)
            {
                return new HttpsCertificateInstallResult(
                    HttpsCertificateInstallStatus.Succeeded,
                    "Localhost HTTPS certificate installed and trusted.");
            }

            return new HttpsCertificateInstallResult(
                HttpsCertificateInstallStatus.Failed,
                "Certificate was added, but trust verification did not detect it in the Trusted Root store.");
        }
        catch (CryptographicException ex) when (ex.HResult == HResultErrorCancelled)
        {
            return new HttpsCertificateInstallResult(
                HttpsCertificateInstallStatus.Cancelled,
                "HTTPS certificate trust prompt was cancelled by the user.");
        }
        catch (Exception ex)
        {
            return new HttpsCertificateInstallResult(
                HttpsCertificateInstallStatus.Failed,
                $"Failed to install and trust localhost HTTPS certificate: {ex.Message}");
        }
        finally
        {
            certToTrust?.Dispose();
        }
    }

    private static bool IsDotNetTrustDeclined(ProcessRunResult result, HttpsCertificateStatus statusAfter)
    {
        if (result.ExitCode == 0)
        {
            return false;
        }

        string combined = $"{result.StandardOutput}\n{result.StandardError}";
        if (combined.Contains("No executable found matching command", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Did you mean to run dotnet SDK commands", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("not recognized", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (result.ExitCode == DotNetDevCertsUserDeclinedExitCode)
        {
            return true;
        }

        return statusAfter == HttpsCertificateStatus.PresentButUntrusted
            && (combined.Contains("cancelled", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("canceled", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("denied", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("not trusted", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("failed to trust", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasCertificateSpec(IConfigurationSection section)
        => !string.IsNullOrWhiteSpace(section["Path"])
            || !string.IsNullOrWhiteSpace(section["Subject"])
            || !string.IsNullOrWhiteSpace(section["Store"]);
}
