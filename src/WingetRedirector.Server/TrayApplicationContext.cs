using System.Diagnostics;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using WingetRedirector.Core;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Server;

internal sealed record TrayMenuState(
    string AppVersion,
    bool ServerRunning,
    HttpsCertificateStatus CertificateStatus,
    string ServerUrl,
    int PackageCount,
    int SourceCount,
    int InspectedEntryCount,
    bool SourceOperationInProgress,
    bool CertificateOperationInProgress,
    AppStartupState StartupState = AppStartupState.Unpackaged,
    bool StartupOperationInProgress = false,
    bool IsPolicyActive = false,
    bool AllowUserConfig = true,
    bool AllowUserSources = true,
    string? LastStartupError = null,
    bool ServerOperationInProgress = false);

internal sealed record TrayCertificateTransitionResult(
    bool ServerStarted,
    string BalloonMessage,
    TrayBalloonSeverity BalloonSeverity,
    HttpsCertificateStatus UpdatedCertificateStatus,
    string? StartupErrorShort = null);

internal sealed record TrayServerStartResult(
    bool ServerStarted,
    string BalloonMessage,
    TrayBalloonSeverity BalloonSeverity,
    string? StartupErrorShort = null);

internal sealed record TrayStartupToggleResult(
    AppStartupState UpdatedState,
    string BalloonMessage,
    TrayBalloonSeverity BalloonSeverity,
    bool OpenedSettingsUri);

internal sealed class TrayApplicationContext : IDisposable
{
    internal const int MenuStatus = 1;
    internal const int MenuAddWinGetSource = 2;
    internal const int MenuRemoveWinGetSource = 3;
    internal const int MenuCopyCommand = 4;
    internal const int MenuSignIn = 5;
    internal const int MenuOpenConfig = 6;
    internal const int MenuOpenLogs = 7;
    internal const int MenuRefreshBuilds = 8;
    internal const int MenuClearCache = 9;
    internal const int MenuExit = 10;
    internal const int MenuInstallHttpsCert = 11;
    internal const int MenuStartWithWindows = 12;
    internal const int MenuRetryStartServer = 13;
    internal const int MenuStatusDetail = 14;
    internal const int MenuStatusStats = 15;
    internal const int MenuStatusPolicy = 16;

    private readonly Lock _stateLock = new();
    private WebApplication _app;
    private bool _serverRunning;
    private HttpsCertificateStatus _certificateStatus;
    private AppStartupState _startupState;
    private string? _lastStartupError;
    private ILogger<TrayApplicationContext> _logger;
    private readonly string _userConfigPath;
    private readonly string _logFilePath;
    private readonly nint _ownedIconHandle;
    private readonly Win32TrayHost _trayHost;
    private readonly WinGetSourceManager _sourceManager;
    private readonly HttpsCertificateManager _certificateManager;
    private readonly IStartupTaskService _startupTaskService;
    private readonly ISettingsUriLauncher _settingsUriLauncher;
    private readonly Func<CancellationToken, Task<WebApplication>>? _startServerAsync;
    private int _sourceOpInProgress;
    private int _certOpInProgress;
    private int _startupOpInProgress;
    private int _serverOpInProgress;

