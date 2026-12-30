using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core;

public enum HttpsCertificateStatus
{
    Missing = 0,
    PresentButUntrusted = 1,
    Trusted = 2,
    CustomConfigured = 3,
    CustomUntrusted = 4,
    CustomInvalid = 5,
}

public sealed record HttpsCertificateCheckResult(
    HttpsCertificateStatus Status,
    string? Thumbprint = null,
    DateTimeOffset? NotAfter = null,
    string? ErrorMessage = null,
    string? SourceDescription = null);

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

    IReadOnlyList<X509Certificate2> GetStoreCertificates(string storeName, StoreLocation location)
        => string.Equals(storeName, "My", StringComparison.OrdinalIgnoreCase) && location == StoreLocation.CurrentUser
            ? GetPersonalCertificates()
            : [];

    IReadOnlySet<string> GetTrustedRootThumbprints();

    bool IsChainTrusted(X509Certificate2 certificate, DateTimeOffset now)
        => GetTrustedRootThumbprints().Contains(certificate.Thumbprint);

    void AddPersonalCertificate(X509Certificate2 certificate);

    void AddTrustedRootCertificate(X509Certificate2 publicCertificate);
}

public sealed class WindowsHttpsCertificateStore : IHttpsCertificateStore
{
    public IReadOnlyList<X509Certificate2> GetPersonalCertificates()
        => GetStoreCertificates("My", StoreLocation.CurrentUser);

