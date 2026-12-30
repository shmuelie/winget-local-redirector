using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Configuration;
using WingetRedirector.Core;
using WingetRedirector.Server;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class HttpsCertificateTests
{
    private const int HResultErrorCancelled = unchecked((int)0x800704C7);

    [Fact]
    public void Inspect_ClassifiesMissingUntrustedTrustedAndCustomConfigured()
    {
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var store = new FakeCertificateStore();
        var manager = new HttpsCertificateManager(store, new FakeProcessRunner(), () => now);

        // 1. No certificates -> Missing
        Assert.Equal(HttpsCertificateStatus.Missing, manager.Inspect().Status);

        // 2. Expired dev cert or cert without ASP.NET dev OID -> still Missing
        using X509Certificate2 expiredCert = HttpsCertificateManager.CreateSelfSignedLocalhostDevCertificate(now.AddYears(-2));
        using X509Certificate2 nonDevCert = CreateNonDevCert(now);
        store.AddPersonalCertificate(CloneWithPrivateKey(expiredCert));
        store.AddPersonalCertificate(CloneWithPrivateKey(nonDevCert));
        Assert.Equal(HttpsCertificateStatus.Missing, manager.Inspect().Status);

        // 3. Valid dev cert in My but not in Root -> PresentButUntrusted
        using X509Certificate2 untrustedDevCert = HttpsCertificateManager.CreateSelfSignedLocalhostDevCertificate(now.AddDays(-1));
        store.AddPersonalCertificate(CloneWithPrivateKey(untrustedDevCert));
        HttpsCertificateCheckResult untrustedResult = manager.Inspect();
        Assert.Equal(HttpsCertificateStatus.PresentButUntrusted, untrustedResult.Status);
        Assert.Equal(untrustedDevCert.Thumbprint, untrustedResult.Thumbprint);

        // 4. Adding a newer dev cert that IS trusted prefers the trusted cert
        using X509Certificate2 trustedDevCert = HttpsCertificateManager.CreateSelfSignedLocalhostDevCertificate(now);
        store.AddPersonalCertificate(CloneWithPrivateKey(trustedDevCert));
        store.AddTrustedRootCertificate(X509CertificateLoader.LoadCertificate(trustedDevCert.Export(X509ContentType.Cert)));
        HttpsCertificateCheckResult trustedResult = manager.Inspect();
        Assert.Equal(HttpsCertificateStatus.Trusted, trustedResult.Status);
        Assert.Equal(trustedDevCert.Thumbprint, trustedResult.Thumbprint);

        // 5. Custom Kestrel certificate configuration takes precedence even when store is empty
        var emptyStore = new FakeCertificateStore();
        var emptyManager = new HttpsCertificateManager(emptyStore, new FakeProcessRunner(), () => now);
        IConfiguration customConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Https:Url"] = "https://localhost:47443",
                ["Kestrel:Endpoints:Https:Certificate:Path"] = "C:\\certs\\custom.pfx",
            })
            .Build();
        Assert.Equal(HttpsCertificateStatus.CustomConfigured, emptyManager.Inspect(customConfig).Status);

        IConfiguration defaultCertConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Certificates:Default:Subject"] = "localhost",
            })
            .Build();
        Assert.Equal(HttpsCertificateStatus.CustomConfigured, emptyManager.Inspect(defaultCertConfig).Status);
    }

    [Fact]
    public void CreateSelfSignedLocalhostDevCertificate_ProducesUsableAspNetCompatibleCert()
    {
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        using X509Certificate2 cert = HttpsCertificateManager.CreateSelfSignedLocalhostDevCertificate(now);

        Assert.True(cert.HasPrivateKey);
        Assert.True(HttpsCertificateManager.IsUsableAspNetDevCertificate(cert, now));
        Assert.Contains("CN=localhost", cert.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(cert.Extensions.OfType<X509Extension>(), e => e.Oid?.Value == HttpsCertificateManager.AspNetDevCertOid);
    }

    [Fact]
    public async Task InstallAndTrustAsync_UsesSelfContainedFallbackWhenDotNetMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var store = new FakeCertificateStore();
        var runner = new FakeProcessRunner { Result = new ProcessRunResult(2, string.Empty, "not found", NotFound: true) };
        var manager = new HttpsCertificateManager(store, runner, () => now);

        HttpsCertificateInstallResult result = await manager.InstallAndTrustAsync(ct);

        Assert.Equal(HttpsCertificateInstallStatus.Succeeded, result.Status);
        Assert.Equal(1, store.PersonalCertificatesCount);
        Assert.Equal(1, store.TrustedRootCount);
        Assert.Equal(HttpsCertificateStatus.Trusted, manager.Inspect().Status);

        // Second call is idempotent -> AlreadyTrusted without invoking dotnet again.
        int callsBefore = runner.CallCount;
        HttpsCertificateInstallResult second = await manager.InstallAndTrustAsync(ct);
        Assert.Equal(HttpsCertificateInstallStatus.AlreadyTrusted, second.Status);
        Assert.Equal(callsBefore, runner.CallCount);
    }

    [Fact]
    public async Task InstallAndTrustAsync_TrustsExistingUntrustedCertWithoutDuplicatingPersonalCert()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var store = new FakeCertificateStore();
        using X509Certificate2 existing = HttpsCertificateManager.CreateSelfSignedLocalhostDevCertificate(now);
        store.AddPersonalCertificate(CloneWithPrivateKey(existing));

        var runner = new FakeProcessRunner { Result = new ProcessRunResult(2, string.Empty, "not found", NotFound: true) };
        var manager = new HttpsCertificateManager(store, runner, () => now);

        HttpsCertificateInstallResult result = await manager.InstallAndTrustAsync(ct);

        Assert.Equal(HttpsCertificateInstallStatus.Succeeded, result.Status);
        Assert.Equal(1, store.PersonalCertificatesCount);
        Assert.Equal(1, store.TrustedRootCount);
        Assert.Equal(existing.Thumbprint, manager.Inspect().Thumbprint);
    }

    [Fact]
    public async Task InstallAndTrustAsync_HandlesDotNetTrustDeclinedWithoutDoublePrompt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var store = new FakeCertificateStore();
        var runner = new FakeProcessRunner
        {
            OnRun = () =>
            {
                using X509Certificate2 created = HttpsCertificateManager.CreateSelfSignedLocalhostDevCertificate(now);
                store.AddPersonalCertificate(CloneWithPrivateKey(created));
                return new ProcessRunResult(5, string.Empty, "Trusting the HTTPS development certificate was requested. A confirmation prompt will be displayed... The certificate was not trusted.");
            },
        };
        var manager = new HttpsCertificateManager(store, runner, () => now);

        HttpsCertificateInstallResult result = await manager.InstallAndTrustAsync(ct);

        Assert.Equal(HttpsCertificateInstallStatus.Cancelled, result.Status);
        Assert.Equal(0, store.TrustedRootCount);
        Assert.Equal(HttpsCertificateStatus.PresentButUntrusted, manager.Inspect().Status);
    }

    [Fact]
    public async Task InstallAndTrustAsync_HandlesSelfContainedTrustDialogCancellation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var store = new FakeCertificateStore { ThrowCancelOnRootAdd = true };
        var runner = new FakeProcessRunner { Result = new ProcessRunResult(2, string.Empty, "not found", NotFound: true) };
        var manager = new HttpsCertificateManager(store, runner, () => now);

        HttpsCertificateInstallResult result = await manager.InstallAndTrustAsync(ct);

        Assert.Equal(HttpsCertificateInstallStatus.Cancelled, result.Status);
        Assert.Equal(HttpsCertificateStatus.PresentButUntrusted, manager.Inspect().Status);
    }

    [Fact]
    public void TrayMenu_DegradedAndRunningStates_ReflectCertificateAndServerState()
    {
        var degradedState = new TrayMenuState(
            AppVersion: "0.6.0",
            ServerRunning: false,
            CertificateStatus: HttpsCertificateStatus.Missing,
            ServerUrl: "https://localhost:47443",
            PackageCount: 2,
            SourceCount: 1,
            InspectedEntryCount: 0,
            SourceOperationInProgress: false,
            CertificateOperationInProgress: false);

        IReadOnlyList<TrayMenuItem> degradedMenu = TrayApplicationContext.BuildMenuItems(degradedState);
        Assert.Equal("v0.6.0 · Stopped", Assert.Single(degradedMenu, m => m.Id == TrayApplicationContext.MenuStatus).Text);
        Assert.Equal("HTTPS certificate required", Assert.Single(degradedMenu, m => m.Id == TrayApplicationContext.MenuStatusDetail).Text);
        TrayMenuItem installItem = Assert.Single(degradedMenu, m => m.Id == TrayApplicationContext.MenuInstallHttpsCert);
        Assert.True(installItem.IsEnabled);
        Assert.Equal("Install & Trust Certificate", installItem.Text);
        Assert.DoesNotContain(degradedMenu, m => m.Id == TrayApplicationContext.MenuRetryStartServer);
        Assert.False(Assert.Single(degradedMenu, m => m.Id == TrayApplicationContext.MenuAddWinGetSource).IsEnabled);
        Assert.True(Assert.Single(degradedMenu, m => m.Id == TrayApplicationContext.MenuOpenConfig).IsEnabled);
        Assert.True(Assert.Single(degradedMenu, m => m.Id == TrayApplicationContext.MenuOpenLogs).IsEnabled);
        Assert.True(Assert.Single(degradedMenu, m => m.Id == TrayApplicationContext.MenuExit).IsEnabled);
        Assert.Contains("HTTPS certificate required", TrayApplicationContext.FormatTrayTooltip(false, "https://localhost:47443", HttpsCertificateStatus.Missing));

        // Busy state disables the install menu item.
        IReadOnlyList<TrayMenuItem> busyMenu = TrayApplicationContext.BuildMenuItems(degradedState with { CertificateOperationInProgress = true });
        Assert.False(Assert.Single(busyMenu, m => m.Id == TrayApplicationContext.MenuInstallHttpsCert).IsEnabled);

        // Trusted cert + stopped server (e.g. port blocked) reports startup error and offers Retry Start Server instead of Install Cert.
        var portBlockedState = degradedState with
        {
            CertificateStatus = HttpsCertificateStatus.Trusted,
            LastStartupError = "Port 47443 blocked by Windows",
        };
        IReadOnlyList<TrayMenuItem> portBlockedMenu = TrayApplicationContext.BuildMenuItems(portBlockedState);
        Assert.Equal("v0.6.0 · Stopped", Assert.Single(portBlockedMenu, m => m.Id == TrayApplicationContext.MenuStatus).Text);
        Assert.Equal("Port 47443 blocked by Windows", Assert.Single(portBlockedMenu, m => m.Id == TrayApplicationContext.MenuStatusDetail).Text);
        Assert.DoesNotContain(portBlockedMenu, m => m.Id == TrayApplicationContext.MenuInstallHttpsCert);
        TrayMenuItem retryItem = Assert.Single(portBlockedMenu, m => m.Id == TrayApplicationContext.MenuRetryStartServer);
        Assert.True(retryItem.IsEnabled);
        Assert.Equal("Retry Start Server", retryItem.Text);
        Assert.Contains(
            "Port 47443 blocked by Windows",
            TrayApplicationContext.FormatTrayTooltip(false, "https://localhost:47443", HttpsCertificateStatus.Trusted, "Port 47443 blocked by Windows"));

        // CustomConfigured cert + stopped server with no error message falls back to generic server start failure, not cert required.
        var customStoppedState = degradedState with
        {
            CertificateStatus = HttpsCertificateStatus.CustomConfigured,
            ServerOperationInProgress = true,
        };
        IReadOnlyList<TrayMenuItem> customStoppedMenu = TrayApplicationContext.BuildMenuItems(customStoppedState);
        Assert.Equal("Server failed to start", Assert.Single(customStoppedMenu, m => m.Id == TrayApplicationContext.MenuStatusDetail).Text);
        TrayMenuItem startingItem = Assert.Single(customStoppedMenu, m => m.Id == TrayApplicationContext.MenuRetryStartServer);
        Assert.False(startingItem.IsEnabled);
        Assert.Equal("Starting Server...", startingItem.Text);

        // Running state enables Add to WinGet Sources, splits status into compact rows, and strips +commit metadata.
        var runningState = degradedState with
        {
            AppVersion = "0.7.1+c6bff7f8b25f604fe906d4e0f2d3cebe1dab81dd",
            ServerRunning = true,
            CertificateStatus = HttpsCertificateStatus.Trusted,
            InspectedEntryCount = 45,
            StartupState = AppStartupState.EnabledByPolicy,
            IsPolicyActive = true,
            AllowUserConfig = false,
            AllowUserSources = false,
        };
        IReadOnlyList<TrayMenuItem> runningMenu = TrayApplicationContext.BuildMenuItems(runningState);
        Assert.Equal("v0.7.1 · Running", Assert.Single(runningMenu, m => m.Id == TrayApplicationContext.MenuStatus).Text);
        Assert.Equal("https://localhost:47443", Assert.Single(runningMenu, m => m.Id == TrayApplicationContext.MenuStatusDetail).Text);
        Assert.Equal("2 pkgs, 1 source · 45 cached", Assert.Single(runningMenu, m => m.Id == TrayApplicationContext.MenuStatusStats).Text);
        Assert.Equal("MDM Policy (Locked)", Assert.Single(runningMenu, m => m.Id == TrayApplicationContext.MenuStatusPolicy).Text);
        Assert.All(runningMenu.Where(m => !m.IsSeparator), item => Assert.InRange(item.Text!.Length, 1, 36));
        Assert.Equal(TrayMenuItemKind.Header, Assert.Single(runningMenu, m => m.Id == TrayApplicationContext.MenuStatus).Kind);
        Assert.Equal(TrayMenuItemKind.Toggle, Assert.Single(runningMenu, m => m.Id == TrayApplicationContext.MenuStartWithWindows).Kind);
        Assert.All(runningMenu.Where(m => m.Kind == TrayMenuItemKind.Action), item => Assert.False(string.IsNullOrEmpty(item.Glyph)));
        Assert.True(Assert.Single(runningMenu, m => m.Id == TrayApplicationContext.MenuAddWinGetSource).IsEnabled);
        Assert.Equal("WinGet Local Redirector (https://localhost:47443)", TrayApplicationContext.FormatTrayTooltip(true, "https://localhost:47443", HttpsCertificateStatus.Trusted));
    }

    [Fact]
    public void WinUiTrayContextMenuHost_ConstructsAndDisposesWithoutCoreWindowAndResolvesThemes()
    {
        using var host = new WinUiTrayContextMenuHost();
        Assert.False(host.PreTranslateMessage(nint.Zero));
        host.OnSystemThemeChanged();

        Assert.Equal(
            Microsoft.UI.Xaml.ElementTheme.Default,
            WinUiTrayContextMenuHost.ResolveElementTheme(isHighContrast: true, backgroundR: 0, backgroundG: 0, backgroundB: 0));
        Assert.Equal(
            Microsoft.UI.Xaml.ElementTheme.Default,
            WinUiTrayContextMenuHost.ResolveElementTheme(isHighContrast: true, backgroundR: 255, backgroundG: 255, backgroundB: 255));
        Assert.Equal(
            Microsoft.UI.Xaml.ElementTheme.Dark,
            WinUiTrayContextMenuHost.ResolveElementTheme(isHighContrast: false, backgroundR: 0, backgroundG: 0, backgroundB: 0));
        Assert.Equal(
            Microsoft.UI.Xaml.ElementTheme.Light,
            WinUiTrayContextMenuHost.ResolveElementTheme(isHighContrast: false, backgroundR: 255, backgroundG: 255, backgroundB: 255));
    }

    [Fact]
    public async Task ExecuteInstallAndStartAsync_TransitionsServerStateAndHandlesCancellationAndErrors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // 1. Degraded -> install succeeds -> server starts cleanly
        bool startCalled = false;
        TrayCertificateTransitionResult started = await TrayApplicationContext.ExecuteInstallAndStartAsync(
            currentlyRunning: false,
            currentStatus: HttpsCertificateStatus.Missing,
            installCertificateAsync: _ => Task.FromResult(new HttpsCertificateInstallResult(HttpsCertificateInstallStatus.Succeeded, "Installed.")),
            startOrRestartServerAsync: _ =>
            {
                startCalled = true;
                return Task.FromResult("https://localhost:47443");
            },
            configuredPort: 47443,
            cancellationToken: ct);
        Assert.True(startCalled);
        Assert.True(started.ServerStarted);
        Assert.Null(started.StartupErrorShort);
        Assert.Equal(TrayBalloonSeverity.Info, started.BalloonSeverity);
        Assert.Equal(HttpsCertificateStatus.Trusted, started.UpdatedCertificateStatus);
        Assert.Contains("https://localhost:47443", started.BalloonMessage);

        // 2. Degraded -> user cancels trust prompt -> server is NOT started
        bool startCalledOnCancel = false;
        TrayCertificateTransitionResult cancelled = await TrayApplicationContext.ExecuteInstallAndStartAsync(
            currentlyRunning: false,
            currentStatus: HttpsCertificateStatus.Missing,
            installCertificateAsync: _ => Task.FromResult(new HttpsCertificateInstallResult(HttpsCertificateInstallStatus.Cancelled, "Cancelled.")),
            startOrRestartServerAsync: _ =>
            {
                startCalledOnCancel = true;
                return Task.FromResult("https://localhost:47443");
            },
            configuredPort: 47443,
            cancellationToken: ct);
        Assert.False(startCalledOnCancel);
        Assert.False(cancelled.ServerStarted);
        Assert.Equal(TrayBalloonSeverity.Warning, cancelled.BalloonSeverity);
        Assert.Equal(HttpsCertificateStatus.Missing, cancelled.UpdatedCertificateStatus);

        // 3. Degraded -> cert installed, but Kestrel start hits SocketException(10013) -> actionable error + Trusted status preserved
        TrayCertificateTransitionResult startFailed = await TrayApplicationContext.ExecuteInstallAndStartAsync(
            currentlyRunning: false,
            currentStatus: HttpsCertificateStatus.Missing,
            installCertificateAsync: _ => Task.FromResult(new HttpsCertificateInstallResult(HttpsCertificateInstallStatus.Succeeded, "Installed.")),
            startOrRestartServerAsync: _ => throw new IOException("Bind failed", new SocketException((int)SocketError.AccessDenied)),
            configuredPort: 50443,
            cancellationToken: ct);
        Assert.False(startFailed.ServerStarted);
        Assert.Equal(TrayBalloonSeverity.Error, startFailed.BalloonSeverity);
        Assert.Equal(HttpsCertificateStatus.Trusted, startFailed.UpdatedCertificateStatus);
        Assert.Equal("Port 50443 blocked by Windows", startFailed.StartupErrorShort);
        Assert.Contains("10013", startFailed.BalloonMessage);
        Assert.Contains("excludedportrange", startFailed.BalloonMessage);
        Assert.Contains("Redirector:Port", startFailed.BalloonMessage);
    }

    [Fact]
    public async Task ServerStartupDiagnostics_AndRetryStart_ClassifySocketBindErrorsAndRecover()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        StartupErrorInfo excluded = ServerStartupDiagnostics.Classify(
            new AggregateException(new SocketException((int)SocketError.AccessDenied)),
            50443);
        Assert.True(excluded.IsPortBindFailure);
        Assert.Equal("Port 50443 blocked by Windows", excluded.ShortStatus);
        Assert.Contains("netsh interface ipv4 show excludedportrange protocol=tcp", excluded.DetailedMessage);
        Assert.Contains("Redirector:Port", excluded.DetailedMessage);

        StartupErrorInfo inUseSocket = ServerStartupDiagnostics.Classify(
            new SocketException((int)SocketError.AddressAlreadyInUse),
            47443);
        Assert.True(inUseSocket.IsPortBindFailure);
        Assert.Equal("Port 47443 already in use", inUseSocket.ShortStatus);
        Assert.Contains("10048", inUseSocket.DetailedMessage);

        StartupErrorInfo inUseKestrel = ServerStartupDiagnostics.Classify(
            new AddressInUseException("Already bound"),
            47443);
        Assert.True(inUseKestrel.IsPortBindFailure);
        Assert.Equal("Port 47443 already in use", inUseKestrel.ShortStatus);

        TrayServerStartResult retryFailed = await TrayApplicationContext.ExecuteRetryStartAsync(
            _ => throw new SocketException((int)SocketError.AccessDenied),
            configuredPort: 50443,
            cancellationToken: ct);
        Assert.False(retryFailed.ServerStarted);
        Assert.Equal(TrayBalloonSeverity.Error, retryFailed.BalloonSeverity);
        Assert.Equal("Port 50443 blocked by Windows", retryFailed.StartupErrorShort);
        Assert.Contains("excludedportrange", retryFailed.BalloonMessage);

        TrayServerStartResult retrySucceeded = await TrayApplicationContext.ExecuteRetryStartAsync(
            _ => Task.FromResult("https://localhost:47443"),
            configuredPort: 47443,
            cancellationToken: ct);
        Assert.True(retrySucceeded.ServerStarted);
        Assert.Equal(TrayBalloonSeverity.Info, retrySucceeded.BalloonSeverity);
        Assert.Null(retrySucceeded.StartupErrorShort);
        Assert.Contains("https://localhost:47443", retrySucceeded.BalloonMessage);
    }

    private static X509Certificate2 CreateNonDevCert(DateTimeOffset now)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=example.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 ephemeral = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 CloneWithPrivateKey(X509Certificate2 source)
        => X509CertificateLoader.LoadPkcs12(source.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);

    private sealed class FakeCertificateStore : IHttpsCertificateStore
    {
        private readonly List<byte[]> _personalPfx = [];
        private readonly HashSet<string> _trustedRoots = new(StringComparer.OrdinalIgnoreCase);

        public bool ThrowCancelOnRootAdd { get; set; }
        public int PersonalCertificatesCount => _personalPfx.Count;
        public int TrustedRootCount => _trustedRoots.Count;

        public IReadOnlyList<X509Certificate2> GetPersonalCertificates()
            => _personalPfx
                .Select(pfx => X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable))
                .ToList();

        public IReadOnlySet<string> GetTrustedRootThumbprints()
            => new HashSet<string>(_trustedRoots, StringComparer.OrdinalIgnoreCase);

        public void AddPersonalCertificate(X509Certificate2 certificate)
            => _personalPfx.Add(certificate.Export(X509ContentType.Pfx));

        public void AddTrustedRootCertificate(X509Certificate2 publicCertificate)
        {
            if (ThrowCancelOnRootAdd)
            {
                throw new CryptographicException("The operation was canceled by the user.") { HResult = HResultErrorCancelled };
            }

            _trustedRoots.Add(publicCertificate.Thumbprint);
        }
    }

    private sealed class FakeProcessRunner : IExternalProcessRunner
    {
        public int CallCount { get; private set; }
        public ProcessRunResult Result { get; set; } = new(0, string.Empty, string.Empty);
        public Func<ProcessRunResult>? OnRun { get; set; }

        public bool IsElevated() => false;

        public Task<ProcessRunResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            bool elevate,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(OnRun is not null ? OnRun() : Result);
        }
    }
}
