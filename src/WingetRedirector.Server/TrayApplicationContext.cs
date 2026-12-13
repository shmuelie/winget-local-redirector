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
    private const int MenuCopyCommand = 2;
    private const int MenuSignIn = 3;
    private const int MenuOpenConfig = 4;
    private const int MenuOpenLogs = 5;
    private const int MenuRefreshBuilds = 6;
    private const int MenuClearCache = 7;
    private const int MenuExit = 8;

    private readonly WebApplication _app;
    private readonly ILogger<TrayApplicationContext> _logger;
    private readonly string _userConfigPath;
    private readonly string _logFilePath;
    private readonly nint _ownedIconHandle;
    private readonly Win32TrayHost _trayHost;

    public TrayApplicationContext(
        WebApplication app,
        TrayParentWindowProvider windowProvider,
        string userConfigPath,
        string logFilePath)
    {
        _app = app;
        _userConfigPath = userConfigPath;
        _logFilePath = logFilePath;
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

        return
        [
            new TrayMenuItem(MenuStatus, statusText, IsEnabled: false),
            new TrayMenuItem(0, null, IsSeparator: true),
            new TrayMenuItem(MenuCopyCommand, "Copy 'winget source add' Command"),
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

    private void CopyWinGetSourceAddCommand()
    {
        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        string serverUrl = ResolveDisplayServerUrl();
        string cmd = string.IsNullOrEmpty(opts.CallerHeaderSecret)
            ? $"winget source add -n \"{opts.SourceIdentifier}\" -a \"{serverUrl}\" -t \"Microsoft.Rest\""
            : $"winget source add -n \"{opts.SourceIdentifier}\" -a \"{serverUrl}\" -t \"Microsoft.Rest\" --header \"{opts.CallerHeaderSecret}\"";

        if (Win32Clipboard.TrySetText(cmd))
        {
            _trayHost.ShowBalloonTip("WinGet Local Redirector", $"Copied command to clipboard:\n{cmd}", TrayBalloonSeverity.Info);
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
            File.WriteAllText(_userConfigPath, """
                {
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