    public IReadOnlyList<X509Certificate2> GetStoreCertificates(string storeName, StoreLocation location)
    {
        try
        {
            using var store = Enum.TryParse<StoreName>(storeName, ignoreCase: true, out StoreName wellKnown)
                ? new X509Store(wellKnown, location)
                : new X509Store(storeName, location);
            store.Open(OpenFlags.ReadOnly);
            List<X509Certificate2> certs = new(store.Certificates.Count);
            foreach (X509Certificate2 cert in store.Certificates)
            {
                certs.Add(cert);
            }
            return certs;
        }
        catch (CryptographicException)
        {
            return [];
        }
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

    public bool IsChainTrusted(X509Certificate2 certificate, DateTimeOffset now)
    {
        if (GetTrustedRootThumbprints().Contains(certificate.Thumbprint))
        {
            return true;
        }

        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = now.UtcDateTime;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            return chain.Build(certificate);
        }
        catch (CryptographicException)
        {
            return false;
        }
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
    private readonly Func<string, string?> _getEnvironmentVariable;

    public HttpsCertificateManager(
        IHttpsCertificateStore? store = null,
        IExternalProcessRunner? processRunner = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        _store = store ?? new WindowsHttpsCertificateStore();
        _processRunner = processRunner ?? new WindowsExternalProcessRunner();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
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

    public static bool HasCustomCertificateConfiguration(
        IConfiguration? configuration,
        HttpsCertificateConfig? optionsCertificate = null,
        bool allowKestrelConfig = true)
        => (optionsCertificate is { HasAnySetting: true })
            || (allowKestrelConfig && HasCustomKestrelCertificate(configuration));

    public static string NormalizeThumbprint(string thumbprint)
    {
        Span<char> buffer = stackalloc char[thumbprint.Length];
        int written = 0;
        foreach (char c in thumbprint)
        {
            if (char.IsWhiteSpace(c) || c is ':' or '-' or '\uFEFF' or '\u200E' or '\u200F')
            {
                continue;
            }

            buffer[written++] = char.ToUpperInvariant(c);
        }

        return new string(buffer[..written]);
    }

    public static bool IsUsableAspNetDevCertificate(X509Certificate2 certificate, DateTimeOffset now)
        => certificate.HasPrivateKey
            && certificate.NotBefore.ToUniversalTime() <= now
            && certificate.NotAfter.ToUniversalTime() >= now
            && certificate.Extensions.OfType<X509Extension>().Any(e => e.Oid?.Value == AspNetDevCertOid);

    public static bool CoversLoopbackHost(X509Certificate2 certificate)
    {
        X509SubjectAlternativeNameExtension? san = certificate.Extensions
            .OfType<X509SubjectAlternativeNameExtension>()
            .FirstOrDefault();
        if (san is not null)
        {
            foreach (string dns in san.EnumerateDnsNames())
            {
                if (dns.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            foreach (IPAddress ip in san.EnumerateIPAddresses())
            {
                if (IPAddress.IsLoopback(ip))
                {
                    return true;
                }
            }

            return false;
        }

        string cn = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        return cn.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    public HttpsCertificateCheckResult Inspect(
        IConfiguration? configuration = null,
        HttpsCertificateConfig? optionsCertificate = null,
        bool allowKestrelConfig = true)
    {
        using X509Certificate2? resolved = ResolveServerCertificate(
            configuration,
            optionsCertificate,
            allowKestrelConfig,
            out HttpsCertificateCheckResult result);
        return result;
    }

    public X509Certificate2? ResolveServerCertificate(
        IConfiguration? configuration,
        HttpsCertificateConfig? optionsCertificate,
        bool allowKestrelConfig,
        out HttpsCertificateCheckResult checkResult)
    {
        if (optionsCertificate is { HasAnySetting: true })
        {
            return ResolveCustomSpec(
                BuildSpecFromOptions(optionsCertificate),
                "Redirector:HttpsCertificate",
                out checkResult);
        }

        if (allowKestrelConfig && configuration is not null)
        {
            IConfigurationSection defaultSection = configuration.GetSection("Kestrel:Certificates:Default");
            if (HasCertificateSpec(defaultSection))
            {
                return ResolveCustomSpec(
                    BuildSpecFromKestrelSection(defaultSection),
                    "Kestrel:Certificates:Default",
                    out checkResult);
            }

            foreach (IConfigurationSection endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
            {
                IConfigurationSection certSection = endpoint.GetSection("Certificate");
                if (HasCertificateSpec(certSection))
                {
                    return ResolveCustomSpec(
                        BuildSpecFromKestrelSection(certSection),
                        $"Kestrel:Endpoints:{endpoint.Key}:Certificate",
                        out checkResult);
                }
            }
        }

        X509Certificate2? devCert = FindAspNetDevCertificate(out bool isTrusted);
        if (devCert is null)
        {
            checkResult = new HttpsCertificateCheckResult(HttpsCertificateStatus.Missing);
            return null;
        }

        checkResult = new HttpsCertificateCheckResult(
            isTrusted ? HttpsCertificateStatus.Trusted : HttpsCertificateStatus.PresentButUntrusted,
            devCert.Thumbprint,
            devCert.NotAfter.ToUniversalTime(),
            SourceDescription: "ASP.NET Core HTTPS development certificate");
        return devCert;
    }

    private sealed record ResolvedCertificateSpec(
        string? Thumbprint,
        string? Subject,
        string? Store,
        string? Location,
        string? Path,
        string? KeyPath,
        string? DirectPassword,
        string? PasswordEnvironmentVariable,
        bool AllowInvalid);

    private static ResolvedCertificateSpec BuildSpecFromOptions(HttpsCertificateConfig cfg) => new(
        Thumbprint: cfg.Thumbprint,
        Subject: cfg.Subject,
        Store: cfg.Store,
        Location: cfg.Location,
        Path: cfg.Path,
        KeyPath: cfg.KeyPath,
        DirectPassword: null,
        PasswordEnvironmentVariable: cfg.PasswordEnvironmentVariable,
        AllowInvalid: cfg.AllowInvalid);

    private static ResolvedCertificateSpec BuildSpecFromKestrelSection(IConfigurationSection section) => new(
        Thumbprint: section["Thumbprint"],
        Subject: section["Subject"],
        Store: section["Store"],
        Location: section["Location"],
        Path: section["Path"],
        KeyPath: section["KeyPath"],
        DirectPassword: section["Password"],
        PasswordEnvironmentVariable: section["PasswordEnvironmentVariable"],
        AllowInvalid: bool.TryParse(section["AllowInvalid"], out bool allowInvalid) && allowInvalid);

    private X509Certificate2? ResolveCustomSpec(
        ResolvedCertificateSpec spec,
        string sourceLabel,
        out HttpsCertificateCheckResult checkResult)
    {
        DateTimeOffset now = _utcNow();
        X509Certificate2? cert;
        string? loadError;

        if (!string.IsNullOrWhiteSpace(spec.Path))
        {
            cert = TryLoadCertificateFromFile(spec, sourceLabel, out loadError);
        }
        else if (!string.IsNullOrWhiteSpace(spec.Thumbprint) || !string.IsNullOrWhiteSpace(spec.Subject))
        {
            cert = TryLoadCertificateFromStore(spec, sourceLabel, now, out loadError);
        }
        else
        {
            cert = null;
            loadError = $"{sourceLabel} must specify Path, Thumbprint, or Subject.";
        }

        if (cert is null)
        {
            checkResult = new HttpsCertificateCheckResult(
                HttpsCertificateStatus.CustomInvalid,
                ErrorMessage: loadError ?? $"Failed to load custom HTTPS certificate from {sourceLabel}.",
                SourceDescription: sourceLabel);
            return null;
        }

        if (!cert.HasPrivateKey)
        {
            string thumb = cert.Thumbprint;
            DateTimeOffset notAfter = cert.NotAfter.ToUniversalTime();
            cert.Dispose();
            checkResult = new HttpsCertificateCheckResult(
                HttpsCertificateStatus.CustomInvalid,
                Thumbprint: thumb,
                NotAfter: notAfter,
                ErrorMessage: $"Custom HTTPS certificate from {sourceLabel} (thumbprint {thumb}) does not include a private key.",
                SourceDescription: sourceLabel);
            return null;
        }

        DateTimeOffset certNotBefore = cert.NotBefore.ToUniversalTime();
        DateTimeOffset certNotAfter = cert.NotAfter.ToUniversalTime();
        if (now < certNotBefore || now > certNotAfter)
        {
            string thumb = cert.Thumbprint;
            string reason = now > certNotAfter
                ? $"expired on {certNotAfter:yyyy-MM-dd}"
                : $"is not valid until {certNotBefore:yyyy-MM-dd}";
            cert.Dispose();
            checkResult = new HttpsCertificateCheckResult(
                HttpsCertificateStatus.CustomInvalid,
                Thumbprint: thumb,
                NotAfter: certNotAfter,
                ErrorMessage: $"Custom HTTPS certificate from {sourceLabel} (thumbprint {thumb}) {reason}.",
                SourceDescription: sourceLabel);
            return null;
        }

        if (!CoversLoopbackHost(cert))
        {
            string thumb = cert.Thumbprint;
            cert.Dispose();
            checkResult = new HttpsCertificateCheckResult(
                HttpsCertificateStatus.CustomInvalid,
                Thumbprint: thumb,
                NotAfter: certNotAfter,
                ErrorMessage: $"Custom HTTPS certificate from {sourceLabel} (thumbprint {thumb}) does not cover 'localhost', '127.0.0.1', or '::1' in its Subject Alternative Name (or Subject CN).",
                SourceDescription: sourceLabel);
            return null;
        }

        bool trusted = _store.IsChainTrusted(cert, now);
        if (!trusted && !spec.AllowInvalid)
        {
            checkResult = new HttpsCertificateCheckResult(
                HttpsCertificateStatus.CustomUntrusted,
                Thumbprint: cert.Thumbprint,
                NotAfter: certNotAfter,
                ErrorMessage: $"Custom HTTPS certificate from {sourceLabel} (thumbprint {cert.Thumbprint}) does not chain to a trusted root in Windows CurrentUser\\Root or LocalMachine\\Root. Trust its issuing CA/certificate or set AllowInvalid=true.",
                SourceDescription: sourceLabel);
            return cert;
        }

        checkResult = new HttpsCertificateCheckResult(
            HttpsCertificateStatus.CustomConfigured,
            Thumbprint: cert.Thumbprint,
            NotAfter: certNotAfter,
            SourceDescription: sourceLabel);
        return cert;
    }

    private X509Certificate2? TryLoadCertificateFromFile(
        ResolvedCertificateSpec spec,
        string sourceLabel,
        out string? error)
    {
        error = null;
        string certPath = Environment.ExpandEnvironmentVariables(spec.Path!.Trim());
        if (!File.Exists(certPath))
        {
            error = $"Custom HTTPS certificate file '{certPath}' configured in {sourceLabel} was not found.";
            return null;
        }

        string? password = spec.DirectPassword;
        if (!string.IsNullOrWhiteSpace(spec.PasswordEnvironmentVariable))
        {
            string envVar = spec.PasswordEnvironmentVariable.Trim();
            password = _getEnvironmentVariable(envVar);
            if (string.IsNullOrEmpty(password))
            {
                error = $"Environment variable '{envVar}' configured in {sourceLabel}:PasswordEnvironmentVariable is not set or is empty.";
                return null;
            }
        }

        bool isPem = !string.IsNullOrWhiteSpace(spec.KeyPath)
            || certPath.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
            || certPath.EndsWith(".crt", StringComparison.OrdinalIgnoreCase)
            || certPath.EndsWith(".cer", StringComparison.OrdinalIgnoreCase);

        try
        {
            if (isPem)
            {
                string? keyPath = !string.IsNullOrWhiteSpace(spec.KeyPath)
                    ? Environment.ExpandEnvironmentVariables(spec.KeyPath.Trim())
                    : null;
                if (keyPath is not null && !File.Exists(keyPath))
                {
                    error = $"Custom HTTPS private key file '{keyPath}' configured in {sourceLabel}:KeyPath was not found.";
                    return null;
                }

                using X509Certificate2 pemCert = !string.IsNullOrEmpty(password)
                    ? X509Certificate2.CreateFromEncryptedPemFile(certPath, password, keyPath)
                    : X509Certificate2.CreateFromPemFile(certPath, keyPath);

                // Re-import via PKCS#12 on Windows so SChannel / Kestrel can access the private key during TLS handshakes.
                if (OperatingSystem.IsWindows() && pemCert.HasPrivateKey)
                {
                    byte[] pfxBytes = pemCert.Export(X509ContentType.Pkcs12);
                    return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null, X509KeyStorageFlags.EphemeralKeySet);
                }

                return X509CertificateLoader.LoadCertificate(pemCert.RawData);
            }

            return X509CertificateLoader.LoadPkcs12FromFile(certPath, password, X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            error = $"Failed to load custom HTTPS certificate '{certPath}' from {sourceLabel}: {ex.Message}";
            return null;
        }
    }

    private X509Certificate2? TryLoadCertificateFromStore(
        ResolvedCertificateSpec spec,
        string sourceLabel,
        DateTimeOffset now,
        out string? error)
    {
        error = null;
        string storeName = string.IsNullOrWhiteSpace(spec.Store) ? "My" : spec.Store.Trim();
        StoreLocation location = StoreLocation.CurrentUser;
        if (!string.IsNullOrWhiteSpace(spec.Location))
        {
            if (!Enum.TryParse(spec.Location.Trim(), ignoreCase: true, out location)
                || location is not (StoreLocation.CurrentUser or StoreLocation.LocalMachine))
            {
                error = $"Invalid certificate store location '{spec.Location}' in {sourceLabel}. Expected 'CurrentUser' or 'LocalMachine'.";
                return null;
            }
        }

        IReadOnlyList<X509Certificate2> candidates = _store.GetStoreCertificates(storeName, location);
        if (!string.IsNullOrWhiteSpace(spec.Thumbprint))
        {
            string target = NormalizeThumbprint(spec.Thumbprint);
            X509Certificate2? matched = null;
            foreach (X509Certificate2 cert in candidates)
            {
                if (matched is null && MatchesThumbprint(cert, target))
                {
                    matched = cert;
                }
                else
                {
                    cert.Dispose();
                }
            }

            if (matched is null)
            {
                error = $"No certificate with thumbprint '{target}' was found in {location}\\{storeName} ({sourceLabel}).";
            }

            return matched;
        }

        string targetSubject = spec.Subject!.Trim();
        X509Certificate2? best = null;
        int bestScore = int.MinValue;
        foreach (X509Certificate2 cert in candidates)
        {
            if (!MatchesSubject(cert, targetSubject))
            {
                cert.Dispose();
                continue;
            }

            int score = ScoreStoreCandidate(cert, now);
            if (best is null
                || score > bestScore
                || (score == bestScore && cert.NotAfter > best.NotAfter))
            {
                best?.Dispose();
                best = cert;
                bestScore = score;
            }
            else
            {
                cert.Dispose();
            }
        }

        if (best is null)
        {
            error = $"No certificate matching subject '{targetSubject}' was found in {location}\\{storeName} ({sourceLabel}).";
        }

        return best;
    }

    private int ScoreStoreCandidate(X509Certificate2 cert, DateTimeOffset now)
    {
        int score = 0;
        if (cert.HasPrivateKey) score += 8;
        if (cert.NotBefore.ToUniversalTime() <= now && cert.NotAfter.ToUniversalTime() >= now) score += 4;
        if (CoversLoopbackHost(cert)) score += 2;
        if (_store.IsChainTrusted(cert, now)) score += 1;
        return score;
    }

    private static bool MatchesThumbprint(X509Certificate2 cert, string normalizedTarget)
    {
        if (normalizedTarget.Length == 40)
        {
            return cert.Thumbprint.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase);
        }

        if (normalizedTarget.Length == 64)
        {
            return cert.GetCertHashString(HashAlgorithmName.SHA256).Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool MatchesSubject(X509Certificate2 cert, string targetSubject)
    {
        string normalized = targetSubject.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)
            ? targetSubject[3..].Trim()
            : targetSubject;

        string simpleName = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (simpleName.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || cert.Subject.Equals(targetSubject, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        X509SubjectAlternativeNameExtension? san = cert.Extensions
            .OfType<X509SubjectAlternativeNameExtension>()
            .FirstOrDefault();
        if (san is not null)
        {
            foreach (string dns in san.EnumerateDnsNames())
            {
                if (dns.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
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

    public static string FormatActionableGuidance(HttpsCertificateCheckResult result)
        => !string.IsNullOrWhiteSpace(result.ErrorMessage)
            ? result.ErrorMessage
            : FormatActionableGuidance(result.Status);

    public static string FormatActionableGuidance(HttpsCertificateStatus status) => status switch
    {
        HttpsCertificateStatus.Missing =>
            "No valid localhost HTTPS development certificate was found in CurrentUser\\My. " +
            "Run 'dotnet dev-certs https --trust' or launch the tray app and click 'Install & Trust Certificate'.",
        HttpsCertificateStatus.PresentButUntrusted =>
            "A localhost HTTPS development certificate exists in CurrentUser\\My but is not trusted in CurrentUser\\Root or LocalMachine\\Root. " +
            "WinGet requires a trusted HTTPS certificate. Run 'dotnet dev-certs https --trust' or click 'Install & Trust Certificate' from the tray menu.",
        HttpsCertificateStatus.CustomUntrusted =>
            "The configured custom HTTPS certificate does not chain to a trusted Windows Root CA. Trust its issuing CA/certificate or set AllowInvalid=true.",
        HttpsCertificateStatus.CustomInvalid =>
            "The configured custom HTTPS certificate could not be loaded or failed validation. Check Redirector:HttpsCertificate or Kestrel:Certificates:Default in appsettings.json.",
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
            || !string.IsNullOrWhiteSpace(section["KeyPath"])
            || !string.IsNullOrWhiteSpace(section["Thumbprint"])
            || !string.IsNullOrWhiteSpace(section["Subject"])
            || !string.IsNullOrWhiteSpace(section["Store"]);
}
