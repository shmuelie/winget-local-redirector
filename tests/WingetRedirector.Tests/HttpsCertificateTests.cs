using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Configuration;
using WingetRedirector.Core;
using WingetRedirector.Core.Configuration;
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

        // 5. Custom Kestrel certificate configuration is validated rather than blindly accepted
        var emptyStore = new FakeCertificateStore();
        var emptyManager = new HttpsCertificateManager(emptyStore, new FakeProcessRunner(), () => now);
        IConfiguration missingCustomConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Https:Url"] = "https://localhost:47443",
                ["Kestrel:Endpoints:Https:Certificate:Path"] = "C:\\nonexistent-certs\\custom.pfx",
            })
            .Build();
        HttpsCertificateCheckResult missingCustomResult = emptyManager.Inspect(missingCustomConfig);
        Assert.Equal(HttpsCertificateStatus.CustomInvalid, missingCustomResult.Status);
        Assert.Contains("was not found", missingCustomResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // When a valid trusted non-dev localhost certificate exists in the store, Subject selection resolves as CustomConfigured.
        using X509Certificate2 customLocalhostCert = CreateCustomLocalhostCert(now);
        emptyStore.AddStoreCertificate("My", StoreLocation.CurrentUser, CloneWithPrivateKey(customLocalhostCert));
        emptyStore.AddTrustedRootCertificate(X509CertificateLoader.LoadCertificate(customLocalhostCert.Export(X509ContentType.Cert)));

        IConfiguration defaultCertConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Certificates:Default:Subject"] = "localhost",
            })
            .Build();
        HttpsCertificateCheckResult defaultCertResult = emptyManager.Inspect(defaultCertConfig);
        Assert.Equal(HttpsCertificateStatus.CustomConfigured, defaultCertResult.Status);
        Assert.Equal(customLocalhostCert.Thumbprint, defaultCertResult.Thumbprint);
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

    [Fact]
    public void CustomCertificate_StoreLookup_SupportsThumbprintSubjectLocationsValidationAndPrecedence()
    {
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var store = new FakeCertificateStore();

        // Install a trusted ASP.NET dev cert in CurrentUser\My AND a custom non-dev localhost cert in LocalMachine\My.
        using X509Certificate2 devCert = HttpsCertificateManager.CreateSelfSignedLocalhostDevCertificate(now);
        store.AddPersonalCertificate(CloneWithPrivateKey(devCert));
        store.AddTrustedRootCertificate(X509CertificateLoader.LoadCertificate(devCert.Export(X509ContentType.Cert)));

        using X509Certificate2 machineCert = CreateCustomLocalhostCert(now);
        store.AddStoreCertificate("My", StoreLocation.LocalMachine, CloneWithPrivateKey(machineCert));
        store.AddTrustedRootCertificate(X509CertificateLoader.LoadCertificate(machineCert.Export(X509ContentType.Cert)));

        var manager = new HttpsCertificateManager(store, new FakeProcessRunner(), () => now);

        // 1. Kestrel:Certificates:Default overrides installed dev cert even without Kestrel:Endpoints.
        IConfiguration kestrelDefault = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Certificates:Default:Thumbprint"] = machineCert.Thumbprint,
                ["Kestrel:Certificates:Default:Location"] = "LocalMachine",
            })
            .Build();
        using X509Certificate2? resolvedKestrel = manager.ResolveServerCertificate(
            kestrelDefault, optionsCertificate: null, allowKestrelConfig: true, out HttpsCertificateCheckResult kestrelResult);
        Assert.NotNull(resolvedKestrel);
        Assert.Equal(HttpsCertificateStatus.CustomConfigured, kestrelResult.Status);
        Assert.Equal(machineCert.Thumbprint, resolvedKestrel.Thumbprint);

        // 2. Redirector:HttpsCertificate supports SHA-256 thumbprints with colons/spaces and overrides Kestrel:Certificates:Default.
        string sha256Formatted = string.Join(':', Enumerable.Range(0, 32)
            .Select(i => machineCert.GetCertHashString(HashAlgorithmName.SHA256).Substring(i * 2, 2)));
        var optsCert = new HttpsCertificateConfig
        {
            Thumbprint = sha256Formatted,
            Store = "My",
            Location = "LocalMachine",
        };
        using X509Certificate2? resolvedOpts = manager.ResolveServerCertificate(
            kestrelDefault, optionsCertificate: optsCert, allowKestrelConfig: true, out HttpsCertificateCheckResult optsResult);
        Assert.NotNull(resolvedOpts);
        Assert.Equal(HttpsCertificateStatus.CustomConfigured, optsResult.Status);
        Assert.Equal(machineCert.Thumbprint, resolvedOpts.Thumbprint);
        Assert.Equal("Redirector:HttpsCertificate", optsResult.SourceDescription);

        // 3. Untrusted custom cert returns CustomUntrusted unless AllowInvalid=true.
        using X509Certificate2 untrustedLocalhost = CreateCustomLocalhostCert(now);
        store.AddStoreCertificate("My", StoreLocation.CurrentUser, CloneWithPrivateKey(untrustedLocalhost));
        var untrustedSpec = new HttpsCertificateConfig { Thumbprint = untrustedLocalhost.Thumbprint };
        using (X509Certificate2? uCert = manager.ResolveServerCertificate(null, untrustedSpec, true, out HttpsCertificateCheckResult untrustedResult))
        {
            Assert.NotNull(uCert);
            Assert.Equal(HttpsCertificateStatus.CustomUntrusted, untrustedResult.Status);
            Assert.Contains("does not chain to a trusted root", untrustedResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }

        untrustedSpec.AllowInvalid = true;
        using (X509Certificate2? allowedCert = manager.ResolveServerCertificate(null, untrustedSpec, true, out HttpsCertificateCheckResult allowedResult))
        {
            Assert.NotNull(allowedCert);
            Assert.Equal(HttpsCertificateStatus.CustomConfigured, allowedResult.Status);
        }

        // 4. Expired cert, non-localhost cert, and public-only cert (no private key) all fail as CustomInvalid.
        using X509Certificate2 expiredCert = CreateCustomLocalhostCert(now.AddYears(-2));
        store.AddStoreCertificate("My", StoreLocation.CurrentUser, CloneWithPrivateKey(expiredCert));
        Assert.Equal(
            HttpsCertificateStatus.CustomInvalid,
            manager.Inspect(optionsCertificate: new HttpsCertificateConfig { Thumbprint = expiredCert.Thumbprint }).Status);

        using X509Certificate2 wrongHostCert = CreateNonDevCert(now);
        store.AddStoreCertificate("My", StoreLocation.CurrentUser, CloneWithPrivateKey(wrongHostCert));
        HttpsCertificateCheckResult wrongHostResult = manager.Inspect(
            optionsCertificate: new HttpsCertificateConfig { Thumbprint = wrongHostCert.Thumbprint });
        Assert.Equal(HttpsCertificateStatus.CustomInvalid, wrongHostResult.Status);
        Assert.Contains("localhost", wrongHostResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        using X509Certificate2 pubOnly = X509CertificateLoader.LoadCertificate(untrustedLocalhost.Export(X509ContentType.Cert));
        var pubStore = new FakeCertificateStore();
        pubStore.AddPublicOnlyStoreCertificate("My", StoreLocation.CurrentUser, pubOnly);
        var pubManager = new HttpsCertificateManager(pubStore, new FakeProcessRunner(), () => now);
        HttpsCertificateCheckResult pubOnlyResult = pubManager.Inspect(
            optionsCertificate: new HttpsCertificateConfig { Thumbprint = pubOnly.Thumbprint });
        Assert.Equal(HttpsCertificateStatus.CustomInvalid, pubOnlyResult.Status);
        Assert.Contains("private key", pubOnlyResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CustomCertificate_FileLoading_SupportsPfxAndPemWithEnvVarPasswords()
    {
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        string tempDir = Path.Combine(Path.GetTempPath(), $"wlr-cert-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());
            using X509Certificate2 cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));

            string pfxPath = Path.Combine(tempDir, "localhost.pfx");
            File.WriteAllBytes(pfxPath, cert.Export(X509ContentType.Pfx, "super-secret"));

            string pemCertPath = Path.Combine(tempDir, "localhost.pem");
            string pemKeyPath = Path.Combine(tempDir, "localhost.key");
            string encKeyPath = Path.Combine(tempDir, "localhost-enc.key");
            File.WriteAllText(pemCertPath, cert.ExportCertificatePem());
            File.WriteAllText(pemKeyPath, rsa.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(encKeyPath, rsa.ExportEncryptedPkcs8PrivateKeyPem("pem-secret", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000)));

            var store = new FakeCertificateStore();
            store.AddTrustedRootCertificate(X509CertificateLoader.LoadCertificate(cert.Export(X509ContentType.Cert)));

            var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["WLR_PFX_PWD"] = "super-secret",
                ["WLR_PEM_PWD"] = "pem-secret",
            };
            var manager = new HttpsCertificateManager(store, new FakeProcessRunner(), () => now, key => env.TryGetValue(key, out string? v) ? v : null);

            // 1. PFX with PasswordEnvironmentVariable succeeds.
            using (X509Certificate2? loadedPfx = manager.ResolveServerCertificate(
                null,
                new HttpsCertificateConfig { Path = pfxPath, PasswordEnvironmentVariable = "WLR_PFX_PWD" },
                allowKestrelConfig: true,
                out HttpsCertificateCheckResult pfxResult))
            {
                Assert.NotNull(loadedPfx);
                Assert.True(loadedPfx.HasPrivateKey);
                Assert.Equal(HttpsCertificateStatus.CustomConfigured, pfxResult.Status);
                Assert.Equal(cert.Thumbprint, loadedPfx.Thumbprint);
            }

            // 2. Unset PasswordEnvironmentVariable fails with actionable message.
            HttpsCertificateCheckResult missingEnvResult = manager.Inspect(
                optionsCertificate: new HttpsCertificateConfig { Path = pfxPath, PasswordEnvironmentVariable = "WLR_MISSING_VAR" });
            Assert.Equal(HttpsCertificateStatus.CustomInvalid, missingEnvResult.Status);
            Assert.Contains("WLR_MISSING_VAR", missingEnvResult.ErrorMessage, StringComparison.Ordinal);

            // 3. Unencrypted PEM cert + key succeeds and produces a certificate with a private key.
            using (X509Certificate2? loadedPem = manager.ResolveServerCertificate(
                null,
                new HttpsCertificateConfig { Path = pemCertPath, KeyPath = pemKeyPath },
                allowKestrelConfig: true,
                out HttpsCertificateCheckResult pemResult))
            {
                Assert.NotNull(loadedPem);
                Assert.True(loadedPem.HasPrivateKey);
                Assert.Equal(HttpsCertificateStatus.CustomConfigured, pemResult.Status);
                Assert.Equal(cert.Thumbprint, loadedPem.Thumbprint);
            }

            // 4. Encrypted PEM cert + key with PasswordEnvironmentVariable succeeds.
            using (X509Certificate2? loadedEncPem = manager.ResolveServerCertificate(
                null,
                new HttpsCertificateConfig { Path = pemCertPath, KeyPath = encKeyPath, PasswordEnvironmentVariable = "WLR_PEM_PWD" },
                allowKestrelConfig: true,
                out HttpsCertificateCheckResult encPemResult))
            {
                Assert.NotNull(loadedEncPem);
                Assert.True(loadedEncPem.HasPrivateKey);
                Assert.Equal(HttpsCertificateStatus.CustomConfigured, encPemResult.Status);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CustomCertificate_ValidatorTrayMenuAndMdmLockdown_EnforceInvariants()
    {
        var validator = new RedirectorOptionsValidator();

        // Mixed store + file fails validation.
        var mixed = new RedirectorOptions
        {
            HttpsCertificate = new HttpsCertificateConfig { Path = "C:\\cert.pfx", Thumbprint = new string('A', 40) },
        };
        Assert.True(validator.Validate(null, mixed).Failed);

        // Both thumbprint and subject fails validation.
        var bothStore = new RedirectorOptions
        {
            HttpsCertificate = new HttpsCertificateConfig { Thumbprint = new string('A', 40), Subject = "localhost" },
        };
        Assert.True(validator.Validate(null, bothStore).Failed);

        // Invalid store location fails validation.
        var badLocation = new RedirectorOptions
        {
            HttpsCertificate = new HttpsCertificateConfig { Subject = "localhost", Location = "Enterprise" },
        };
        Assert.True(validator.Validate(null, badLocation).Failed);

        // Invalid thumbprint length fails validation.
        var badThumb = new RedirectorOptions
        {
            HttpsCertificate = new HttpsCertificateConfig { Thumbprint = "1234" },
        };
        Assert.True(validator.Validate(null, badThumb).Failed);

        // KeyPath without Path fails validation.
        var keyOnly = new RedirectorOptions
        {
            HttpsCertificate = new HttpsCertificateConfig { KeyPath = "C:\\localhost.key" },
        };
        Assert.True(validator.Validate(null, keyOnly).Failed);

        // Tray menu for CustomInvalid / CustomUntrusted offers Retry Start Server, never Install & Trust Certificate.
        var customInvalidState = new TrayMenuState(
            AppVersion: "0.7.1",
            ServerRunning: false,
            CertificateStatus: HttpsCertificateStatus.CustomInvalid,
            ServerUrl: "https://localhost:47443",
            PackageCount: 1,
            SourceCount: 0,
            InspectedEntryCount: 0,
            SourceOperationInProgress: false,
            CertificateOperationInProgress: false,
            LastStartupError: "Custom HTTPS cert invalid");
        IReadOnlyList<TrayMenuItem> invalidMenu = TrayApplicationContext.BuildMenuItems(customInvalidState);
        Assert.Equal("Custom HTTPS cert invalid", Assert.Single(invalidMenu, m => m.Id == TrayApplicationContext.MenuStatusDetail).Text);
        Assert.DoesNotContain(invalidMenu, m => m.Id == TrayApplicationContext.MenuInstallHttpsCert);
        Assert.Single(invalidMenu, m => m.Id == TrayApplicationContext.MenuRetryStartServer);

        var customUntrustedMenu = TrayApplicationContext.BuildMenuItems(customInvalidState with
        {
            CertificateStatus = HttpsCertificateStatus.CustomUntrusted,
            LastStartupError = null,
        });
        Assert.Equal("Custom HTTPS cert untrusted", Assert.Single(customUntrustedMenu, m => m.Id == TrayApplicationContext.MenuStatusDetail).Text);
        Assert.DoesNotContain(customUntrustedMenu, m => m.Id == TrayApplicationContext.MenuInstallHttpsCert);
        Assert.Single(customUntrustedMenu, m => m.Id == TrayApplicationContext.MenuRetryStartServer);

        // MDM AllowUserConfig=false ignores user-file Kestrel:Certificates:Default and honors only machine policy JSON.
        IConfiguration mergedWithUserKestrel = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Certificates:Default:Subject"] = "localhost",
            })
            .Build();
        IConfiguration lockedKestrel = Program.BuildEffectiveKestrelConfiguration(
            mergedWithUserKestrel,
            allowUserConfig: false,
            machinePolicyJsonPath: null);
        Assert.False(HttpsCertificateManager.HasCustomKestrelCertificate(lockedKestrel));

        IConfiguration unlockedKestrel = Program.BuildEffectiveKestrelConfiguration(
            mergedWithUserKestrel,
            allowUserConfig: true,
            machinePolicyJsonPath: null);
        Assert.True(HttpsCertificateManager.HasCustomKestrelCertificate(unlockedKestrel));
    }

    [Fact]
    public async Task BuildWebApplicationInternal_WhenCertificateMissing_BuildsForTrayDegradedModeAndConsoleExitsWithGuidance()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        string tempDir = Path.Combine(Path.GetTempPath(), $"wlr-startup-missing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string userConfigPath = Path.Combine(tempDir, "appsettings.json");
        string logFilePath = Path.Combine(tempDir, "logs", "redirector.log");

        try
        {
            var store = new FakeCertificateStore();
            var runner = new FakeProcessRunner { Result = new ProcessRunResult(2, string.Empty, "not found", NotFound: true) };
            var manager = new HttpsCertificateManager(store, runner, () => now);

            // 1. Tray startup on a clean machine without any HTTPS cert builds cleanly instead of crashing in Kestrel Build().
            await using (Microsoft.AspNetCore.Builder.WebApplication trayApp = Program.BuildWebApplicationInternal(
                [],
                useTrayParentWindow: true,
                configureBuilder: null,
                suppressConsoleLogging: true,
                sharedWindowProvider: null,
                certificateManager: manager,
                userConfigPath: userConfigPath,
                logFilePath: logFilePath))
            {
                HttpsCertificateCheckResult check = Program.InspectEffectiveCertificate(trayApp, manager);
                Assert.Equal(HttpsCertificateStatus.Missing, check.Status);
                Assert.Equal(RedirectorOptions.DefaultPort, Program.ResolveConfiguredPort(trayApp));
            }

            // 2. Console/headless mode prints actionable guidance and exits non-zero without running Kestrel.
            using var stderr = new StringWriter();
            bool ran = false;
            int exitCode = Program.RunConsoleMode(
                [],
                manager,
                stderr,
                userConfigPath: userConfigPath,
                logFilePath: logFilePath,
                runApp: _ => ran = true);

            Assert.Equal(1, exitCode);
            Assert.False(ran);
            string expectedGuidance = HttpsCertificateManager.FormatActionableGuidance(HttpsCertificateStatus.Missing);
            Assert.Contains(expectedGuidance, stderr.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(logFilePath));
            Assert.Contains(expectedGuidance, File.ReadAllText(logFilePath), StringComparison.Ordinal);

            // 3. After self-contained certificate install & trust, rebuilding resolves Trusted cert cleanly.
            HttpsCertificateInstallResult installResult = await manager.InstallAndTrustAsync(ct);
            Assert.Equal(HttpsCertificateInstallStatus.Succeeded, installResult.Status);

            await using (Microsoft.AspNetCore.Builder.WebApplication recoveredApp = Program.BuildWebApplicationInternal(
                [],
                useTrayParentWindow: true,
                configureBuilder: null,
                suppressConsoleLogging: true,
                sharedWindowProvider: null,
                certificateManager: manager,
                userConfigPath: userConfigPath,
                logFilePath: logFilePath))
            {
                HttpsCertificateCheckResult check = Program.InspectEffectiveCertificate(recoveredApp, manager);
                Assert.Equal(HttpsCertificateStatus.Trusted, check.Status);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"Redirector":{"HttpsCertificate":{"Path":"C:\\nonexistent-wlr-cert\\custom.pfx"}}}""")]
    [InlineData("""{"Kestrel":{"Certificates":{"Default":{"Path":"C:\\nonexistent-wlr-cert\\default.pfx"}}}}""")]
    [InlineData("""{"Kestrel":{"Endpoints":{"Https":{"Url":"https://localhost:47443","Certificate":{"Path":"C:\\nonexistent-wlr-cert\\endpoint.pfx"}}}}}""")]
    public async Task BuildWebApplicationInternal_WhenCustomCertificateInvalid_BuildsWithoutThrowingAndConsoleExitsWithGuidance(string configJson)
    {
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        string tempDir = Path.Combine(Path.GetTempPath(), $"wlr-startup-invalid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string userConfigPath = Path.Combine(tempDir, "appsettings.json");
        string logFilePath = Path.Combine(tempDir, "logs", "redirector.log");
        await File.WriteAllTextAsync(userConfigPath, configJson, TestContext.Current.CancellationToken);

        try
        {
            var store = new FakeCertificateStore();
            var manager = new HttpsCertificateManager(store, new FakeProcessRunner(), () => now);

            await using (Microsoft.AspNetCore.Builder.WebApplication trayApp = Program.BuildWebApplicationInternal(
                [],
                useTrayParentWindow: true,
                configureBuilder: null,
                suppressConsoleLogging: true,
                sharedWindowProvider: null,
                certificateManager: manager,
                userConfigPath: userConfigPath,
                logFilePath: logFilePath))
            {
                HttpsCertificateCheckResult check = Program.InspectEffectiveCertificate(trayApp, manager);
                Assert.Equal(HttpsCertificateStatus.CustomInvalid, check.Status);
                Assert.Contains("was not found", check.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            }

            using var stderr = new StringWriter();
            bool ran = false;
            int exitCode = Program.RunConsoleMode(
                [],
                manager,
                stderr,
                userConfigPath: userConfigPath,
                logFilePath: logFilePath,
                runApp: _ => ran = true);

            Assert.Equal(1, exitCode);
            Assert.False(ran);
            Assert.Contains("was not found", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ResolveDefaultLogFilePath_AccountsForMsixVfsRedirection()
    {
        const string localAppData = @"C:\Users\Alice\AppData\Local";

        Assert.Equal(
            @"C:\Users\Alice\AppData\Local\winget-local-redirector\logs\redirector.log",
            Program.ResolveDefaultLogFilePath(localAppData, packageFamilyName: null));
        Assert.Equal(
            @"C:\Users\Alice\AppData\Local\winget-local-redirector\logs\redirector.log",
            Program.ResolveDefaultLogFilePath(localAppData, packageFamilyName: "   "));

        Assert.Equal(
            @"C:\Users\Alice\AppData\Local\Packages\56889Shmuelie.LocalRedirectorforWinGet_m0b1kt2xmg4z0\LocalCache\Local\winget-local-redirector\logs\redirector.log",
            Program.ResolveDefaultLogFilePath(localAppData, "56889Shmuelie.LocalRedirectorforWinGet_m0b1kt2xmg4z0"));
    }

    private static X509Certificate2 CreateCustomLocalhostCert(DateTimeOffset now)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        req.CertificateExtensions.Add(san.Build());
        using X509Certificate2 ephemeral = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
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
        private readonly List<(string StoreName, StoreLocation Location, byte[] Bytes, bool HasPrivateKey)> _storeEntries = [];
        private readonly HashSet<string> _trustedRoots = new(StringComparer.OrdinalIgnoreCase);

        public bool ThrowCancelOnRootAdd { get; set; }
        public int PersonalCertificatesCount => _storeEntries.Count(e => e.StoreName.Equals("My", StringComparison.OrdinalIgnoreCase) && e.Location == StoreLocation.CurrentUser);
        public int TrustedRootCount => _trustedRoots.Count;

        public IReadOnlyList<X509Certificate2> GetPersonalCertificates()
            => GetStoreCertificates("My", StoreLocation.CurrentUser);

        public IReadOnlyList<X509Certificate2> GetStoreCertificates(string storeName, StoreLocation location)
            => _storeEntries
                .Where(e => e.StoreName.Equals(storeName, StringComparison.OrdinalIgnoreCase) && e.Location == location)
                .Select(e => e.HasPrivateKey
                    ? X509CertificateLoader.LoadPkcs12(e.Bytes, null, X509KeyStorageFlags.Exportable)
                    : X509CertificateLoader.LoadCertificate(e.Bytes))
                .ToList();

        public IReadOnlySet<string> GetTrustedRootThumbprints()
            => new HashSet<string>(_trustedRoots, StringComparer.OrdinalIgnoreCase);

        public void AddPersonalCertificate(X509Certificate2 certificate)
            => AddStoreCertificate("My", StoreLocation.CurrentUser, certificate);

        public void AddStoreCertificate(string storeName, StoreLocation location, X509Certificate2 certificate)
            => _storeEntries.Add((storeName, location, certificate.Export(X509ContentType.Pfx), true));

        public void AddPublicOnlyStoreCertificate(string storeName, StoreLocation location, X509Certificate2 certificate)
            => _storeEntries.Add((storeName, location, certificate.Export(X509ContentType.Cert), false));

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
