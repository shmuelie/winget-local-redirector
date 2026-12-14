using System.Diagnostics;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using WingetRedirector.Core;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Server;

internal sealed class TrayApplicationContext : IDisposable
{
    private const int MenuStatus = 1;
    private const int MenuAddWinGetSource = 2;
    private const int MenuRemoveWinGetSource = 3;
    private const int MenuCopyCommand = 4;
    private const int MenuSignIn = 5;
    private const int MenuOpenConfig = 6;
    private const int MenuOpenLogs = 7;
    private const int MenuRefreshBuilds = 8;
    private const int MenuClearCache = 9;
    private const int MenuExit = 10;

    private readonly WebApplication _app;
    private readonly ILogger<TrayApplicationContext> _logger;
    private readonly string _userConfigPath;
    private readonly string _logFilePath;
    private readonly nint _ownedIconHandle;
    private readonly Win32TrayHost _trayHost;
    private readonly WinGetSourceManager _sourceManager;
    private int _sourceOpInProgress;

    public TrayApplicationContext(
        WebApplication app,
        TrayParentWindowProvider windowProvider,
        string userConfigPath,
        string logFilePath,
        WinGetSourceManager? sourceManager = null)
    {
        _app = app;
        _userConfigPath = userConfigPath;
        _logFilePath = logFilePath;
        _sourceManager = sourceManager ?? new WinGetSourceManager();
        _logger = app.Services.GetRequiredService<ILogger<TrayApplicationContext>>();

        _ = TryLoadAppIconHandle(out _ownedIconHandle, out _, out _);

        string serverUrl = ResolveDisplayServerUrl();
        string trayTitle = $"WinGet Local Redirector ({serverUrl})";
        if (trayTitle.Length > 127)
        {
            trayTitle = trayTitle[..127];
        }

        _trayHost = new Win32TrayHost(trayTitle, _ownedIconHandle, BuildMenuItems, HandleMenuCommand);
        windowProvider.SetWindowHandle(_trayHost.WindowHandle);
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

    private IReadOnlyList<TrayMenuItem> BuildMenuItems()
    {
        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        IMetadataCache cache = _app.Services.GetRequiredService<IMetadataCache>();
        int pkgCount = opts.Packages.Count + opts.FeedPackages.Count + opts.GitHubPackages.Count;
        int sourceCount = opts.PipelineSources.Count + opts.FeedSources.Count + opts.GitHubSources.Count;
        string statusText = $"v{Program.AppVersion} | {ResolveDisplayServerUrl()} | {pkgCount} pkg(s), {sourceCount} source(s) | {cache.InspectedEntryCount} cached";

        bool sourceBusy = Volatile.Read(ref _sourceOpInProgress) != 0;

        return
        [
            new TrayMenuItem(MenuStatus, statusText, IsEnabled: false),
            new TrayMenuItem(0, null, IsSeparator: true),
            new TrayMenuItem(MenuAddWinGetSource, "Add to WinGet Sources", IsEnabled: !sourceBusy),
            new TrayMenuItem(MenuRemoveWinGetSource, "Remove from WinGet Sources", IsEnabled: !sourceBusy),
            new TrayMenuItem(MenuCopyCommand, "Copy 'winget source add' Command"),
            new TrayMenuItem(0, null, IsSeparator: true),
            new TrayMenuItem(MenuSignIn, "Sign In / Refresh ADO Credentials"),
            new TrayMenuItem(MenuOpenConfig, "Open User Config"),
            new TrayMenuItem(MenuOpenLogs, "Open Logs"),
            new TrayMenuItem(MenuRefreshBuilds, "Refresh Build List"),
            new TrayMenuItem(MenuClearCache, "Clear Metadata Cache"),
            new TrayMenuItem(0, null, IsSeparator: true),
            new TrayMenuItem(MenuExit, "Exit"),
        ];
    }

    private void HandleMenuCommand(int commandId)
    {
        switch (commandId)
        {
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

    private async Task AddWinGetSourceAsync()
    {
        if (Interlocked.Exchange(ref _sourceOpInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
            string serverUrl = ResolveDisplayServerUrl();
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
            RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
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
        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        string serverUrl = ResolveDisplayServerUrl();
        string cmd = WinGetSourceManager.FormatCopyableAddCommand(opts.SourceIdentifier, serverUrl, opts.CallerHeaderSecret);

        if (Win32Clipboard.TrySetText(cmd))
        {
            string displayCmd = string.IsNullOrEmpty(opts.CallerHeaderSecret)
                ? cmd
                : WinGetSourceManager.FormatCopyableAddCommand(opts.SourceIdentifier, serverUrl, "***");
            _trayHost.ShowBalloonTip("WinGet Local Redirector", $"Copied command to clipboard:\n{displayCmd}", TrayBalloonSeverity.Info);
        }
    }

    private string ResolveDisplayServerUrl()
    {
        IServerAddressesFeature? addresses = _app.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>();
        string? bound = addresses?.Addresses.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(bound) && Uri.TryCreate(bound, UriKind.Absolute, out Uri? uri))
        {
            return $"https://localhost:{uri.Port}";
        }

        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        return $"https://localhost:{opts.Port}";
    }

    private async Task SignInAsync()
    {
        bool anyChanged = false;
        try
        {
            RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
            IAdoTokenProvider tokenProvider = _app.Services.GetRequiredService<IAdoTokenProvider>();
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
                _app.Services.GetRequiredService<IMetadataCache>().InvalidateDiscoveryCache();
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
        _app.Services.GetRequiredService<IMetadataCache>().InvalidateDiscoveryCache();
        _trayHost.ShowBalloonTip("WinGet Local Redirector", "Build and artifact discovery cache refreshed.", TrayBalloonSeverity.Info);
    }

    private void ClearMetadataCache()
    {
        _app.Services.GetRequiredService<IMetadataCache>().Clear();
        _trayHost.ShowBalloonTip("WinGet Local Redirector", "Metadata and SHA-256 cache cleared.", TrayBalloonSeverity.Info);
    }

    private void ExitApplication() => _trayHost.RequestExit();

    public void Dispose()
    {
        _trayHost.Dispose();
        Win32IconLoader.Destroy(_ownedIconHandle);
    }
}