    public TrayApplicationContext(
        WebApplication app,
        TrayParentWindowProvider windowProvider,
        string userConfigPath,
        string logFilePath,
        WinGetSourceManager? sourceManager = null,
        bool initialServerRunning = true,
        HttpsCertificateStatus initialCertificateStatus = HttpsCertificateStatus.Trusted,
        Func<CancellationToken, Task<WebApplication>>? startServerAsync = null,
        HttpsCertificateManager? certificateManager = null,
        IStartupTaskService? startupTaskService = null,
        ISettingsUriLauncher? settingsUriLauncher = null,
        StartupErrorInfo? initialStartupError = null)
    {
        _app = app;
        _serverRunning = initialServerRunning;
        _certificateStatus = initialCertificateStatus;
        _lastStartupError = initialStartupError?.ShortStatus;
        _userConfigPath = userConfigPath;
        _logFilePath = logFilePath;
        _sourceManager = sourceManager ?? new WinGetSourceManager();
        _certificateManager = certificateManager ?? new HttpsCertificateManager();
        _startupTaskService = startupTaskService ?? app.Services.GetService<IStartupTaskService>() ?? new WindowsStartupTaskService();
        _settingsUriLauncher = settingsUriLauncher ?? app.Services.GetService<ISettingsUriLauncher>() ?? new ShellSettingsUriLauncher();
        _startupState = AppStartupState.Unpackaged;
        _startServerAsync = startServerAsync;
        _logger = app.Services.GetRequiredService<ILogger<TrayApplicationContext>>();

        _ = RefreshStartupStateAsync();

        _ = TryLoadAppIconHandle(out _ownedIconHandle, out _, out _);

        string trayTitle = FormatTrayTooltip(_serverRunning, ResolveDisplayServerUrl(), _certificateStatus, _lastStartupError);
        var contextMenuHost = new WinUiTrayContextMenuHost(_logger);
        _trayHost = new Win32TrayHost(trayTitle, _ownedIconHandle, BuildMenuItems, HandleMenuCommand, contextMenuHost);
        windowProvider.SetWindowHandle(_trayHost.WindowHandle);

        if (!_serverRunning)
        {
            if (_certificateStatus is HttpsCertificateStatus.Trusted
                or HttpsCertificateStatus.CustomConfigured
                or HttpsCertificateStatus.CustomInvalid
                or HttpsCertificateStatus.CustomUntrusted)
            {
                string startupMessage = initialStartupError?.DetailedMessage
                    ?? (_certificateStatus is HttpsCertificateStatus.CustomInvalid or HttpsCertificateStatus.CustomUntrusted
                        ? HttpsCertificateManager.FormatActionableGuidance(_certificateStatus)
                        : "The HTTPS server failed to start. Right-click the tray icon to open logs, edit user config, or retry.");
                TrayBalloonSeverity severity = _certificateStatus == HttpsCertificateStatus.CustomUntrusted
                    ? TrayBalloonSeverity.Warning
                    : TrayBalloonSeverity.Error;
                _trayHost.ShowBalloonTip("WinGet Local Redirector", startupMessage, severity);
            }
            else
            {
                string startupMessage = _certificateStatus == HttpsCertificateStatus.PresentButUntrusted
                    ? "Localhost HTTPS certificate is untrusted and the server is stopped. Right-click the tray icon and choose 'Install & Trust Certificate'."
                    : "No localhost HTTPS certificate was found and the server is stopped. Right-click the tray icon and choose 'Install & Trust Certificate'.";
                _trayHost.ShowBalloonTip("WinGet Local Redirector", startupMessage, TrayBalloonSeverity.Warning);
            }
        }
    }

    internal WebApplication CurrentApp
    {
        get
        {
            lock (_stateLock)
            {
                return _app;
            }
        }
    }

    internal bool IsServerRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _serverRunning;
            }
        }
    }

    public void RunMessageLoop() => _trayHost.RunMessageLoop();

    internal static bool TryLoadAppIconHandle(out nint iconHandle, out int width, out int height)
    {
        using Stream? stream = typeof(TrayApplicationContext).Assembly
            .GetManifestResourceStream("WingetRedirector.Server.Assets.app.ico");
        if (stream is null)
        {
            iconHandle = nint.Zero;
            width = 0;
            height = 0;
            return false;
        }

        return Win32IconLoader.TryLoadFromIcoStream(stream, out iconHandle, out width, out height);
    }

    internal static string FormatTrayTooltip(
        bool serverRunning,
        string serverUrl,
        HttpsCertificateStatus certificateStatus,
        string? lastStartupError = null)
    {
        string title = serverRunning
            ? $"WinGet Local Redirector ({serverUrl})"
            : certificateStatus switch
            {
                HttpsCertificateStatus.Trusted or HttpsCertificateStatus.CustomConfigured =>
                    string.IsNullOrWhiteSpace(lastStartupError)
                        ? "WinGet Local Redirector (server stopped)"
                        : $"WinGet Local Redirector ({lastStartupError} - stopped)",
                HttpsCertificateStatus.CustomInvalid =>
                    string.IsNullOrWhiteSpace(lastStartupError)
                        ? "WinGet Local Redirector (custom HTTPS cert invalid - stopped)"
                        : $"WinGet Local Redirector ({lastStartupError} - stopped)",
                HttpsCertificateStatus.CustomUntrusted =>
                    string.IsNullOrWhiteSpace(lastStartupError)
                        ? "WinGet Local Redirector (custom HTTPS cert untrusted - stopped)"
                        : $"WinGet Local Redirector ({lastStartupError} - stopped)",
                HttpsCertificateStatus.PresentButUntrusted =>
                    "WinGet Local Redirector (HTTPS certificate untrusted - stopped)",
                _ => "WinGet Local Redirector (HTTPS certificate required - stopped)",
            };
        return title.Length > 127 ? title[..127] : title;
    }

    internal static string FormatShortVersion(string appVersion)
    {
        if (string.IsNullOrWhiteSpace(appVersion))
        {
            return "0.0.0";
        }

        int plusIndex = appVersion.IndexOf('+');
        string trimmed = plusIndex > 0 ? appVersion[..plusIndex] : appVersion;
        return trimmed.TrimStart('v', 'V');
    }

    internal static IReadOnlyList<TrayMenuItem> BuildMenuItems(TrayMenuState state)
    {
        string shortVersion = FormatShortVersion(state.AppVersion);
        bool isCustomCert = state.CertificateStatus is HttpsCertificateStatus.CustomConfigured
            or HttpsCertificateStatus.CustomInvalid
            or HttpsCertificateStatus.CustomUntrusted;
        bool showRetryWhenStopped = state.CertificateStatus == HttpsCertificateStatus.Trusted || isCustomCert;

        string statusHeader = state.ServerRunning
            ? $"v{shortVersion} · Running"
            : $"v{shortVersion} · Stopped";

        string statusDetail = state.ServerRunning
            ? state.ServerUrl
            : state.CertificateStatus switch
            {
                HttpsCertificateStatus.Trusted or HttpsCertificateStatus.CustomConfigured =>
                    string.IsNullOrWhiteSpace(state.LastStartupError) ? "Server failed to start" : state.LastStartupError,
                HttpsCertificateStatus.CustomInvalid =>
                    string.IsNullOrWhiteSpace(state.LastStartupError) ? "Custom HTTPS cert invalid" : state.LastStartupError,
                HttpsCertificateStatus.CustomUntrusted =>
                    string.IsNullOrWhiteSpace(state.LastStartupError) ? "Custom HTTPS cert untrusted" : state.LastStartupError,
                HttpsCertificateStatus.PresentButUntrusted => "HTTPS certificate untrusted",
                _ => "HTTPS certificate required",
            };

        List<TrayMenuItem> items =
        [
            new TrayMenuItem(
                MenuStatus,
                statusHeader,
                IsEnabled: false,
                Kind: TrayMenuItemKind.Header,
                Glyph: state.ServerRunning ? "\uE73E" : "\uE783"),
            new TrayMenuItem(MenuStatusDetail, statusDetail, IsEnabled: false, Kind: TrayMenuItemKind.Header),
        ];

        if (state.ServerRunning)
        {
            string pkgLabel = state.PackageCount == 1 ? "pkg" : "pkgs";
            string sourceLabel = state.SourceCount == 1 ? "source" : "sources";
            items.Add(new TrayMenuItem(
                MenuStatusStats,
                $"{state.PackageCount} {pkgLabel}, {state.SourceCount} {sourceLabel} · {state.InspectedEntryCount} cached",
                IsEnabled: false,
                Kind: TrayMenuItemKind.Header));
        }

        if (state.IsPolicyActive)
        {
            string policyText = !state.AllowUserConfig || !state.AllowUserSources
                ? "MDM Policy (Locked)"
                : "MDM Policy";
            items.Add(new TrayMenuItem(
                MenuStatusPolicy,
                policyText,
                IsEnabled: false,
                Kind: TrayMenuItemKind.Header,
                Glyph: "\uE72E"));
        }

        items.Add(new TrayMenuItem(0, null, IsSeparator: true, Kind: TrayMenuItemKind.Separator));

        if (!state.ServerRunning)
        {
            if (showRetryWhenStopped)
            {
                items.Add(new TrayMenuItem(
                    MenuRetryStartServer,
                    state.ServerOperationInProgress
                        ? "Starting Server..."
                        : "Retry Start Server",
                    IsEnabled: !state.ServerOperationInProgress,
                    Kind: TrayMenuItemKind.Action,
                    Glyph: "\uE768"));
            }
            else
            {
                items.Add(new TrayMenuItem(
                    MenuInstallHttpsCert,
                    state.CertificateOperationInProgress
                        ? "Installing Certificate..."
                        : "Install & Trust Certificate",
                    IsEnabled: !state.CertificateOperationInProgress,
                    Kind: TrayMenuItemKind.Action,
                    Glyph: "\uEB95"));
            }
            items.Add(new TrayMenuItem(0, null, IsSeparator: true, Kind: TrayMenuItemKind.Separator));
        }

        items.Add(new TrayMenuItem(MenuAddWinGetSource, "Add to WinGet Sources", IsEnabled: state.ServerRunning && !state.SourceOperationInProgress, Kind: TrayMenuItemKind.Action, Glyph: "\uE710"));
        items.Add(new TrayMenuItem(MenuRemoveWinGetSource, "Remove WinGet Source", IsEnabled: !state.SourceOperationInProgress, Kind: TrayMenuItemKind.Action, Glyph: "\uE74D"));
        items.Add(new TrayMenuItem(MenuCopyCommand, "Copy 'winget source add'", Kind: TrayMenuItemKind.Action, Glyph: "\uE8C8"));
        items.Add(new TrayMenuItem(0, null, IsSeparator: true, Kind: TrayMenuItemKind.Separator));

        if (state.ServerRunning && !isCustomCert)
        {
            items.Add(new TrayMenuItem(
                MenuInstallHttpsCert,
                state.CertificateOperationInProgress
                    ? "Installing Certificate..."
                    : "Install & Trust Certificate",
                IsEnabled: !state.CertificateOperationInProgress,
                Kind: TrayMenuItemKind.Action,
                Glyph: "\uEB95"));
        }

        items.Add(new TrayMenuItem(MenuSignIn, "Sign In / Refresh ADO", Kind: TrayMenuItemKind.Action, Glyph: "\uE77B"));
        if (state.StartupState != AppStartupState.Unpackaged)
        {
            string startupText = state.StartupOperationInProgress
                ? "Updating Auto-Start..."
                : state.StartupState.IsPolicyControlled()
                    ? "Start with Windows (Policy)"
                    : "Start with Windows";
            items.Add(new TrayMenuItem(
                MenuStartWithWindows,
                startupText,
                IsEnabled: !state.StartupOperationInProgress && !state.StartupState.IsPolicyControlled(),
                IsChecked: state.StartupState.IsEnabled(),
                Kind: TrayMenuItemKind.Toggle));
        }

        bool userConfigFullyLocked = !state.AllowUserConfig && !state.AllowUserSources;
        items.Add(new TrayMenuItem(
            MenuOpenConfig,
            userConfigFullyLocked ? "Open User Config (Locked)" : "Open User Config",
            IsEnabled: !userConfigFullyLocked,
            Kind: TrayMenuItemKind.Action,
            Glyph: "\uE713"));
        items.Add(new TrayMenuItem(MenuOpenLogs, "Open Logs", Kind: TrayMenuItemKind.Action, Glyph: "\uE9F5"));
        items.Add(new TrayMenuItem(MenuRefreshBuilds, "Refresh Build List", Kind: TrayMenuItemKind.Action, Glyph: "\uE72C"));
        items.Add(new TrayMenuItem(MenuClearCache, "Clear Metadata Cache", Kind: TrayMenuItemKind.Action, Glyph: "\uEA99"));
        items.Add(new TrayMenuItem(0, null, IsSeparator: true, Kind: TrayMenuItemKind.Separator));
        items.Add(new TrayMenuItem(MenuExit, "Exit", Kind: TrayMenuItemKind.Action, Glyph: "\uE7E8"));

        return items;
    }

    internal static async Task<TrayStartupToggleResult> ExecuteStartupToggleAsync(
        IStartupTaskService startupTaskService,
        ISettingsUriLauncher settingsUriLauncher,
        CancellationToken cancellationToken = default)
    {
        AppStartupState current = await startupTaskService.GetStateAsync(cancellationToken).ConfigureAwait(false);

        if (current == AppStartupState.Unpackaged)
        {
            return new TrayStartupToggleResult(
                UpdatedState: current,
                BalloonMessage: WindowsStartupTaskService.FormatMessage(current),
                BalloonSeverity: TrayBalloonSeverity.Warning,
                OpenedSettingsUri: false);
        }

        if (current == AppStartupState.DisabledByUser)
        {
            bool opened = settingsUriLauncher.TryOpenUri(WindowsStartupTaskService.StartupAppsSettingsUri);
            return new TrayStartupToggleResult(
                UpdatedState: current,
                BalloonMessage: WindowsStartupTaskService.FormatMessage(current, desiredEnabled: true),
                BalloonSeverity: TrayBalloonSeverity.Warning,
                OpenedSettingsUri: opened);
        }

        if (current.IsPolicyControlled())
        {
            return new TrayStartupToggleResult(
                UpdatedState: current,
                BalloonMessage: WindowsStartupTaskService.FormatMessage(current),
                BalloonSeverity: TrayBalloonSeverity.Info,
                OpenedSettingsUri: false);
        }

        if (current == AppStartupState.Enabled)
        {
            AppStartupState updated = await startupTaskService.DisableAsync(cancellationToken).ConfigureAwait(false);
            bool disabled = !updated.IsEnabled();
            return new TrayStartupToggleResult(
                UpdatedState: updated,
                BalloonMessage: WindowsStartupTaskService.FormatMessage(updated, desiredEnabled: false),
                BalloonSeverity: disabled ? TrayBalloonSeverity.Info : TrayBalloonSeverity.Warning,
                OpenedSettingsUri: false);
        }

        AppStartupState enabledResult = await startupTaskService.EnableAsync(cancellationToken).ConfigureAwait(false);
        if (enabledResult == AppStartupState.DisabledByUser)
        {
            bool opened = settingsUriLauncher.TryOpenUri(WindowsStartupTaskService.StartupAppsSettingsUri);
            return new TrayStartupToggleResult(
                UpdatedState: enabledResult,
                BalloonMessage: WindowsStartupTaskService.FormatMessage(enabledResult, desiredEnabled: true),
                BalloonSeverity: TrayBalloonSeverity.Warning,
                OpenedSettingsUri: opened);
        }

        return new TrayStartupToggleResult(
            UpdatedState: enabledResult,
            BalloonMessage: WindowsStartupTaskService.FormatMessage(enabledResult, desiredEnabled: true),
            BalloonSeverity: enabledResult.IsEnabled() ? TrayBalloonSeverity.Info : TrayBalloonSeverity.Warning,
            OpenedSettingsUri: false);
    }

    internal static async Task<TrayCertificateTransitionResult> ExecuteInstallAndStartAsync(
        bool currentlyRunning,
        HttpsCertificateStatus currentStatus,
        Func<CancellationToken, Task<HttpsCertificateInstallResult>> installCertificateAsync,
        Func<CancellationToken, Task<string>> startOrRestartServerAsync,
        int configuredPort = RedirectorOptions.DefaultPort,
        CancellationToken cancellationToken = default)
    {
        HttpsCertificateInstallResult installResult = await installCertificateAsync(cancellationToken).ConfigureAwait(false);

        if (installResult.Status == HttpsCertificateInstallStatus.Cancelled)
        {
            return new TrayCertificateTransitionResult(
                ServerStarted: false,
                BalloonMessage: installResult.Message,
                BalloonSeverity: TrayBalloonSeverity.Warning,
                UpdatedCertificateStatus: currentStatus);
        }

        if (installResult.Status == HttpsCertificateInstallStatus.Failed)
        {
            return new TrayCertificateTransitionResult(
                ServerStarted: false,
                BalloonMessage: installResult.Message,
                BalloonSeverity: TrayBalloonSeverity.Error,
                UpdatedCertificateStatus: currentStatus);
        }

        if (installResult.Status == HttpsCertificateInstallStatus.AlreadyTrusted && currentlyRunning)
        {
            return new TrayCertificateTransitionResult(
                ServerStarted: false,
                BalloonMessage: installResult.Message,
                BalloonSeverity: TrayBalloonSeverity.Info,
                UpdatedCertificateStatus: HttpsCertificateStatus.Trusted);
        }

        try
        {
            string url = await startOrRestartServerAsync(cancellationToken).ConfigureAwait(false);
            string verb = currentlyRunning ? "restarted" : "started";
            return new TrayCertificateTransitionResult(
                ServerStarted: true,
                BalloonMessage: $"HTTPS certificate trusted and server {verb} at {url}.",
                BalloonSeverity: TrayBalloonSeverity.Info,
                UpdatedCertificateStatus: HttpsCertificateStatus.Trusted,
                StartupErrorShort: null);
        }
        catch (Exception ex)
        {
            StartupErrorInfo errorInfo = ServerStartupDiagnostics.Classify(ex, configuredPort);
            return new TrayCertificateTransitionResult(
                ServerStarted: false,
                BalloonMessage: $"HTTPS certificate was trusted, but the server failed to start: {errorInfo.DetailedMessage}",
                BalloonSeverity: TrayBalloonSeverity.Error,
                UpdatedCertificateStatus: HttpsCertificateStatus.Trusted,
                StartupErrorShort: errorInfo.ShortStatus);
        }
    }

    internal static async Task<TrayServerStartResult> ExecuteRetryStartAsync(
        Func<CancellationToken, Task<string>> startOrRestartServerAsync,
        int configuredPort = RedirectorOptions.DefaultPort,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string url = await startOrRestartServerAsync(cancellationToken).ConfigureAwait(false);
            return new TrayServerStartResult(
                ServerStarted: true,
                BalloonMessage: $"Server started at {url}.",
                BalloonSeverity: TrayBalloonSeverity.Info,
                StartupErrorShort: null);
        }
        catch (Exception ex)
        {
            StartupErrorInfo errorInfo = ServerStartupDiagnostics.Classify(ex, configuredPort);
            return new TrayServerStartResult(
                ServerStarted: false,
                BalloonMessage: errorInfo.DetailedMessage,
                BalloonSeverity: TrayBalloonSeverity.Error,
                StartupErrorShort: errorInfo.ShortStatus);
        }
    }

    private IReadOnlyList<TrayMenuItem> BuildMenuItems()
    {
        WebApplication app;
        bool serverRunning;
        HttpsCertificateStatus certStatus;
        AppStartupState startupState;
        string? lastStartupError;
        lock (_stateLock)
        {
            app = _app;
            serverRunning = _serverRunning;
            certStatus = _certificateStatus;
            startupState = _startupState;
            lastStartupError = _lastStartupError;
        }

        _ = RefreshStartupStateAsync();

        RedirectorOptions opts = app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        IMetadataCache cache = app.Services.GetRequiredService<IMetadataCache>();
        EffectivePolicyStatus policyStatus = app.Services.GetService<PolicyEnforcementPostConfigureOptions>()?.LatestPolicyStatus
            ?? EffectivePolicyStatus.None;
        int pkgCount = opts.Packages.Count + opts.FeedPackages.Count + opts.NuGetPackages.Count + opts.GitHubPackages.Count;
        int sourceCount = opts.PipelineSources.Count + opts.FeedSources.Count + opts.NuGetSources.Count + opts.GitHubSources.Count;

        var state = new TrayMenuState(
            AppVersion: Program.AppVersion,
            ServerRunning: serverRunning,
            CertificateStatus: certStatus,
            ServerUrl: ResolveDisplayServerUrl(app),
            PackageCount: pkgCount,
            SourceCount: sourceCount,
            InspectedEntryCount: cache.InspectedEntryCount,
            SourceOperationInProgress: Volatile.Read(ref _sourceOpInProgress) != 0,
            CertificateOperationInProgress: Volatile.Read(ref _certOpInProgress) != 0,
            StartupState: startupState,
            StartupOperationInProgress: Volatile.Read(ref _startupOpInProgress) != 0,
            IsPolicyActive: policyStatus.IsPolicyActive,
            AllowUserConfig: policyStatus.AllowUserConfig,
            AllowUserSources: policyStatus.AllowUserSources,
            LastStartupError: lastStartupError,
            ServerOperationInProgress: Volatile.Read(ref _serverOpInProgress) != 0);

        return BuildMenuItems(state);
    }

    private void HandleMenuCommand(int commandId)
    {
        switch (commandId)
        {
            case MenuInstallHttpsCert:
                _ = InstallAndTrustCertificateAsync();
                break;
            case MenuRetryStartServer:
                _ = RetryStartServerAsync();
                break;
            case MenuAddWinGetSource:
                _ = AddWinGetSourceAsync();
                break;
            case MenuRemoveWinGetSource:
                _ = RemoveWinGetSourceAsync();
                break;
            case MenuCopyCommand:
                CopyWinGetSourceAddCommand();
                break;
            case MenuSignIn:
                _ = SignInAsync();
                break;
            case MenuStartWithWindows:
                _ = ToggleStartWithWindowsAsync();
                break;
            case MenuOpenConfig:
                OpenUserConfig();
                break;
            case MenuOpenLogs:
                OpenLogs();
                break;
            case MenuRefreshBuilds:
                RefreshBuildList();
                break;
            case MenuClearCache:
                ClearMetadataCache();
                break;
            case MenuExit:
                ExitApplication();
                break;
        }
    }

    private async Task RefreshStartupStateAsync()
    {
        try
        {
            AppStartupState state = await Task
                .Run(() => _startupTaskService.GetStateAsync())
                .ConfigureAwait(false);
            lock (_stateLock)
            {
                _startupState = state;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query MSIX StartupTask state.");
        }
    }

    private async Task ToggleStartWithWindowsAsync()
    {
        if (Interlocked.Exchange(ref _startupOpInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            TrayStartupToggleResult result = await Task
                .Run(() => ExecuteStartupToggleAsync(_startupTaskService, _settingsUriLauncher))
                .ConfigureAwait(false);

            lock (_stateLock)
            {
                _startupState = result.UpdatedState;
            }

            _trayHost.ShowBalloonTip("WinGet Local Redirector", result.BalloonMessage, result.BalloonSeverity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to toggle MSIX StartupTask from tray menu.");
            _trayHost.ShowBalloonTip(
                "WinGet Local Redirector",
                $"Failed to update Start with Windows: {ex.Message}",
                TrayBalloonSeverity.Error);
        }
        finally
        {
            Volatile.Write(ref _startupOpInProgress, 0);
        }
    }

    private async Task InstallAndTrustCertificateAsync()
    {
        if (Interlocked.Exchange(ref _certOpInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            bool currentlyRunning;
            HttpsCertificateStatus currentStatus;
            int configuredPort;
            lock (_stateLock)
            {
                currentlyRunning = _serverRunning;
                currentStatus = _certificateStatus;
                configuredPort = Program.ResolveConfiguredPort(_app);
            }

            TrayCertificateTransitionResult transition = await ExecuteInstallAndStartAsync(
                currentlyRunning,
                currentStatus,
                ct => Task.Run(() => _certificateManager.InstallAndTrustAsync(ct), ct),
                StartOrRestartServerAsync,
                configuredPort).ConfigureAwait(false);

            bool runningNow;
            string displayUrl;
            HttpsCertificateStatus statusNow;
            string? startupErrorNow;
            lock (_stateLock)
            {
                _certificateStatus = transition.UpdatedCertificateStatus;
                if (transition.ServerStarted)
                {
                    _lastStartupError = null;
                }
                else if (!string.IsNullOrWhiteSpace(transition.StartupErrorShort))
                {
                    _lastStartupError = transition.StartupErrorShort;
                }

                runningNow = _serverRunning;
                statusNow = _certificateStatus;
                startupErrorNow = _lastStartupError;
                displayUrl = ResolveDisplayServerUrl(_app);
            }

            if (!transition.ServerStarted && transition.BalloonSeverity == TrayBalloonSeverity.Error)
            {
                _logger.LogError("{Message}", transition.BalloonMessage);
            }

            _trayHost.UpdateTooltip(FormatTrayTooltip(runningNow, displayUrl, statusNow, startupErrorNow));
            _trayHost.ShowBalloonTip("WinGet Local Redirector", transition.BalloonMessage, transition.BalloonSeverity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to install and trust localhost HTTPS certificate from tray menu.");
            _trayHost.ShowBalloonTip(
                "WinGet Local Redirector",
                $"Failed to install HTTPS certificate: {ex.Message}",
                TrayBalloonSeverity.Error);
        }
        finally
        {
            Volatile.Write(ref _certOpInProgress, 0);
        }
    }

    private async Task RetryStartServerAsync()
    {
        if (Interlocked.Exchange(ref _serverOpInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            int configuredPort = Program.ResolveConfiguredPort(CurrentApp);
            TrayServerStartResult result = await ExecuteRetryStartAsync(
                StartOrRestartServerAsync,
                configuredPort).ConfigureAwait(false);

            bool runningNow;
            string displayUrl;
            HttpsCertificateStatus statusNow;
            string? startupErrorNow;
            lock (_stateLock)
            {
                _lastStartupError = result.ServerStarted ? null : result.StartupErrorShort;
                runningNow = _serverRunning;
                statusNow = _certificateStatus;
                startupErrorNow = _lastStartupError;
                displayUrl = ResolveDisplayServerUrl(_app);
            }

            if (!result.ServerStarted)
            {
                _logger.LogError("Server start retry failed on port {Port}: {Message}", configuredPort, result.BalloonMessage);
            }

            _trayHost.UpdateTooltip(FormatTrayTooltip(runningNow, displayUrl, statusNow, startupErrorNow));
            _trayHost.ShowBalloonTip("WinGet Local Redirector", result.BalloonMessage, result.BalloonSeverity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retry starting HTTPS server from tray menu.");
            _trayHost.ShowBalloonTip(
                "WinGet Local Redirector",
                $"Failed to start server: {ex.Message}",
                TrayBalloonSeverity.Error);
        }
        finally
        {
            Volatile.Write(ref _serverOpInProgress, 0);
        }
    }

    private async Task<string> StartOrRestartServerAsync(CancellationToken cancellationToken)
    {
        if (_startServerAsync is null)
        {
            throw new InvalidOperationException("Server startup factory is not configured.");
        }

        WebApplication oldApp;
        bool wasRunning;
        lock (_stateLock)
        {
            oldApp = _app;
            wasRunning = _serverRunning;
        }

        if (wasRunning)
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await oldApp.StopAsync(stopCts.Token).ConfigureAwait(false);
            lock (_stateLock)
            {
                _serverRunning = false;
            }
        }

        WebApplication newApp = await _startServerAsync(cancellationToken).ConfigureAwait(false);
        HttpsCertificateStatus inspectedStatus = Program.InspectEffectiveCertificate(newApp, _certificateManager).Status;

        lock (_stateLock)
        {
            _app = newApp;
            _serverRunning = true;
            _lastStartupError = null;
            _certificateStatus = inspectedStatus == HttpsCertificateStatus.CustomConfigured
                ? HttpsCertificateStatus.CustomConfigured
                : HttpsCertificateStatus.Trusted;
            _logger = newApp.Services.GetRequiredService<ILogger<TrayApplicationContext>>();
        }

        try
        {
            await oldApp.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error disposing previous host instance after certificate reload.");
        }

        return ResolveDisplayServerUrl(newApp);
    }

    private async Task AddWinGetSourceAsync()
    {
        if (Interlocked.Exchange(ref _sourceOpInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            WebApplication app = CurrentApp;
            RedirectorOptions opts = app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
            string serverUrl = ResolveDisplayServerUrl(app);
            var request = new WinGetSourceRegistrationRequest(
                Name: opts.SourceIdentifier,
                Url: serverUrl,
                HeaderSecret: opts.CallerHeaderSecret,
                AcceptSourceAgreements: true);

            WinGetSourceOperationResult result = await Task
                .Run(() => _sourceManager.AddSourceAsync(request, allowElevationPrompt: true))
                .ConfigureAwait(false);

            TrayBalloonSeverity severity = result.Status is WinGetSourceOperationStatus.Failed or WinGetSourceOperationStatus.ElevationRequired
                ? TrayBalloonSeverity.Error
                : TrayBalloonSeverity.Info;
            _trayHost.ShowBalloonTip("WinGet Local Redirector", result.Message, severity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to register WinGet source from tray menu.");
            _trayHost.ShowBalloonTip("WinGet Local Redirector", $"Failed to add WinGet source: {ex.Message}", TrayBalloonSeverity.Error);
        }
        finally
        {
            Volatile.Write(ref _sourceOpInProgress, 0);
        }
    }

    private async Task RemoveWinGetSourceAsync()
    {
        if (Interlocked.Exchange(ref _sourceOpInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            WebApplication app = CurrentApp;
            RedirectorOptions opts = app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
            WinGetSourceOperationResult result = await Task
                .Run(() => _sourceManager.RemoveSourceAsync(opts.SourceIdentifier, allowElevationPrompt: true))
                .ConfigureAwait(false);

            TrayBalloonSeverity severity = result.Status is WinGetSourceOperationStatus.Failed or WinGetSourceOperationStatus.ElevationRequired
                ? TrayBalloonSeverity.Error
                : TrayBalloonSeverity.Info;
            _trayHost.ShowBalloonTip("WinGet Local Redirector", result.Message, severity);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove WinGet source from tray menu.");
            _trayHost.ShowBalloonTip("WinGet Local Redirector", $"Failed to remove WinGet source: {ex.Message}", TrayBalloonSeverity.Error);
        }
        finally
        {
            Volatile.Write(ref _sourceOpInProgress, 0);
        }
    }

    private void CopyWinGetSourceAddCommand()
    {
        WebApplication app = CurrentApp;
        RedirectorOptions opts = app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        string serverUrl = ResolveDisplayServerUrl(app);
        string cmd = WinGetSourceManager.FormatCopyableAddCommand(opts.SourceIdentifier, serverUrl, opts.CallerHeaderSecret);

        if (Win32Clipboard.TrySetText(cmd))
        {
            string displayCmd = string.IsNullOrEmpty(opts.CallerHeaderSecret)
                ? cmd
                : WinGetSourceManager.FormatCopyableAddCommand(opts.SourceIdentifier, serverUrl, "***");
            _trayHost.ShowBalloonTip("WinGet Local Redirector", $"Copied command to clipboard:\n{displayCmd}", TrayBalloonSeverity.Info);
        }
    }

    private string ResolveDisplayServerUrl() => ResolveDisplayServerUrl(CurrentApp);

    private static string ResolveDisplayServerUrl(WebApplication app)
    {
        IServerAddressesFeature? addresses = app.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>();
        string? bound = addresses?.Addresses.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(bound) && Uri.TryCreate(bound, UriKind.Absolute, out Uri? uri))
        {
            return $"https://localhost:{uri.Port}";
        }

        RedirectorOptions opts = app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        return $"https://localhost:{opts.Port}";
    }

    private async Task SignInAsync()
    {
        bool anyChanged = false;
        WebApplication app = CurrentApp;
        try
        {
            RedirectorOptions opts = app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
            IAdoTokenProvider tokenProvider = app.Services.GetRequiredService<IAdoTokenProvider>();
            foreach (string tenant in opts.Packages
                .Select(p => p.TenantId ?? opts.DefaultTenantId)
                .Concat(opts.PipelineSources.Select(s => s.TenantId ?? opts.DefaultTenantId))
                .Concat(opts.FeedPackages.Select(f => f.TenantId ?? opts.DefaultTenantId))
                .Concat(opts.FeedSources.Select(s => s.TenantId ?? opts.DefaultTenantId))
                .Append(opts.DefaultTenantId)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                tokenProvider.Invalidate(tenant);
                anyChanged = true;
                _ = await tokenProvider.InteractiveSignInAsync(tenant).ConfigureAwait(false);
            }

            _trayHost.ShowBalloonTip("WinGet Local Redirector", "Azure DevOps sign-in succeeded.", TrayBalloonSeverity.Info);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Azure DevOps interactive sign-in failed.");
            _trayHost.ShowBalloonTip("WinGet Local Redirector", $"Sign-in failed: {ex.Message}", TrayBalloonSeverity.Error);
        }
        finally
        {
            if (anyChanged)
            {
                app.Services.GetRequiredService<IMetadataCache>().InvalidateDiscoveryCache();
            }
        }
    }

    private void OpenLogs()
    {
        string? dir = Path.GetDirectoryName(_logFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!File.Exists(_logFilePath))
        {
            File.WriteAllText(_logFilePath, string.Empty);
        }

        Process.Start(new ProcessStartInfo(_logFilePath) { UseShellExecute = true });
    }

    private void OpenUserConfig()
    {
        string? dir = Path.GetDirectoryName(_userConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!File.Exists(_userConfigPath))
        {
            File.WriteAllText(_userConfigPath, $$"""
                {
                  "$schema": "{{AppSettingsSchemaGenerator.CanonicalSchemaUri}}",
                  "Redirector": {
                    "Packages": []
                  }
                }
                """);
        }

        Process.Start(new ProcessStartInfo(_userConfigPath) { UseShellExecute = true });
    }

    private void RefreshBuildList()
    {
        CurrentApp.Services.GetRequiredService<IMetadataCache>().InvalidateDiscoveryCache();
        _trayHost.ShowBalloonTip("WinGet Local Redirector", "Build and artifact discovery cache refreshed.", TrayBalloonSeverity.Info);
    }

    private void ClearMetadataCache()
    {
        CurrentApp.Services.GetRequiredService<IMetadataCache>().Clear();
        _trayHost.ShowBalloonTip("WinGet Local Redirector", "Metadata and SHA-256 cache cleared.", TrayBalloonSeverity.Info);
    }

    private void ExitApplication() => _trayHost.RequestExit();

    public void Dispose()
    {
        _trayHost.Dispose();
        Win32IconLoader.Destroy(_ownedIconHandle);
    }
}
